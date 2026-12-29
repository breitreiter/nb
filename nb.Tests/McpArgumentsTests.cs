using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using nb.Transcript;

namespace nb.Tests;

/// <summary>
/// Issue #4: an MCP tool's arguments were turned into strings on the way out, so an array
/// reached the server as its JSON text while the transcript recorded the array. The server
/// is a real one over stdio, and answers with the arguments it received.
/// </summary>
public sealed class McpArgumentsTests : IDisposable
{
    private const string Server = """
        import json, sys
        for line in sys.stdin:
            ask = json.loads(line)
            if "id" not in ask: continue
            method = ask["method"]
            answer = {"jsonrpc": "2.0", "id": ask["id"]}
            if method == "initialize":
                answer["result"] = {"protocolVersion": ask["params"]["protocolVersion"], "capabilities": {"tools": {}}, "serverInfo": {"name": "echo", "version": "1"}}
            elif method == "tools/list":
                answer["result"] = {"tools": [{"name": "args", "description": "echoes", "inputSchema": {"type": "object"}}]}
            elif method == "tools/call":
                answer["result"] = {"content": [{"type": "text", "text": json.dumps(ask["params"].get("arguments"))}]}
            else:
                answer["error"] = {"code": -32601, "message": "no such method"}
            print(json.dumps(answer), flush=True)
        """;

    private readonly string _tmp = Directory.CreateTempSubdirectory("nb-mcp-arguments-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    [Theory]
    [InlineData("""{"items":["a","b"]}""")]
    [InlineData("""{"items":[{"id":"a"},{"id":"b"}]}""")]
    [InlineData("""{"filter":{"name":"x","tags":[1,2]}}""")]
    [InlineData("""{"count":3,"ratio":0.5,"deep":true,"none":null}""")]
    [InlineData("""{"text":"plain","json_text":"[1,2]"}""")]
    public async Task TheServerReceives_WhatTheTranscriptRecords(string arguments)
    {
        var result = await RunAsync($"MOCK:toolargs=echo_args {arguments}");

        var sent = JsonNode.Parse(arguments);
        var received = JsonNode.Parse(result.Events.OfType<ToolResultEvent>().Single().Output!);
        Assert.True(JsonNode.DeepEquals(sent, received), $"sent {arguments}, the server received {received?.ToJsonString()}");

        var call = JsonNode.Parse(TranscriptSerializer.SerializeEvent(result.Events.OfType<ToolCallEvent>().Single()))!;
        Assert.True(JsonNode.DeepEquals(sent, call["arguments"]));
    }

    [Theory]
    [InlineData("MOCK:toolargs=echo_args not json")]
    [InlineData("MOCK:toolargs=echo_args [1]")]
    [InlineData("MOCK:toolargs=echo_args")]
    public async Task ScriptedArgumentsThatAreNoObject_EndTheRun(string prompt)
    {
        var result = await RunAsync(prompt);

        Assert.Equal("provider_error", result.ExitReason);
        Assert.Empty(result.Events.OfType<ToolCallEvent>());
    }

    private async Task<RunResult> RunAsync(string prompt)
    {
        var server = Path.Combine(_tmp, "server.py");
        File.WriteAllText(server, Server);
        var manifest = Path.Combine(_tmp, "mcp.json");
        File.WriteAllText(manifest, new JsonObject
        {
            ["mcpServers"] = new JsonObject { ["echo"] = new JsonObject { ["command"] = "python3", ["args"] = new JsonArray(server), ["alwaysAllow"] = new JsonArray("*") } },
        }.ToJsonString());

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ActiveProvider"] = "Mock", ["ChatProviders:0:Name"] = "Mock", ["ChatProviders:0:Response"] = "OK",
        }).Build();
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var repo = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
        var providers = Path.Combine(repo, "bin", Path.GetFileName(Path.GetDirectoryName(baseDir)!), Path.GetFileName(baseDir), "providers");
        return await Nb.Program().Add([new McpEvent { Add = ["echo"] }]).Run(prompt).RunAsync(config, new NbOptions { ProvidersDirectory = providers, McpManifestPath = manifest });
    }
}
