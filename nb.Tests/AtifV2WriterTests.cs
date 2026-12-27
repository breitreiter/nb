using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Atif.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using nb.Transcript;

namespace nb.Tests;

/// <summary>
/// <c>--trajectory</c>'s ATIF v2, built with Atif.Net: the same steps as the v1.7 file, with
/// nb's approval in ATIF's own field and nb's own fields under its namespace. The opt-in eval
/// runs the reference validator.
/// </summary>
public class AtifV2WriterTests
{
    private const string Ns = AtifV2Writer.Namespace;

    // nb's documented fields under its namespace, by where they sit. Anything else is undocumented.
    private static readonly HashSet<string> StepOwn = ["source", "keys", "assistant_json"];
    private static readonly HashSet<string> ActionOwn = ["result", "call_id"];
    private static readonly HashSet<string> MetricsOwn = ["estimated"];
    private static readonly HashSet<string> TrajectoryOwn = ["result"];

    [Theory]
    [InlineData("MOCK:tool=bash echo hi")]
    [InlineData("MOCK:tool=bash echo changed > note.txt")]
    [InlineData("MOCK:loop=bash echo hi")]
    [InlineData("hello")]
    public async Task MockRuns_AreWellFormed_AndReadBackAsWritten(string prompt)
    {
        var result = await Nb.Program()
            .Add([new ApprovalEvent { Key = "bash", Value = "echo hi" }])
            .Budget("tool_calls", 8)
            .Run(prompt)
            .RunAsync(MockConfig(), Options());

        var written = result.Trajectory();
        AssertWellFormed(written, result.SessionId);

        // Saved and loaded, the document is the one that was written, and the reader recovered from nothing.
        var stream = new MemoryStream();
        written.Save(stream);
        stream.Position = 0;
        var read = AtifTrajectoriesDocument.Load(stream);
        Assert.Empty(read.Findings);
        Assert.Equal(written.Trajectories[0].Steps.Count, read.Trajectories[0].Steps.Count);
        Assert.Equal(written.Trajectories[0].Steps.Select(s => s.MessageText), read.Trajectories[0].Steps.Select(s => s.MessageText));
    }

    [Fact]
    public async Task Steps_AreTheV1Files_WithACallAndItsResultAsOneAction()
    {
        var result = await Nb.Program()
            .Add([new ApprovalEvent { Key = "bash", Value = "echo hi" }])
            .Run("MOCK:tool=bash echo hi")
            .Run("MOCK:tool=bash touch note.txt")
            .RunAsync(MockConfig(), Options());
        var t = result.Trajectory().Trajectories.Single();
        var v1 = result.TrajectoryV1()["steps"]!.AsArray();

        Assert.Equal(v1.Select(s => (string)s!["source"]!), t.Steps.Select(s => s.Source));
        Assert.Equal(v1.Select(s => (string)s!["message"]!), t.Steps.Select(s => s.MessageText));
        Assert.Equal((result.SessionId, result.SessionId), (t.TrajectoryId, t.SessionId));

        var allowed = t.Steps[1].Actions!.Single();
        Assert.Equal(("tool", "bash", "approved", "policy"), (allowed.Type, allowed.Name, allowed.Approval!.Decision, allowed.Approval.Authority));
        Assert.Equal((string)v1[1]!["observation"]!["results"]![0]!["content"]!, allowed.OutputText);
        Assert.Equal((string)v1[1]!["tool_calls"]![0]!["extra"]!["approval_reason"]!, allowed.Approval.Reason);
        Assert.Equal([allowed.ActionId], t.Steps[1].Content!.Where(p => p.Type == "action").Select(p => p.ActionId));

        var denied = t.Steps.SelectMany(s => s.Actions ?? []).Last();
        Assert.Equal("rejected", denied.Approval!.Decision);
        Assert.StartsWith("Error:", denied.OutputText);

        // The mock provider gives every call one id. An action's is unique, and the provider's is kept.
        var actions = t.Steps.SelectMany(s => s.Actions ?? []).ToList();
        Assert.Equal(actions.Count, actions.Select(a => a.ActionId).Distinct().Count());
        Assert.Equal((string)v1[1]!["tool_calls"]![0]!["tool_call_id"]!, (string)denied.Extensions![Ns]!["call_id"]!);

        Assert.All(t.Steps.Where(s => s.Source == "agent"), s => Assert.True(s.Metrics!.InputTokens > 0));
        Assert.Null(t.Steps[1].Model);   // the agent's model, said once
        Assert.Equal(("nb", "mock-model", "Mock"), (t.Trajectory.Agent!.Name, t.Trajectory.Agent.Model!.Name, t.Trajectory.Agent.Model.Provider));
        Assert.DoesNotContain("+", t.Trajectory.Agent.Version);
        Assert.Equal("completed", t.Trajectory.Status);
        Assert.Equal((t.Steps.Count, t.Steps.Count(s => s.Source == "agent")), (t.Trajectory.FinalMetrics!.TotalSteps, t.Trajectory.FinalMetrics.TotalLlmCalls));
        Assert.Equal(1, (int)t.Trajectory.Extensions![Ns]!["result"]!["denied"]!);
    }

