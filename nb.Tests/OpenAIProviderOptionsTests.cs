using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using nb.Providers;
using Spectre.Console;

namespace nb.Tests;

/// <summary>
/// Wire-level tests for Issue #14: OpenAI and LocalLlm provider support for
/// <c>Api</c> (<c>"chat"</c> / <c>"responses"</c>) and <c>ReasoningEffort</c>
/// (<c>"none"</c>, <c>"minimal"</c>, <c>"low"</c>, <c>"medium"</c>, <c>"high"</c>, <c>"xhigh"</c>).
///
/// Each test points <c>Endpoint</c> at a loopback HTTP listener and asserts on the
/// exact request path, headers, and serialized JSON body put on the wire.
/// </summary>
public class OpenAIProviderOptionsTests
{
    private sealed class BodyCapturingListener : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly TaskCompletionSource<CapturedRequest> _first = new();
        private int _requestCount;

        public sealed record CapturedRequest(
            string Path,
            IReadOnlyDictionary<string, string> Headers,
            string Body);

        public string Prefix { get; }
        public int RequestCount => Volatile.Read(ref _requestCount);

        public BodyCapturingListener()
        {
            var port = FreePort();
            Prefix = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Prefix);
            _listener.Start();
            _ = Task.Run(Accept);
        }

        private async Task Accept()
        {
            try
            {
                var ctx = await _listener.GetContextAsync();
                Interlocked.Increment(ref _requestCount);
                var headers = ctx.Request.Headers.AllKeys
                    .Where(k => k is not null)
                    .ToDictionary(k => k!, k => ctx.Request.Headers[k] ?? "", StringComparer.OrdinalIgnoreCase);

                string body;
                using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    body = await reader.ReadToEndAsync();

                _first.TrySetResult(new CapturedRequest(ctx.Request.Url?.AbsolutePath ?? "", headers, body));

                ctx.Response.StatusCode = 400;
                ctx.Response.ContentType = "application/json";
                await using var resp = ctx.Response.OutputStream;
                await resp.WriteAsync("{\"error\":{\"message\":\"stop\"}}"u8.ToArray());
            }
            catch (Exception ex)
            {
                _first.TrySetException(ex);
            }
        }

        public async Task<CapturedRequest> FirstRequest()
        {
            var done = await Task.WhenAny(_first.Task, Task.Delay(TimeSpan.FromSeconds(20)));
            Assert.Same(_first.Task, done);
            return await _first.Task;
        }

        private static int FreePort()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        public void Dispose() { try { _listener.Close(); } catch { } }
    }

    private static NbOptions Options()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var tfm = Path.GetFileName(baseDir);
        var config = Path.GetFileName(Path.GetDirectoryName(baseDir)!);
        var repo = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
        return new NbOptions { ProvidersDirectory = Path.Combine(repo, "bin", config, tfm, "providers") };
    }

    private static IConfiguration Entry(Dictionary<string, string?> fields)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ActiveProvider"] = "Target",
            ["Harness"] = "nb",
            ["ChatProviders:0:Name"] = "Target",
            ["ChatProviders:0:MaxRetries"] = "0",
        };
        foreach (var (k, v) in fields) settings["ChatProviders:0:" + k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static async Task<BodyCapturingListener.CapturedRequest> CaptureRequest(
        BodyCapturingListener listener, IConfiguration config)
    {
        var run = Task.Run(async () =>
        {
            try { await Nb.Program().Run("hi").RunAsync(config, Options()); }
            catch { }
        });

        var captured = await listener.FirstRequest();
        await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20)));
        return captured;
    }

    [Theory]
    [InlineData("OpenAI")]
    [InlineData("LocalLlm")]
    public async Task DefaultApi_HitsChatCompletions_AndOmitsReasoningEffortWhenUnset(string provider)
    {
        using var listener = new BodyCapturingListener();

        var req = await CaptureRequest(listener, Entry(new()
        {
            ["Provider"] = provider,
            ["Endpoint"] = listener.Prefix + "v1",
            ["Model"] = "gpt-6.2-sol",
            ["ApiKey"] = "test-key",
        }));

        Assert.Equal("/v1/chat/completions", req.Path);
        using var doc = JsonDocument.Parse(req.Body);
        Assert.Equal("gpt-6.2-sol", doc.RootElement.GetProperty("model").GetString());
        Assert.False(doc.RootElement.TryGetProperty("reasoning_effort", out _));
        Assert.True(doc.RootElement.TryGetProperty("tools", out var tools) && tools.GetArrayLength() > 0);
    }

    [Theory]
    [InlineData("OpenAI")]
    [InlineData("LocalLlm")]
    public async Task ApiResponses_HitsResponsesEndpoint_PreservingEndpointHeadersAndTools(string provider)
    {
        using var listener = new BodyCapturingListener();

        var req = await CaptureRequest(listener, Entry(new()
        {
            ["Provider"] = provider,
            ["Endpoint"] = listener.Prefix + "gw/v1",
            ["Model"] = "gpt-6.2-sol",
            ["ApiKey"] = "upstream-key",
            ["Headers:cf-aig-authorization"] = "Bearer gw-token",
            ["Api"] = "responses",
            ["MaxOutputTokens"] = "4096",
        }));

        Assert.Equal("/gw/v1/responses", req.Path);
        Assert.Equal("Bearer upstream-key", req.Headers["Authorization"]);
        Assert.Equal("Bearer gw-token", req.Headers["cf-aig-authorization"]);

        using var doc = JsonDocument.Parse(req.Body);
        Assert.Equal("gpt-6.2-sol", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(4096, doc.RootElement.GetProperty("max_output_tokens").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("reasoning", out _));
        Assert.True(doc.RootElement.TryGetProperty("tools", out var tools) && tools.GetArrayLength() > 0);
    }

    [Theory]
    [InlineData("OpenAI", "none", "none")]
    [InlineData("OpenAI", "minimal", "minimal")]
    [InlineData("OpenAI", "low", "low")]
    [InlineData("OpenAI", "medium", "medium")]
    [InlineData("OpenAI", "high", "high")]
    [InlineData("OpenAI", "xhigh", "xhigh")]
    [InlineData("LocalLlm", "none", "none")]
    [InlineData("LocalLlm", " High ", "high")]
    [InlineData("LocalLlm", "xhigh", "xhigh")]
    public async Task ChatCompletions_SendsConfiguredReasoningEffortWithToolsAndPreservesOtherOptions(
        string provider, string configuredEffort, string expectedWireValue)
    {
        using var listener = new BodyCapturingListener();

        var req = await CaptureRequest(listener, Entry(new()
        {
            ["Provider"] = provider,
            ["Endpoint"] = listener.Prefix + "v1",
            ["Model"] = "gpt-6.2-sol",
            ["ApiKey"] = "test-key",
            ["Api"] = "chat",
            ["ReasoningEffort"] = configuredEffort,
            ["MaxOutputTokens"] = "2048",
            ["Temperature"] = "0.3",
        }));

        Assert.Equal("/v1/chat/completions", req.Path);
        using var doc = JsonDocument.Parse(req.Body);
        Assert.Equal("gpt-6.2-sol", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(expectedWireValue, doc.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.Equal(2048, doc.RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal(0.3, doc.RootElement.GetProperty("temperature").GetDouble(), precision: 3);
        Assert.True(doc.RootElement.TryGetProperty("tools", out var tools) && tools.GetArrayLength() > 0);
    }

    [Theory]
    [InlineData("OpenAI", "none", "none")]
    [InlineData("OpenAI", "minimal", "minimal")]
    [InlineData("OpenAI", "low", "low")]
    [InlineData("OpenAI", "medium", "medium")]
    [InlineData("OpenAI", "high", "high")]
    [InlineData("OpenAI", "xhigh", "xhigh")]
    [InlineData("LocalLlm", "none", "none")]
    [InlineData("LocalLlm", " Medium ", "medium")]
    [InlineData("LocalLlm", "xhigh", "xhigh")]
    public async Task ResponsesApi_SendsConfiguredReasoningEffortWithToolsAndPreservesOtherOptions(
        string provider, string configuredEffort, string expectedWireValue)
    {
        using var listener = new BodyCapturingListener();

        var req = await CaptureRequest(listener, Entry(new()
        {
            ["Provider"] = provider,
            ["Endpoint"] = listener.Prefix + "v1",
            ["Model"] = "gpt-6.2-sol",
            ["ApiKey"] = "test-key",
            ["Api"] = "responses",
            ["ReasoningEffort"] = configuredEffort,
            ["MaxOutputTokens"] = "3072",
        }));

        Assert.Equal("/v1/responses", req.Path);
        using var doc = JsonDocument.Parse(req.Body);
        Assert.Equal("gpt-6.2-sol", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(expectedWireValue, doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.Equal(3072, doc.RootElement.GetProperty("max_output_tokens").GetInt32());
        Assert.True(doc.RootElement.TryGetProperty("tools", out var tools) && tools.GetArrayLength() > 0);
    }

    [Theory]
    [InlineData("OpenAI")]
    [InlineData("LocalLlm")]
    public async Task InvalidApi_FailsFastWithoutCallingEndpoint(string provider)
    {
        using var listener = new BodyCapturingListener();
        var config = Entry(new()
        {
            ["Provider"] = provider,
            ["Endpoint"] = listener.Prefix + "v1",
            ["Model"] = "gpt-6.2-sol",
            ["ApiKey"] = "test-key",
            ["Api"] = "completions-v2",
        });

        await Assert.ThrowsAsync<NbStartupException>(() =>
            Nb.Program().Run("hi").RunAsync(config, Options()));
        Assert.Equal(0, listener.RequestCount);

        var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(output) });
        console.Profile.Width = 240;
        var pm = new ProviderManager(Options().ProvidersDirectory, console);
        Assert.Null(pm.TryCreateChatClient(config));
        Assert.Contains("Api must be \"chat\" or \"responses\", not \"completions-v2\"", output.ToString());
    }

    [Theory]
    [InlineData("OpenAI")]
    [InlineData("LocalLlm")]
    public async Task InvalidReasoningEffort_FailsFastWithoutCallingEndpoint(string provider)
    {
        using var listener = new BodyCapturingListener();
        var config = Entry(new()
        {
            ["Provider"] = provider,
            ["Endpoint"] = listener.Prefix + "v1",
            ["Model"] = "gpt-6.2-sol",
            ["ApiKey"] = "test-key",
            ["ReasoningEffort"] = "turbo",
        });

        await Assert.ThrowsAsync<NbStartupException>(() =>
            Nb.Program().Run("hi").RunAsync(config, Options()));
        Assert.Equal(0, listener.RequestCount);

        var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(output) });
        console.Profile.Width = 240;
        var pm = new ProviderManager(Options().ProvidersDirectory, console);
        Assert.Null(pm.TryCreateChatClient(config));
        Assert.Contains(
            "ReasoningEffort must be \"none\", \"minimal\", \"low\", \"medium\", \"high\" or \"xhigh\", not \"turbo\"",
            output.ToString());
    }

    [Fact]
    public async Task OpenAI_ApiResponses_WorksInStoredKeysGatewayModeWithoutApiKey()
    {
        using var listener = new BodyCapturingListener();

        var req = await CaptureRequest(listener, Entry(new()
        {
            ["Provider"] = "OpenAI",
            ["Endpoint"] = listener.Prefix + "v1",
            ["Model"] = "gpt-6.2-sol",
            ["Headers:cf-aig-authorization"] = "Bearer gw-only-token",
            ["Api"] = "responses",
            ["ReasoningEffort"] = "none",
        }));

        Assert.Equal("/v1/responses", req.Path);
        Assert.Equal("Bearer gw-only-token", req.Headers["cf-aig-authorization"]);
        using var doc = JsonDocument.Parse(req.Body);
        Assert.Equal("none", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
    }

    /// <summary>
    /// End-to-end check for Issue #14's done criterion: an OpenAI Responses API entry
    /// with explicit ReasoningEffort drives a multi-turn native tool loop to exit_reason ok.
    /// </summary>
    [Theory]
    [InlineData("OpenAI")]
    [InlineData("LocalLlm")]
    public async Task ResponsesApi_CompletesMultiTurnToolLoopWithReasoningEffort(string provider)
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var prefix = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        var requests = new List<(string Path, string Body)>();
        var turn1Payload =
            "event: response.created\n" +
            "data: {\"type\":\"response.created\",\"sequence_number\":0,\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1700000000,\"status\":\"in_progress\",\"model\":\"gpt-6.2-sol\",\"output\":[]}}\n\n" +
            "event: response.output_item.added\n" +
            "data: {\"type\":\"response.output_item.added\",\"sequence_number\":1,\"output_index\":0,\"item\":{\"id\":\"fc_1\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_1\",\"name\":\"list_dir\",\"arguments\":\"\"}}\n\n" +
            "event: response.function_call_arguments.delta\n" +
            "data: {\"type\":\"response.function_call_arguments.delta\",\"sequence_number\":2,\"item_id\":\"fc_1\",\"output_index\":0,\"delta\":\"{}\"}\n\n" +
            "event: response.function_call_arguments.done\n" +
            "data: {\"type\":\"response.function_call_arguments.done\",\"sequence_number\":3,\"item_id\":\"fc_1\",\"output_index\":0,\"arguments\":\"{}\"}\n\n" +
            "event: response.output_item.done\n" +
            "data: {\"type\":\"response.output_item.done\",\"sequence_number\":4,\"output_index\":0,\"item\":{\"id\":\"fc_1\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_1\",\"name\":\"list_dir\",\"arguments\":\"{}\"}}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"sequence_number\":5,\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1700000000,\"status\":\"completed\",\"model\":\"gpt-6.2-sol\",\"output\":[{\"id\":\"fc_1\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_1\",\"name\":\"list_dir\",\"arguments\":\"{}\"}],\"usage\":{\"input_tokens\":10,\"output_tokens\":5,\"total_tokens\":15}}}\n\n";

        var turn2Payload =
            "event: response.created\n" +
            "data: {\"type\":\"response.created\",\"sequence_number\":0,\"response\":{\"id\":\"resp_2\",\"object\":\"response\",\"created_at\":1700000001,\"status\":\"in_progress\",\"model\":\"gpt-6.2-sol\",\"output\":[]}}\n\n" +
            "event: response.output_item.added\n" +
            "data: {\"type\":\"response.output_item.added\",\"sequence_number\":1,\"output_index\":0,\"item\":{\"id\":\"msg_1\",\"type\":\"message\",\"status\":\"in_progress\",\"role\":\"assistant\",\"content\":[]}}\n\n" +
            "event: response.output_text.delta\n" +
            "data: {\"type\":\"response.output_text.delta\",\"sequence_number\":2,\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":\"Done.\"}\n\n" +
            "event: response.output_text.done\n" +
            "data: {\"type\":\"response.output_text.done\",\"sequence_number\":3,\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"text\":\"Done.\"}\n\n" +
            "event: response.output_item.done\n" +
            "data: {\"type\":\"response.output_item.done\",\"sequence_number\":4,\"output_index\":0,\"item\":{\"id\":\"msg_1\",\"type\":\"message\",\"status\":\"completed\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Done.\",\"annotations\":[]}]}}\n\n" +
            "event: response.completed\n" +
            "data: {\"type\":\"response.completed\",\"sequence_number\":5,\"response\":{\"id\":\"resp_2\",\"object\":\"response\",\"created_at\":1700000001,\"status\":\"completed\",\"model\":\"gpt-6.2-sol\",\"output\":[{\"id\":\"msg_1\",\"type\":\"message\",\"status\":\"completed\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Done.\",\"annotations\":[]}]}],\"usage\":{\"input_tokens\":20,\"output_tokens\":4,\"total_tokens\":24}}}\n\n";

        var server = Task.Run(async () =>
        {
            for (var turn = 0; turn < 2; turn++)
            {
                var ctx = await listener.GetContextAsync();
                string body;
                using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                    body = await reader.ReadToEndAsync();
                requests.Add((ctx.Request.Url?.AbsolutePath ?? "", body));

                var bytes = Encoding.UTF8.GetBytes(turn == 0 ? turn1Payload : turn2Payload);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/event-stream";
                await using var resp = ctx.Response.OutputStream;
                await resp.WriteAsync(bytes);
            }
        });

        var config = Entry(new()
        {
            ["Provider"] = provider,
            ["Endpoint"] = prefix + "v1",
            ["Model"] = "gpt-6.2-sol",
            ["ApiKey"] = "test-key",
            ["Api"] = "responses",
            ["ReasoningEffort"] = "medium",
        });

        var result = await Nb.Program().Run("list files").RunAsync(config, Options());
        await server.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("ok", result.ExitReason);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Done.", result.Answer);
        Assert.Equal("gpt-6.2-sol", result.Model);
        Assert.Equal(2, requests.Count);

        foreach (var (path, body) in requests)
        {
            Assert.Equal("/v1/responses", path);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("medium", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        }

        // Second request must carry the tool result back to the Responses API.
        Assert.Contains("function_call_output", requests[1].Body);
        Assert.Contains("call_1", requests[1].Body);
    }
}
