using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace nb.Tests;

/// <summary>
/// Issue #11: Temperature and PresencePenalty were read once, from the entry active at
/// startup, and sent on every request after a <c>provider</c> directive had moved the run
/// to another entry. An entry for a model that rejects <c>temperature</c> then failed
/// with a 400 whenever a different entry that set one was the active one, and a switch
/// to an entry that accepts it ran at the wrong temperature with nothing to show it.
///
/// The datum is the request the switched-to entry receives, so that entry points at a
/// loopback listener which records the body and answers 400.
/// </summary>
public class ProviderSwitchSettingsTests
{
    private static async Task<JsonElement> RequestAfterSwitch(
        Dictionary<string, string?> switchedTo, Dictionary<string, string?>? startingFrom = null)
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var prefix = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var received = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            using var reader = new StreamReader(ctx.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            ctx.Response.StatusCode = 400;
            await using (var output = ctx.Response.OutputStream)
                await output.WriteAsync("{\"error\":{\"message\":\"stop\"}}"u8.ToArray());
            return JsonDocument.Parse(body).RootElement;
        });

        var settings = new Dictionary<string, string?>
        {
            ["ActiveProvider"] = "Start",
            ["ChatProviders:0:Name"] = "Start",
            ["ChatProviders:0:Provider"] = "Mock",
            ["ChatProviders:0:Temperature"] = "0.2",
            ["ChatProviders:0:PresencePenalty"] = "0.5",
            ["ChatProviders:1:Name"] = "Other",
            ["ChatProviders:1:Provider"] = "LocalLlm",
            ["ChatProviders:1:Endpoint"] = prefix + "v1",
            ["ChatProviders:1:Model"] = "m",
            ["ChatProviders:1:ApiKey"] = "k",
            ["ChatProviders:1:MaxRetries"] = "0",
        };
        foreach (var (k, v) in switchedTo) settings["ChatProviders:1:" + k] = v;
        foreach (var (k, v) in startingFrom ?? new()) settings["ChatProviders:0:" + k] = v;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        // The listener answers 400, so the run fails: the outgoing request is the datum.
        try { await Nb.Program().Provider("Other").Run("hi").RunAsync(config, Options()); }
        catch { }
        return await received.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static NbOptions Options()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var tfm = Path.GetFileName(baseDir);
        var config = Path.GetFileName(Path.GetDirectoryName(baseDir)!);
        var repo = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
        return new NbOptions { ProvidersDirectory = Path.Combine(repo, "bin", config, tfm, "providers") };
    }

    [Fact]
    public async Task AnEntryThatSetsNeither_SendsNeither()
    {
        var request = await RequestAfterSwitch(new());

        Assert.False(request.TryGetProperty("temperature", out _));
        Assert.False(request.TryGetProperty("presence_penalty", out _));
    }

    [Fact]
    public async Task AnEntrysOwnValues_ReplaceTheStartingEntrys()
    {
        var request = await RequestAfterSwitch(new() { ["Temperature"] = "0.7", ["PresencePenalty"] = "1.5" });

        Assert.Equal(0.7, request.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(1.5, request.GetProperty("presence_penalty").GetDouble(), 3);
    }

    // ---- issue #15: the context limit and the edit surface did not follow either ----

    [Fact]
    public async Task EditToolStyle_IsTheSwitchedToEntrys()
    {
        var tools = ToolNames(await RequestAfterSwitch(new() { ["EditToolStyle"] = "ApplyPatch" }));

        Assert.Contains("apply_patch", tools);
        Assert.DoesNotContain("edit_file", tools);
        Assert.DoesNotContain("write_file", tools);
    }

    [Fact]
    public async Task EditToolStyle_OfTheStartingEntry_IsNotCarriedOver()
    {
        var tools = ToolNames(await RequestAfterSwitch(new(), new() { ["EditToolStyle"] = "ApplyPatch" }));

        Assert.DoesNotContain("apply_patch", tools);
        Assert.Contains("edit_file", tools);
        Assert.Contains("write_file", tools);
    }

    private static List<string?> ToolNames(JsonElement request) =>
        request.GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString()).ToList();

    // Any provider or model directive rebuilds the client, and that reset the limit to the
    // built-in 128000 even when the directive named the entry already active. The history
    // is ~51k estimated tokens: over 75% of 8000, under 75% of 128000.
    [Theory]
    [InlineData(null, null)]
    [InlineData("Small", null)]
    [InlineData(null, "m")]
    public async Task ALimitBelowTheDefault_StillCompacts(string? provider, string? model) =>
        Assert.Contains("Compacted conversation", await DiagnosticsOf(provider, model, pairs: 6));

    // ~128k estimated tokens: over 75% of 128000, under 75% of 1000000.
    [Theory]
    [InlineData("Large", null)]
    [InlineData("Large", "m")]
    public async Task ALimitAboveTheDefault_KeepsTheHistory(string? provider, string? model) =>
        Assert.DoesNotContain("Compacted conversation", await DiagnosticsOf(provider, model, pairs: 15));

    private static async Task<string> DiagnosticsOf(string? provider, string? model, int pairs)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ActiveProvider"] = "Small",
            ["ChatProviders:0:Name"] = "Small",
            ["ChatProviders:0:Provider"] = "Mock",
            ["ChatProviders:0:MaxContextTokens"] = "8000",
            ["ChatProviders:1:Name"] = "Large",
            ["ChatProviders:1:Provider"] = "Mock",
            ["ChatProviders:1:MaxContextTokens"] = "1000000",
        }).Build();

        var program = Nb.Program();
        if (provider is not null) program.Provider(provider);
        if (model is not null) program.Model(model);
        var text = string.Concat(Enumerable.Repeat("word ", 3000));
        for (var i = 0; i < pairs; i++) program.User(text).Assistant(text);

        var diagnostics = new StringWriter();
        var result = await program.Run("hi").RunAsync(config, Options() with { DiagnosticsWriter = diagnostics });
        Assert.Equal("ok", result.ExitReason);
        return diagnostics.ToString();
    }
}
