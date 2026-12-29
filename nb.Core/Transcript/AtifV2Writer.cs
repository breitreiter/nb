using System.Text.Json.Nodes;
using A = Atif.Net;

namespace nb.Transcript;

/// <summary>
/// A run as an ATIF v2 trajectories document, built with Atif.Net: what <c>--trajectory</c>
/// writes when its file ends in <c>.jsonl</c>. A pure function of the journal, the session's
/// id and the trailer, as <see cref="AtifWriter"/> (v1.7) is.
///
/// The steps are the ones the v1.7 file has: one agent step per turn, each user or system
/// message its own. What differs is where things sit. A call and its result are one action;
/// nb's approval is ATIF's own <c>approval</c>; a turn's thinking, text and calls are content
/// parts in the order they were made. What ATIF has no field for is under nb's namespace
/// (<see cref="Namespace"/>) in nb's words: the trailer, the parsed answer, a result's
/// structured form, who wrote a user turn the program did not, and that usage was estimated.
/// </summary>
public static class AtifV2Writer
{
    /// <summary>The key nb's own fields are kept under in an <c>extensions</c> object.</summary>
    public const string Namespace = "org.dreamlands.nb";

    public static A.AtifTrajectoriesDocument Write(IReadOnlyList<JournalEntry> journal, ResultEvent trailer, string sessionId)
    {
        var steps = new List<A.Step>();
        var actionIds = new HashSet<string>();
        A.Step? agentStep = null;
        int? agentTurn = null;

        A.Step Add(JournalEntry entry, string source)
        {
            var step = new A.Step { StepId = steps.Count + 1, Source = source, StartTime = A.Timestamp.From(entry.At) };
            steps.Add(step);
            agentStep = null;
            return step;
        }

        A.Step AgentStep(JournalEntry entry)
        {
            if (agentStep is null || agentTurn != entry.Event.Turn)
            {
                agentStep = Add(entry, "agent");
                agentTurn = entry.Event.Turn;
            }
            if (entry.Round is { } round && agentStep.Metrics is null) Measure(agentStep, round, trailer.Model);
            if (entry.At > agentStep.StartTime!.Value.Value) agentStep.EndTime = A.Timestamp.From(entry.At);
            return agentStep;
        }

        foreach (var entry in journal)
        {
            switch (entry.Event)
            {
                case SystemEvent system:
                    Say(Add(entry, "system"), Text(system));
                    break;
                case UserEvent user:
                    var userStep = Add(entry, "user");
                    Say(userStep, Text(user));
                    if (user.Source is not null) Own(userStep)["source"] = user.Source;
                    break;
                case AssistantTextEvent text:
                    Say(AgentStep(entry), Text(text));
                    break;
                case ThinkingEvent thinking:
                    (AgentStep(entry).Content ??= []).Add(new() { Type = "reasoning", Reasoning = new() { Text = thinking.Text } });
                    break;
                case AssistantJsonEvent json:
                    Own(AgentStep(entry))["assistant_json"] = json.Value?.DeepClone();
                    break;
                case ToolCallEvent call:
                    var step = AgentStep(entry);
                    // An action's id is unique in a trajectory. A provider that repeats one has it scoped to its step.
                    var id = actionIds.Add(call.Id) ? call.Id : $"{step.StepId}:{call.Id}";
                    actionIds.Add(id);
                    var action = new A.AtifAction
                    {
                        ActionId = id, Type = "tool", Name = call.Name,
                        Arguments = call.Arguments?.DeepClone().AsObject() ?? [],
                        StartTime = A.Timestamp.From(entry.At),
                    };
                    if (call.Approved is { } approved)
                        action.Approval = new() { Decision = approved == Shell.ApprovalLedger.Deny ? "rejected" : "approved", Authority = "policy", Reason = call.ApprovalReason };
                    if (call.Mcp is { } mcp)
                        action.Canonical = new() { Type = "mcp_tool", Mcp = new() { ServerName = mcp.Server, ToolName = mcp.Tool } };
                    if (id != call.Id) Own(action)["call_id"] = call.Id;
                    (step.Actions ??= []).Add(action);
                    (step.Content ??= []).Add(new() { Type = "action", ActionId = id });
                    break;
                case ToolResultEvent result:
                    var asked = AgentStep(entry).Actions?.LastOrDefault(a => a.Output is null && CallId(a) == result.Id);
                    if (asked is null)
                    {
                        // A result with no call in its turn: kept as an action of its own, so nothing is dropped.
                        var orphan = actionIds.Add(result.Id) ? result.Id : $"{agentStep!.StepId}:result:{result.Id}";
                        actionIds.Add(orphan);
                        asked = new A.AtifAction { ActionId = orphan, Type = "internal", Name = "tool_result" };
                        (agentStep!.Actions ??= []).Add(asked);
                    }
                    asked.Output = [A.ContentPart.OfText(result.Output)];
                    asked.EndTime = A.Timestamp.From(entry.At);
                    if (result.Result is { } structured) Own(asked)["result"] = structured.DeepClone();
                    break;
                default:
                    // The journal holds conversation only; directives are never journaled.
                    throw new InvalidOperationException($"nb event type '{entry.Event.Type}' has no ATIF mapping");
            }
        }

        var trajectory = new A.Trajectory
        {
            Status = trailer.ExitReason == ExitReasons.Ok ? "completed" : trailer.ExitReason,
            Agent = new()
            {
                Name = "nb",
                Version = trailer.NbVersion?.Split('+')[0],
                Model = trailer.Model is null && trailer.Provider is null ? null : new() { Name = trailer.Model, Provider = trailer.Provider },
            },
        };
        if (trailer.Usage is { } usage)
        {
            trajectory.FinalMetrics = new()
            {
                TotalInputTokens = usage.Input, TotalOutputTokens = usage.Output,
                TotalCacheReadTokens = usage.CacheRead, TotalCacheWriteTokens = usage.CacheWrite,
                TotalCostUsd = trailer.Cost, CostSource = trailer.Cost is not null && usage.Estimated ? "estimated" : null,
                TotalSteps = steps.Count, TotalLlmCalls = steps.Count(s => s.Metrics is not null),
            };
            if (usage.Estimated) Own(trajectory.FinalMetrics)["estimated"] = true;
        }
        Own(trajectory)["result"] = JsonNode.Parse(TranscriptSerializer.SerializeEvent(trailer));

        return new A.AtifTrajectoriesDocument
        {
            Meta = A.AtifWriter.TrajectoriesHeader().Meta,
            Sessions = [new() { SessionId = sessionId, Session = new() }],
            Trajectories = [new() { SessionId = sessionId, TrajectoryId = sessionId, Trajectory = trajectory, Steps = steps }],
        }.Hydrate();
    }

