using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace nb.Tests;

/// <summary>
/// The Anthropic provider asks for prompt caching, and the trailer says what came of it.
/// Before this nb sent no <c>cache_control</c> at all, so every round of a tool loop
/// bought its whole history again at the full input price.
///
/// Both halves are facts about the wire, so a loopback listener stands in for the API:
/// it records the request body and answers with a streamed reply whose usage reports a
/// cache read and a cache write.
/// </summary>
public class PromptCacheTests
{
    // 4 uncached + 100 read + 20 written = 124 input tokens.
    // message_delta repeats the cumulative input counts, as the API's does; SDK 12.x takes
    // its usage from that event alone.
    private const string StreamedReply =
        "event: message_start\n" +
        "data: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude-sonnet-5\",\"content\":[],\"stop_reason\":null,\"stop_sequence\":null,\"usage\":{\"input_tokens\":4,\"cache_creation_input_tokens\":20,\"cache_read_input_tokens\":100,\"output_tokens\":1}}}\n\n" +
        "event: content_block_start\n" +
        "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
        "event: content_block_delta\n" +
        "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"hello\"}}\n\n" +
        "event: content_block_stop\n" +
        "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n" +
        "event: message_delta\n" +
        "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null},\"usage\":{\"input_tokens\":4,\"cache_creation_input_tokens\":20,\"cache_read_input_tokens\":100,\"output_tokens\":3}}\n\n" +
        "event: message_stop\n" +
        "data: {\"type\":\"message_stop\"}\n\n";

    private static async Task<(JsonElement Request, RunResult Result)> Run(string? promptCache)
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var prefix = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var served = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            using var reader = new StreamReader(ctx.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            ctx.Response.ContentType = "text/event-stream";
            await using (var output = ctx.Response.OutputStream)
                await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(StreamedReply));
            return JsonDocument.Parse(body).RootElement;
        });

        var settings = new Dictionary<string, string?>
        {
            ["ActiveProvider"] = "A",
            ["ChatProviders:0:Name"] = "A",
            ["ChatProviders:0:Provider"] = "Anthropic",
            ["ChatProviders:0:Endpoint"] = prefix.TrimEnd('/'),
            ["ChatProviders:0:Model"] = "claude-sonnet-5",
            ["ChatProviders:0:ApiKey"] = "k",
            ["ChatProviders:0:MaxOutputTokens"] = "2000",
            ["ChatProviders:0:MaxRetries"] = "0",
            ["ChatProviders:0:PromptCache"] = promptCache,
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var result = await Nb.Program().System("You are terse.").Run("hi").RunAsync(config, Options());
        return (await served.WaitAsync(TimeSpan.FromSeconds(20)), result);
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
    public async Task ARequestAsksForCachingAtTheSystemPromptAndAtItsEnd()
    {
        var (request, _) = await Run(promptCache: null);

        Assert.Equal("ephemeral", request.GetProperty("cache_control").GetProperty("type").GetString());

        var system = request.GetProperty("system");
        var lastBlock = system[system.GetArrayLength() - 1];
        Assert.Equal("ephemeral", lastBlock.GetProperty("cache_control").GetProperty("type").GetString());

        // Supplying the request object must not cost the request anything nb set.
        Assert.Equal("claude-sonnet-5", request.GetProperty("model").GetString());
        Assert.Equal(2000, request.GetProperty("max_tokens").GetInt32());
        Assert.Equal("hi", request.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task AnHourLongTtlAppliesToBothBreakpoints()
    {
        var (request, _) = await Run(promptCache: "1h");

        Assert.Equal("1h", request.GetProperty("cache_control").GetProperty("ttl").GetString());
        var system = request.GetProperty("system");
        Assert.Equal("1h", system[system.GetArrayLength() - 1].GetProperty("cache_control").GetProperty("ttl").GetString());
    }

    [Fact]
    public async Task OffSendsNoCacheControlAnywhere()
    {
        var (request, _) = await Run(promptCache: "off");

        Assert.DoesNotContain("cache_control", request.GetRawText());
    }

    [Fact]
    public async Task TheTrailerBreaksCacheReadsAndWritesOutOfInput()
    {
        var (_, result) = await Run(promptCache: null);

        Assert.Equal(124, result.Usage!.Input);
        Assert.Equal(100, result.Usage.CacheRead);
        Assert.Equal(20, result.Usage.CacheWrite);
    }
}