    [Fact]
    public void EveryEventKind_HasItsPlace()
    {
        var journal = new RunJournal();
        var round = new RoundMetrics(0, 100, 20, 120, Estimated: true, "other-model", CostUsd: 0.25);
        journal.Append(new ChatMessage(ChatRole.System, "be terse"));
        journal.Append(new ChatMessage(ChatRole.User, [new TextContent("look"), new DataContent(new byte[] { 1 }, "image/png")]));
        journal.Append(new ChatMessage(ChatRole.Assistant, "plan\n```json\n{\"a\":1}\n```"), round, thinking: "weigh it");
        journal.Append(new ChatMessage(ChatRole.User, "prod"), oracle: new OracleAnswer(["env"], "env", []));
        journal.Append(new ChatMessage(ChatRole.Assistant, "nb's own note"));

        var trailer = TranscriptMapper.ResultTrailer(journal.Events, exitReason: ExitReasons.ProviderError, nbVersion: "1.2.3+abc", model: "m");
        var document = AtifV2Writer.Write(journal.Entries, trailer, "nb-test");
        AssertWellFormed(document, "nb-test");
        var t = document.Trajectories.Single();
        var steps = t.Steps;

        Assert.Equal(["system", "user", "agent", "user", "agent"], steps.Select(s => s.Source));
        Assert.Equal("look\n[image]", steps[1].MessageText);
        Assert.Equal(["reasoning", "text"], steps[2].Content!.Select(p => p.Type));
        Assert.Equal("weigh it", steps[2].Content![0].Reasoning!.Text);
        Assert.Equal(1, (int)steps[2].Extensions![Ns]!["assistant_json"]!["a"]!);
        Assert.Equal((0.25, "estimated"), (steps[2].Metrics!.CostUsd, steps[2].Metrics!.CostSource));
        Assert.True((bool)steps[2].Metrics!.Extensions![Ns]!["estimated"]!);
        Assert.Equal("other-model", steps[2].Model!.Name);   // not the agent's, so said on the step
        Assert.Equal("oracle", (string)steps[3].Extensions![Ns]!["source"]!);
        Assert.Equal(["env"], steps[3].Extensions![Ns]!["keys"]!.AsArray().Select(k => (string)k!));

        // A message nb wrote, not a model: no model call, so nothing to measure.
        Assert.Null(steps[4].Metrics);
        Assert.Equal("1.2.3", t.Trajectory.Agent!.Version);
        // Any ending but ok is the trajectory's status in nb's own word.
        Assert.Equal(ExitReasons.ProviderError, t.Trajectory.Status);
    }

    // Directives configure a run and are never journaled; the trailer goes under nb's namespace.
    private static readonly HashSet<string> NotJournaled =
        ["run", "provider", "model", "harness", "mcp", "tools", "approval", "loop", "budget", "oracle", "result"];

