using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using nb.Transcript;

namespace nb.Tests;

/// <summary>
/// Issue #12: the result trailer and both ATIF trajectory formats must record the
/// effective model and engine settings — read from live engine state, with defaults
/// included, unset nullable knobs omitted, and connection secrets never leaked.
/// </summary>
public class TrailerSettingsTests
{
    private static NbOptions Options()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var tfm = Path.GetFileName(baseDir);
        var config = Path.GetFileName(Path.GetDirectoryName(baseDir)!);
        var repo = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
        return new NbOptions { ProvidersDirectory = Path.Combine(repo, "bin", config, tfm, "providers") };
    }

    private static IConfiguration BuildConfig(Dictionary<string, string?> entries) =>
        new ConfigurationBuilder().AddInMemoryCollection(entries).Build();

    [Fact]
    public async Task DefaultRun_EmitsAllDefaultSettings_AndOmitsUnsetTemperatureAndPresencePenalty()
    {
        var config = BuildConfig(new()
        {
            ["ActiveProvider"] = "Mock",
            ["ChatProviders:0:Name"] = "Mock",
            ["ChatProviders:0:Response"] = "hi",
        });

        var result = await Nb.Program().Run("hello").RunAsync(config, Options());

        Assert.NotNull(result.Settings);
        Assert.Null(result.Settings!.Temperature);
        Assert.Null(result.Settings.PresencePenalty);
        Assert.Equal(ProviderConfigResolver.DefaultMaxOutputTokens, result.Settings.MaxOutputTokens);
        Assert.Equal(128000, result.Settings.MaxContextTokens);
        Assert.Equal("EditReplace", result.Settings.EditToolStyle);
        Assert.False(result.Settings.Trust);
        Assert.Equal(25, result.Settings.MaxToolCalls);
        Assert.Equal(0.75, result.Settings.CompactionThreshold);

        var line = TranscriptSerializer.SerializeEvent(result.Trailer());
        using var doc = JsonDocument.Parse(line);
        var settings = doc.RootElement.GetProperty("settings");

        Assert.False(settings.TryGetProperty("temperature", out _));
        Assert.False(settings.TryGetProperty("presence_penalty", out _));
        Assert.Equal(10000, settings.GetProperty("max_output_tokens").GetInt32());
        Assert.Equal(128000, settings.GetProperty("max_context_tokens").GetInt32());
        Assert.Equal("EditReplace", settings.GetProperty("edit_tool_style").GetString());
        Assert.False(settings.GetProperty("trust").GetBoolean());
        Assert.Equal(25, settings.GetProperty("max_tool_calls").GetInt32());
        Assert.Equal(0.75, settings.GetProperty("compaction_threshold").GetDouble(), 6);
    }

    [Fact]
    public async Task ConfiguredEntrySettings_AppearInTrailerAndBothTrajectories()
    {
        // Repro config from issue #12.
        var config = BuildConfig(new()
        {
            ["ActiveProvider"] = "Mock",
            ["ChatProviders:0:Name"] = "Mock",
            ["ChatProviders:0:Response"] = "hi",
            ["ChatProviders:0:Temperature"] = "0.2",
            ["ChatProviders:0:PresencePenalty"] = "0.5",
            ["ChatProviders:0:MaxOutputTokens"] = "64000",
            ["ChatProviders:0:MaxContextTokens"] = "131072",
            ["ChatProviders:0:EditToolStyle"] = "ApplyPatch",
        });

        var result = await Nb.Program().Run("hello").RunAsync(config, Options());

        var line = TranscriptSerializer.SerializeEvent(result.Trailer());
        // Float formatting stays clean ("0.2", not widened double noise like "0.20000000298023224").
        Assert.Contains("\"temperature\":0.2,", line);
        Assert.Contains("\"presence_penalty\":0.5,", line);

        using var doc = JsonDocument.Parse(line);
        var trailerSettings = doc.RootElement.GetProperty("settings");
        Assert.Equal(0.2f, trailerSettings.GetProperty("temperature").GetSingle());
        Assert.Equal(0.5f, trailerSettings.GetProperty("presence_penalty").GetSingle());
        Assert.Equal(64000, trailerSettings.GetProperty("max_output_tokens").GetInt32());
        Assert.Equal(131072, trailerSettings.GetProperty("max_context_tokens").GetInt32());
        Assert.Equal("ApplyPatch", trailerSettings.GetProperty("edit_tool_style").GetString());
        Assert.False(trailerSettings.GetProperty("trust").GetBoolean());
        Assert.Equal(25, trailerSettings.GetProperty("max_tool_calls").GetInt32());
        Assert.Equal(0.75, trailerSettings.GetProperty("compaction_threshold").GetDouble(), 6);

        // ATIF v1.7 embeds the trailer under extra.result.
        var v1 = result.TrajectoryV1();
        var v1Settings = v1["extra"]!["result"]!["settings"]!.AsObject();
        Assert.Equal(64000, (int)v1Settings["max_output_tokens"]!);
        Assert.Equal(131072, (int)v1Settings["max_context_tokens"]!);
        Assert.Equal("ApplyPatch", (string)v1Settings["edit_tool_style"]!);
        Assert.Equal(0.2, (double)v1Settings["temperature"]!, 4);

        // ATIF v2 embeds the trailer under extensions["org.dreamlands.nb"].result.
        var v2 = result.Trajectory();
        var v2Settings = v2.Trajectories.Single().Trajectory.Extensions![AtifV2Writer.Namespace]!["result"]!["settings"]!.AsObject();
        Assert.Equal(64000, (int)v2Settings["max_output_tokens"]!);
        Assert.Equal(131072, (int)v2Settings["max_context_tokens"]!);
        Assert.Equal("ApplyPatch", (string)v2Settings["edit_tool_style"]!);
        Assert.Equal(0.5, (double)v2Settings["presence_penalty"]!, 4);
    }

    [Fact]
    public async Task ProviderSwitch_RecordsTheSwitchedToEntrysLiveSettings()
    {
        var config = BuildConfig(new()
        {
            ["ActiveProvider"] = "Start",
            ["ChatProviders:0:Name"] = "Start",
            ["ChatProviders:0:Provider"] = "Mock",
            ["ChatProviders:0:Response"] = "from-start",
            ["ChatProviders:0:Temperature"] = "0.9",
            ["ChatProviders:0:PresencePenalty"] = "1.2",
            ["ChatProviders:0:MaxOutputTokens"] = "4096",
            ["ChatProviders:0:MaxContextTokens"] = "32000",
            ["ChatProviders:0:EditToolStyle"] = "ApplyPatch",
            ["ChatProviders:1:Name"] = "Other",
            ["ChatProviders:1:Provider"] = "Mock",
            ["ChatProviders:1:Response"] = "from-other",
            ["ChatProviders:1:MaxOutputTokens"] = "32768",
            ["ChatProviders:1:MaxContextTokens"] = "200000",
        });

        var result = await Nb.Program()
            .Run("first")
            .Provider("Other")
            .Run("second")
            .RunAsync(config, Options());

        Assert.Equal("Other", result.Provider);
        Assert.NotNull(result.Settings);
        Assert.Null(result.Settings!.Temperature);
        Assert.Null(result.Settings.PresencePenalty);
        Assert.Equal(32768, result.Settings.MaxOutputTokens);
        Assert.Equal(200000, result.Settings.MaxContextTokens);
        Assert.Equal("EditReplace", result.Settings.EditToolStyle);

        var line = TranscriptSerializer.SerializeEvent(result.Trailer());
        using var doc = JsonDocument.Parse(line);
        var settings = doc.RootElement.GetProperty("settings");
        Assert.False(settings.TryGetProperty("temperature", out _));
        Assert.False(settings.TryGetProperty("presence_penalty", out _));
        Assert.Equal(32768, settings.GetProperty("max_output_tokens").GetInt32());
        Assert.Equal(200000, settings.GetProperty("max_context_tokens").GetInt32());
        Assert.Equal("EditReplace", settings.GetProperty("edit_tool_style").GetString());
    }

    [Fact]
    public async Task TrustFloor_BudgetToolCalls_AndCompactionThreshold_ReflectEffectiveEngineValues()
    {
        var config = BuildConfig(new()
        {
            ["ActiveProvider"] = "Mock",
            ["Trust"] = "true",
            ["MaxToolCalls"] = "25",
            ["CompactionThreshold"] = "0.6",
            ["ChatProviders:0:Name"] = "Mock",
            ["ChatProviders:0:Response"] = "hi",
        });

        // Trust mode bumps MaxToolCalls floor from 25 -> 50.
        var trusted = await Nb.Program().Run("hello").RunAsync(config, Options());
        Assert.True(trusted.Settings!.Trust);
        Assert.Equal(50, trusted.Settings.MaxToolCalls);
        Assert.Equal(0.6, trusted.Settings.CompactionThreshold);

        // A `budget tool_calls` directive overrides even the trust floor.
        var budgeted = await Nb.Program()
            .Budget("tool_calls", 7)
            .Run("hello")
            .RunAsync(config, Options());
        Assert.True(budgeted.Settings!.Trust);
        Assert.Equal(7, budgeted.Settings.MaxToolCalls);
        Assert.Equal(0.6, budgeted.Settings.CompactionThreshold);
    }

    [Fact]
    public async Task ConnectionSecrets_NeverAppearInTrailerOrTrajectories()
    {
        const string secretKey = "sk-super-secret-api-key-12345";
        const string secretHeader = "Bearer cf-secret-gateway-token-99999";
        const string endpoint = "https://private-gateway.internal.example/v1";

        var config = BuildConfig(new()
        {
            ["ActiveProvider"] = "Mock",
            ["ChatProviders:0:Name"] = "Mock",
            ["ChatProviders:0:Response"] = "ok",
            ["ChatProviders:0:Endpoint"] = endpoint,
            ["ChatProviders:0:ApiKey"] = secretKey,
            ["ChatProviders:0:Headers:cf-aig-authorization"] = secretHeader,
            ["ChatProviders:0:Temperature"] = "0.3",
        });

        var result = await Nb.Program().Run("hello").RunAsync(config, Options());

        var trailerJson = TranscriptSerializer.SerializeEvent(result.Trailer());
        var v1Json = AtifWriter.Serialize(result.TrajectoryV1());
        var v2Stream = new MemoryStream();
        result.Trajectory().Save(v2Stream);
        var v2Json = System.Text.Encoding.UTF8.GetString(v2Stream.ToArray());

        foreach (var serialized in new[] { trailerJson, v1Json, v2Json })
        {
            Assert.DoesNotContain(secretKey, serialized);
            Assert.DoesNotContain(secretHeader, serialized);
            Assert.DoesNotContain(endpoint, serialized);
            Assert.DoesNotContain("cf-aig-authorization", serialized);
            Assert.DoesNotContain("api_key", serialized, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("headers", serialized, StringComparison.OrdinalIgnoreCase);
        }

        // Only allowlisted keys appear inside "settings".
        using var doc = JsonDocument.Parse(trailerJson);
        var keys = doc.RootElement.GetProperty("settings").EnumerateObject().Select(p => p.Name).ToHashSet();
        var allowlist = new HashSet<string>
        {
            "temperature",
            "presence_penalty",
            "max_output_tokens",
            "max_context_tokens",
            "edit_tool_style",
            "trust",
            "max_tool_calls",
            "compaction_threshold",
        };
        Assert.Subset(allowlist, keys);
    }

    [Fact]
    public void Serializer_RoundTripsSettings_AndPreservesLegacyTrailersWithoutSettings()
    {
        // Legacy trailer without settings parses with Settings == null and re-emits identically.
        const string legacy = """{"type":"result","turn":null,"exit_reason":"ok","turns":1,"tool_calls":0}""";
        var parsedLegacy = Assert.IsType<ResultEvent>(TranscriptSerializer.ParseLine(legacy, 1));
        Assert.Null(parsedLegacy.Settings);
        Assert.Equal(legacy, TranscriptSerializer.SerializeEvent(parsedLegacy));

        // Trailer with settings round-trips losslessly.
        var full = new ResultEvent
        {
            ExitReason = "ok",
            Turns = 1,
            ToolCalls = 0,
            Provider = "Mock",
            Model = "mock-model",
            Settings = new RunSettings
            {
                Temperature = 0.2f,
                PresencePenalty = 0.1f,
                MaxOutputTokens = 64000,
                MaxContextTokens = 131072,
                EditToolStyle = "EditReplace",
                Trust = false,
                MaxToolCalls = 25,
                CompactionThreshold = 0.75,
            },
        };
        var json = TranscriptSerializer.SerializeEvent(full);
        var back = Assert.IsType<ResultEvent>(TranscriptSerializer.ParseLine(json, 1));
        Assert.Equal(full, back);
        Assert.Equal(json, TranscriptSerializer.SerializeEvent(back));
    }
}