    // One agent step is one assistant message, so one model call: its round's numbers are the step's.
    private static void Measure(A.Step step, RoundMetrics round, string? agentModel)
    {
        if (round.Model is { } model && model != agentModel) step.Model = new() { Name = model };
        step.Metrics = new()
        {
            InputTokens = round.Input, OutputTokens = round.Output, CostUsd = round.CostUsd,
            CostSource = round.CostUsd is not null && round.Estimated ? "estimated" : null,
        };
        if (round.Estimated) Own(step.Metrics)["estimated"] = true;
    }

    private static void Say(A.Step step, string text)
    {
        if (text.Length > 0) (step.Content ??= []).Add(A.ContentPart.OfText(text));
    }

    /// <summary>The object nb's own fields go in, on anything that has extensions.</summary>
    private static JsonObject Own(A.AtifExtensible on)
    {
        on.Extensions ??= [];
        if (on.Extensions[Namespace] is not JsonObject own) on.Extensions[Namespace] = own = [];
        return own;
    }

    /// <summary>The id the provider gave the call an action holds, which is the action's own unless it was scoped.</summary>
    private static string? CallId(A.AtifAction action) =>
        action.Extensions?[Namespace]?["call_id"]?.GetValue<string>() ?? action.ActionId;

    // A multipart message flattens to its text, an image to its note, as the v1.7 writer does.
    private static string Text(MessageEvent message)
    {
        if (message.Text is { } text) return text;
        if (message.Content is null) return "";
        var ev = JsonNode.Parse(TranscriptSerializer.SerializeEvent(message))!.AsObject();
        return ev["content"] is JsonArray parts
            ? string.Join("\n", parts.OfType<JsonObject>().Select(p => (p["text"] ?? p["note"])?.GetValue<string>() ?? ""))
            : "";
    }
}