    [Fact]
    public void EveryConversationEventType_HasAnAtifMapping()
    {
        var events = typeof(TranscriptEvent).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(TranscriptEvent)) && !t.IsAbstract)
            .Select(t => (TranscriptEvent)RuntimeHelpers.GetUninitializedObject(t))
            .Where(e => !NotJournaled.Contains(e.Type))
            .ToList();
        Assert.NotEmpty(events);

        foreach (var e in events)
        {
            var entry = new JournalEntry(e, DateTimeOffset.UtcNow, null);
            try { AtifV2Writer.Write([entry], new ResultEvent { ExitReason = "ok" }, "nb-test"); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("no ATIF mapping")) { Assert.Fail(ex.Message); }
            catch (Exception) { } // an uninitialized event may not serialize; only a missing mapping fails here
        }
    }

    [Fact]
    public async Task TheFilesName_SaysWhichVersionIsWritten()
    {
        var result = await Nb.Program().Run("hello").RunAsync(MockConfig(), Options());
        var dir = Directory.CreateTempSubdirectory("nb-trajectory-").FullName;
        try
        {
            var (v2, v1) = (Path.Combine(dir, "run.atif.jsonl"), Path.Combine(dir, "trajectory.json"));
            result.WriteTrajectory(v2);
            result.WriteTrajectory(v1);

            Assert.StartsWith("{\"type\":\"meta\",\"meta\":{\"schema_version\":\"ATIF-v2.0\"", File.ReadAllText(v2));
            Assert.Equal(nb.Transcript.AtifWriter.SchemaVersion, (string)JsonNode.Parse(File.ReadAllText(v1))!["schema_version"]!);
            // Either way the reader names the trajectory by the session.
            Assert.All(new[] { v1, v2 }, f => Assert.Equal(result.SessionId, AtifTrajectoriesDocument.Load(f).Trajectories.Single().TrajectoryId));
            Assert.Equal(2, Directory.GetFiles(dir).Length);   // no temporary file left behind
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static void AssertWellFormed(AtifTrajectoriesDocument document, string sessionId)
    {
        Assert.Equal(("ATIF-v2.0", "trajectories"), (document.Meta.SchemaVersion, document.Meta.DocumentType));
        Assert.Equal(sessionId, document.Sessions.Single().SessionId);
        var t = document.Trajectories.Single();
        Assert.Equal((sessionId, sessionId), (t.TrajectoryId, t.SessionId));
        Assert.Equal("nb", t.Trajectory.Agent!.Name);
        Assert.Subset(TrajectoryOwn, Own(t.Trajectory));
        Assert.Subset(MetricsOwn, Own(t.Trajectory.FinalMetrics));

        Assert.NotEmpty(t.Steps);
        var seen = new HashSet<string>();
        for (int i = 0; i < t.Steps.Count; i++)
        {
            var step = t.Steps[i];
            Assert.Equal(i + 1, step.StepId);
            Assert.Contains(step.Source, new[] { "system", "user", "agent" });
            Assert.NotNull(step.StartTime);
            if (step.Source != "agent") Assert.True(step.Actions is null && step.Metrics is null && step.Model is null);
            Assert.Subset(StepOwn, Own(step));
            Assert.Subset(MetricsOwn, Own(step.Metrics));
            Assert.Equal((step.Actions ?? []).Select(a => a.ActionId), (step.Content ?? []).Where(p => p.Type == "action").Select(p => p.ActionId));
            foreach (var action in step.Actions ?? [])
            {
                Assert.True(seen.Add(action.ActionId!), $"action id {action.ActionId} is used twice");
                Assert.False(string.IsNullOrEmpty(action.Name));
                Assert.Subset(ActionOwn, Own(action));
                if (action.Approval is { } approval)
                    Assert.Contains(approval.Decision, new[] { "approved", "rejected" });
            }
        }
    }

    private static HashSet<string> Own(AtifExtensible? on) =>
        on?.Extensions?[Ns] is JsonObject own ? own.Select(p => p.Key).ToHashSet() : [];

    private static IConfiguration MockConfig() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ActiveProvider"] = "Mock",
            ["Trust"] = "false",
            ["ChatProviders:0:Name"] = "Mock",
            ["ChatProviders:0:Response"] = "OK",
        }).Build();

    private static NbOptions Options()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var tfm = Path.GetFileName(baseDir);
        var config = Path.GetFileName(Path.GetDirectoryName(baseDir)!);
        var repo = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
        return new NbOptions { ProvidersDirectory = Path.Combine(repo, "bin", config, tfm, "providers") };
    }
}
