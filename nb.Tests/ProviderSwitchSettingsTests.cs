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
    private static async Task<JsonElement> RequestAfterSwitch(Dictionary<string, string?> switchedTo)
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
}
