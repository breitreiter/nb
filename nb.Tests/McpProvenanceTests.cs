using System.Text.Json.Nodes;
using Atif.Net;
using Microsoft.Extensions.Configuration;
using nb.Transcript;

namespace nb.Tests;

/// <summary>
/// A call to an MCP server's tool says which server and which tool, in every record nb writes
/// (auspex issue 30): auspex gives such a call its kind by it. The server is a real one, over stdio.
/// </summary>
public sealed class McpProvenanceTests : IDisposable
{
    // Just enough of MCP for a client to connect, list one tool and call it.
    private const string Server = """
        import json, sys
        for line in sys.stdin:
            ask = json.loads(line)
            if "id" not in ask: continue
            method = ask["method"]
            answer = {"jsonrpc": "2.0", "id": ask["id"]}
            if method == "initialize":
                answer["result"] = {"protocolVersion": ask["params"]["protocolVersion"], "capabilities": {"tools": {}}, "serverInfo": {"name": "notes", "version": "1"}}
            elif method == "tools/list":
                answer["result"] = {"tools": [{"name": "find_all", "description": "finds", "inputSchema": {"type": "object"}}]}
            elif method == "tools/call":
                answer["result"] = {"content": [{"type": "text", "text": "three notes"}]}
            else:
                answer["error"] = {"code": -32601, "message": "no such method"}
            print(json.dumps(answer), flush=True)
        """;

    private readonly string _tmp = Directory.CreateTempSubdirectory("nb-mcp-provenance-").FullName;

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    [Fact]
    public async Task AnMcpCall_NamesItsServerAndTool_InTheTranscriptAndBothTrajectories()
    {
        var result = await RunAsync("MOCK:tool=my_notes_find_all x");

        var call = result.Events.OfType<ToolCallEvent>().Single();
        Assert.Equal("my_notes_find_all", call.Name);
        Assert.Equal(new McpToolRef("my_notes", "find_all"), call.Mcp);
        Assert.Contains("three notes", result.Events.OfType<ToolResultEvent>().Single().Output);

        var line = TranscriptSerializer.SerializeEvent(call);
        Assert.Equal("""{"server":"my_notes","tool":"find_all"}""", JsonNode.Parse(line)!["mcp"]!.ToJsonString());
        Assert.Equal(call.Mcp, Assert.IsType<ToolCallEvent>(TranscriptSerializer.ParseLine(line, 1)).Mcp);

        var v1 = result.TrajectoryV1()["steps"]!.AsArray().SelectMany(s => s!["tool_calls"]?.AsArray() ?? []).Single()!;
        Assert.Equal("""{"server":"my_notes","tool":"find_all"}""", v1["extra"]!["mcp"]!.ToJsonString());

        var stream = new MemoryStream();
        result.Trajectory().Save(stream);
        stream.Position = 0;
        var read = AtifTrajectoriesDocument.Load(stream);
        Assert.Empty(read.Findings);
        var canonical = read.Trajectories.Single().Steps.SelectMany(s => s.Actions ?? []).Single().Canonical!;
        Assert.Equal(("mcp_tool", "my_notes", "find_all"), (canonical.Type, canonical.Mcp!.ServerName, canonical.Mcp.ToolName));
    }

    [Fact]
    public async Task AnyOtherCall_SaysNothingOfMcp()
    {
        var result = await RunAsync("MOCK:tool=bash echo hi");

        Assert.Null(result.Events.OfType<ToolCallEvent>().Single().Mcp);
        Assert.Null(result.TrajectoryV1()["steps"]!.AsArray().SelectMany(s => s!["tool_calls"]?.AsArray() ?? []).Single()!["extra"]!["mcp"]);
        Assert.Null(result.Trajectory().Trajectories.Single().Steps.SelectMany(s => s.Actions ?? []).Single().Canonical);
    }

    private async Task<RunResult> RunAsync(string prompt)
    {
        var server = Path.Combine(_tmp, "server.py");
        File.WriteAllText(server, Server);
        var manifest = Path.Combine(_tmp, "mcp.json");
        File.WriteAllText(manifest, new JsonObject
        {
            ["mcpServers"] = new JsonObject { ["my_notes"] = new JsonObject { ["command"] = "python3", ["args"] = new JsonArray(server), ["alwaysAllow"] = new JsonArray("*") } },
        }.ToJsonString());

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ActiveProvider"] = "Mock", ["Harness"] = "nb", ["Trust"] = "false",
            ["ChatProviders:0:Name"] = "Mock", ["ChatProviders:0:Response"] = "OK",
        }).Build();
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var repo = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
        var providers = Path.Combine(repo, "bin", Path.GetFileName(Path.GetDirectoryName(baseDir)!), Path.GetFileName(baseDir), "providers");
        return await Nb.Program().Add([new McpEvent { Add = ["my_notes"] }]).Run(prompt).RunAsync(config, new NbOptions { ProvidersDirectory = providers, McpManifestPath = manifest });
    }
}
