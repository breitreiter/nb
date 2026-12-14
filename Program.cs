using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Spectre.Console;
using nb.Providers;
using nb.Harness;
using nb.MCP;
using nb.Shell;
using nb.Transcript;
using nb.Utilities;

namespace nb;


public class Program
{
    // Static services used by the CLI shell. The engine itself is assembled by
    // nb.Core (NbRuntime / Nb.RunAsync); these cover the two shell-only paths:
    // --dump-tools (needs an McpManager) and --validate (needs the provider list).
    private static McpManager _mcpManager = new McpManager();
    private static ConfigurationService _configurationService = null!;
    private static ProviderManager _providerManager = new ProviderManager();

    private static bool _verbose = false;
    private static bool _dumpTools = false;
    private static bool _showHelp = false;
    private static string _outputMode = "jsonl"; // jsonl | porcelain
    private static string? _seedFile = null;
    private static string? _trajectoryFile = null;
    private static string? _configPath = null;
    private static string? _programFile = null;        // program path, "-" for stdin, or null
    private static string? _mcpManifest = null;
    private static bool _validate = false;
    private static bool _resolve = false;
    private static bool _compile = false;
    private static bool _showVersion = false;
    private static bool _acp = false;
    private static bool _judge = false;
    private static string? _sheetFile = null;
    private static string? _judgeProvider = null;
    private static string[]? _judgeSaid = null;

    private static string[] ParseFlags(string[] args)
    {
        var remainingArgs = new List<string>();

        // NB_OUTPUT seeds the flag default; an explicit --output below wins.
        var envOutput = Environment.GetEnvironmentVariable("NB_OUTPUT");
        if (!string.IsNullOrEmpty(envOutput))
        {
            _outputMode = envOutput.ToLowerInvariant();
            if (_outputMode is not ("jsonl" or "porcelain"))
            {
                Console.Error.WriteLine($"Error: unknown NB_OUTPUT mode '{_outputMode}'. Valid modes: jsonl, porcelain.");
                Environment.Exit(1);
            }
        }

        // NB_TRAJECTORY likewise seeds --trajectory: a harness that starts nb through a script
        // it doesn't own (proctor's runner) reaches it by environment, not argv.
        if (Environment.GetEnvironmentVariable("NB_TRAJECTORY") is { Length: > 0 } envTrajectory)
            _trajectoryFile = envTrajectory;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--verbose")
            {
                _verbose = true;
            }
            else if (args[i] == "--dump-tools")
            {
                _dumpTools = true;
            }
            else if (args[i] == "--output" && i + 1 < args.Length)
            {
                _outputMode = args[++i].ToLowerInvariant();
                if (_outputMode is not ("jsonl" or "porcelain"))
                {
                    Console.Error.WriteLine($"Error: unknown --output mode '{_outputMode}'. Valid modes: jsonl, porcelain.");
                    Environment.Exit(1);
                }
            }
            else if (args[i] == "--seed" && i + 1 < args.Length)
            {
                _seedFile = args[++i];
            }
            else if (args[i] == "--trajectory" && i + 1 < args.Length)
            {
                _trajectoryFile = args[++i];
            }
            else if (args[i] == "--config" && i + 1 < args.Length)
            {
                _configPath = args[++i];
            }
            else if (args[i] == "--mcp" && i + 1 < args.Length)
            {
                _mcpManifest = args[++i];
            }
            else if (args[i] == "--validate")
            {
                _validate = true;
            }
            else if (args[i] == "--resolve")
            {
                _resolve = true;
            }
            else if (args[i] == "--compile")
            {
                _compile = true;
            }
            else if (args[i] == "--acp")
            {
                _acp = true;
            }
            else if (args[i] == "--judge")
            {
                _judge = true;
            }
            else if (args[i] == "--sheet" && i + 1 < args.Length)
            {
                _sheetFile = args[++i];
            }
            else if (args[i] == "--provider" && i + 1 < args.Length)
            {
                _judgeProvider = args[++i];
            }
            else if (args[i] == "--said" && i + 1 < args.Length)
            {
                _judgeSaid = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
            else if (args[i] == "--version")
            {
                _showVersion = true;
            }
            else if (args[i] == "--help" || args[i] == "-h")
            {
                _showHelp = true;
            }
            else
            {
                remainingArgs.Add(args[i]);
            }
        }

        return remainingArgs.ToArray();
    }

    public static async Task Main(string[] args)
    {
        var remainingArgs = ParseFlags(args);

        // Before anything else: no config to load, no console to re-point, and
        // notably no stdin check — `nb --version` answers "what would run" without
        // needing a program, which is the whole point of asking.
        if (_showVersion)
        {
            Console.WriteLine(NbVersion.Current);
            return;
        }

        // The input is a program: a positional file, `-`, or piped stdin. nb is not
        // a chat client: there is no positional prompt, and no interactive mode.
        if (remainingArgs.Length > 1)
        {
            Console.Error.WriteLine("Error: expected at most one program (a file path or '-'). nb runs conversation-programs, not prompts.");
            Environment.Exit(1);
        }
        // Under --acp stdin is the protocol, never the program.
        _programFile = remainingArgs.Length == 1 ? remainingArgs[0]
            : (Console.IsInputRedirected && !_acp ? "-" : null);
        if (_acp && _programFile == "-")
        {
            Console.Error.WriteLine("Error: --acp reads the protocol on stdin, so its program must be a file.");
            Environment.Exit(1);
        }

        // All chrome (streamed render, tool noise, warnings) goes to stderr so stdout
        // carries only the transcript. One seam: every AnsiConsole.* call relocates with this.
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(Console.Error),
        });

        // Honor NO_COLOR (https://no-color.org). Spectre drops ANSI when output is
        // redirected but does not read NO_COLOR itself; applied after the jsonl swap.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")))
            AnsiConsole.Profile.Capabilities.ColorSystem = ColorSystem.NoColors;

        if (_showHelp)
        {
            PrintHelp();
            return;
        }

        if (_judge || _sheetFile != null || _judgeProvider != null || _judgeSaid != null)
        {
            await JudgeAsync(remainingArgs);
            return;
        }

        // --dump-tools: connect to MCP servers, write manifest, exit.
        if (_dumpTools)
        {
            try { _mcpManager.LoadConfig(_mcpManifest); }
            catch (Exception ex) when (ex is FileNotFoundException or InvalidOperationException)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.Exit(1);
            }
            await _mcpManager.ConnectAllAsync();
            foreach (var (name, error) in _mcpManager.FailedServers)
                Console.Error.WriteLine($"MCP server '{name}' failed to start: {error}");
            var manifest = _mcpManager.BuildToolManifest();
            var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
            var outputPath = Path.Combine(Directory.GetCurrentDirectory(), "mcp-tools.json");
            await File.WriteAllTextAsync(outputPath, json);
            Console.Error.WriteLine(outputPath);
            _mcpManager.Dispose();
            return;
        }

        // Nothing to run and nothing to inspect. Exit non-zero with help rather than
        // succeeding silently: a bare `nb` used to start a REPL, and a returning user
        // needs to be told the mode is gone rather than left staring at a prompt-less
        // success.
        if (_programFile == null && !_validate && !_resolve && !_compile && !_acp)
        {
            PrintHelp();
            Environment.Exit(2);
        }

        // Build configuration — --config selects a hermetic single-file config,
        // otherwise the layered install/user/project resolution applies. A missing
        // --config file is a fatal config error.
        try
        {
            _configurationService = new ConfigurationService(_configPath);
        }
        catch (FileNotFoundException)
        {
            Console.Error.WriteLine($"Error: config file not found: {_configPath}");
            Environment.Exit(1);
        }

        var config = _configurationService.GetConfiguration();
        UIColors.LoadTheme();

        await RunProgramAsync(config);
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Usage: nb [options] [program-file | -]");
        Console.WriteLine();
        Console.WriteLine("nb evaluates a conversation-program. Give a program file, or '-' / piped");
        Console.WriteLine("stdin to read one from stdin. With no program, nb has nothing to run.");
        Console.WriteLine();
        Console.WriteLine("Options (each varies how a program runs; it never replaces a program verb):");
        Console.WriteLine("  --help, -h              Show this help message");
        Console.WriteLine("  --version               Print nb's version and exit");
        Console.WriteLine("  --output <mode>         jsonl (default) or porcelain. The transcript goes on stdout, chrome on stderr");
        Console.WriteLine("  --seed <file>           Prepend a transcript (jsonl) as premise history before the program runs");
        Console.WriteLine("  --trajectory <file>     Also write the run as an ATIF trajectory (Harbor's format) to this file (env: NB_TRAJECTORY)");
        Console.WriteLine("  --acp                   Serve the program as an ACP agent on stdin/stdout; prompts arrive as session/prompt (the program has no `run`)");
        Console.WriteLine("  --judge --sheet <file>  Judge the message on stdin against an answer sheet, as the oracle does; print the verdict as JSON. --provider <entry> picks the judge; --said <id,id> names the entries already given");
        Console.WriteLine("  --config <file>         Use this config file only (hermetic); default resolves install/user (~/.config/nb)/project (.nb/config.json) + NB_ env vars");
        Console.WriteLine("  --mcp <file>            Use this MCP manifest only (hermetic); default layers mcp.json across install/user/project");
        Console.WriteLine("  --validate              Parse and check the program, run nothing (exit 1 on error)");
        Console.WriteLine("  --resolve               Print the effective envelope at each run point, run nothing");
        Console.WriteLine("  --compile               Parse, resolve @includes (and --seed), print the program as jsonl, run nothing");
        Console.WriteLine("  --verbose               Verbose engine diagnostics (to stderr)");
        Console.WriteLine("  --dump-tools            Write the MCP tool manifest to mcp-tools.json and exit");
        Console.WriteLine();
        Console.WriteLine("Program verbs (source syntax): provider, model, mcp, tools, approval,");
        Console.WriteLine("loop, budget, system, user, assistant, run. See docs/conversation-program-cli.md.");
    }

    // Emit the transcript schema as JSONL on stdout (trailer inline). Chrome has
    // already been diverted to stderr (see the --output seam in Main).
    private static void EmitJsonl(IReadOnlyList<TranscriptEvent> events, ResultEvent trailer)
    {
        var all = new List<TranscriptEvent>(events) { trailer };
        Console.Out.Write(TranscriptSerializer.Serialize(all));
        Console.Out.Flush();
    }

    // Emit the same events as porcelain text on stdout; the run trailer goes to
    // stderr so stdout stays parseable (TOOL/RESULT lines + verbatim prose).
    private static void EmitPorcelain(IReadOnlyList<TranscriptEvent> events, ResultEvent trailer)
    {
        Console.Out.Write(TranscriptPorcelainWriter.Write(events));
        Console.Out.Flush();
        Console.Error.WriteLine(TranscriptPorcelainWriter.Trailer(trailer));
    }

    // Emit a facade RunResult in the resolved mode.
    private static void EmitResult(RunResult result, string mode)
    {
        var trailer = result.Trailer();
        // Written before stdout's trailer, so a reader that sees the run end finds the file.
        if (_trajectoryFile is not null)
            File.WriteAllText(_trajectoryFile, AtifWriter.Serialize(AtifWriter.Write(result.Journal, trailer)));
        if (mode == "porcelain") EmitPorcelain(result.Events, trailer);
        else EmitJsonl(result.Events, trailer);
    }

    // Evaluate a conversation-program: read it (positional file / stdin), optionally
    // prepend a --seed transcript, detect source vs bytecode, then run it through the
    // library facade (which assembles its own engine, connects MCP, evaluates) and
    // emit. --validate / --resolve / --compile inspect without running.
    private static async Task RunProgramAsync(IConfiguration config)
    {
        var warnings = new List<string>();
        List<TranscriptEvent> program;
        try
        {
            program = await BuildProgramAsync(warnings);
        }
        catch (Exception ex) when (ex is TranscriptFormatException or ProgramParseException or FileNotFoundException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Environment.ExitCode = 1;
            return;
        }

        if (_validate) { ValidateProgram(program, config, warnings); return; }
        if (_resolve) { ResolveProgram(program, config); return; }

        // Refuse a directive nb cannot honour rather than dropping it and reporting that
        // at the end of the run: `--validate` already calls these errors, and the run
        // path disagreeing with it is what let an ignored `approval` value cost a whole
        // token budget before saying so. --compile shares the check: it needs no config,
        // so a host compiling for a container learns here rather than inside it.
        var shapeErrors = CheckDirectiveShape(program);
        if (shapeErrors.Count > 0)
        {
            foreach (var e in shapeErrors) Console.Error.WriteLine($"Error: {e}");
            Environment.ExitCode = 1;
            return;
        }

        // --compile: the program as nb would evaluate it — includes resolved, the seed
        // folded in — as the JSONL it also accepts on stdin. Nothing in the output names a
        // file, so it can travel into a container that holds none of them
        // (plans/container-runs.md). Always JSONL, whatever --output says: this is the
        // bytecode, not a rendering of it.
        if (_compile)
        {
            foreach (var w in warnings) Console.Error.WriteLine($"program: {w}");
            TranscriptSerializer.Write(Console.Out, program);
            return;
        }

        if (_acp)
        {
            await ServeAcpAsync(config, program, warnings);
            return;
        }

        RunResult result;
        try
        {
            result = await Nb.RunAsync(config, program, BuildNbOptions());
        }
        catch (Exception ex) when (ex is TranscriptFormatException or SandboxUnavailableException or NbStartupException or McpServerUnavailableException or ProviderUnavailableException)
        {
            // Malformed fabricated tool round, an unhonorable `approval sandbox`, an
            // unassemblable engine, or a selected-but-dead MCP server — fail fast.
            Console.Error.WriteLine($"Error: {ex.Message}");
            Environment.ExitCode = 1;
            return;
        }

        foreach (var w in warnings) Console.Error.WriteLine($"program: {w}");        // parse/seed warnings
        foreach (var w in result.Warnings) Console.Error.WriteLine($"program: {w}"); // evaluator warnings

        EmitResult(result, _outputMode);
        Environment.ExitCode = result.ExitCode;
    }

    // --acp: the program configures one ACP session, served on stdin/stdout. stdout is
    // taken for the protocol first and Console.Out pointed at stderr, so a stray write
    // anywhere in the engine lands in the log instead of corrupting a message.
    private static async Task ServeAcpAsync(IConfiguration config, IReadOnlyList<TranscriptEvent> program, IList<string> warnings)
    {
        if (Acp.AcpServer.RunRefusal(program) is { } refusal)
        {
            Console.Error.WriteLine($"Error: {refusal}");
            Environment.ExitCode = 1;
            return;
        }
        foreach (var w in warnings) Console.Error.WriteLine($"program: {w}");

        var utf8 = new System.Text.UTF8Encoding(false);
        var protocol = new StreamWriter(Console.OpenStandardOutput(), utf8);
        Console.SetOut(Console.Error);

        // A termination signal ends the session the way a closed stdin does: the prompt in
        // flight is cancelled and answered, and its trajectory written, before nb exits.
        using var shutdown = new CancellationTokenSource();
        void Stop(System.Runtime.InteropServices.PosixSignalContext ctx) { ctx.Cancel = true; shutdown.Cancel(); }
        using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, Stop);
        using var interrupt = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, Stop);

        var server = new Acp.AcpServer(config, program, BuildNbOptions(), protocol, Console.Error, _trajectoryFile);
        await server.ServeAsync(new StreamReader(Console.OpenStandardInput(), utf8), shutdown.Token);
    }

    // --judge: one oracle judgement outside a run, for a host that stands in for the user
    // itself. stdin is the message judged; stdout is one line of JSON, whatever the
    // verdict, its warnings in it. A failed call exits 2, as a run's provider_error does.
    private static async Task JudgeAsync(string[] remainingArgs)
    {
        string? usage = !_judge ? "--sheet, --provider and --said belong to --judge; a program names its provider with the `provider` directive."
            : _sheetFile is null ? "--judge needs --sheet <file>, the answer sheet to judge against."
            : remainingArgs.Length > 0 ? "--judge takes no program; the message to judge is read from stdin."
            : _acp || _validate || _resolve || _compile || _seedFile != null || _trajectoryFile != null ? "--judge runs no program, so it takes none of --acp, --validate, --resolve, --compile, --seed or --trajectory."
            : !File.Exists(_sheetFile) ? $"answer sheet not found: {_sheetFile}"
            : null;
        if (usage is not null)
        {
            Console.Error.WriteLine($"Error: {usage}");
            Environment.Exit(1);
        }

        try { _configurationService = new ConfigurationService(_configPath); }
        catch (FileNotFoundException)
        {
            Console.Error.WriteLine($"Error: config file not found: {_configPath}");
            Environment.Exit(1);
        }

        var sheet = await File.ReadAllTextAsync(_sheetFile!);
        var message = Console.IsInputRedirected ? await Console.In.ReadToEndAsync() : "";
        JudgeResult result;
        try { result = await Nb.JudgeAsync(_configurationService.GetConfiguration(), sheet, message, _judgeProvider, BuildNbOptions(), said: _judgeSaid); }
        catch (NbStartupException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Environment.Exit(1);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Error: the judge's provider failed: {ex.Message}");
            Environment.Exit(ExitReasons.ToExitCode(ExitReasons.ProviderError));
            return;
        }

        Console.Out.WriteLine(result.ToJson());
    }

    // The per-invocation facade options carried from the CLI flags. Engine chrome goes
    // to stderr, matching the machine-output contract. Trust / no-tools / bash
    // auto-approve are program/config concerns now, not flags.
    private static NbOptions BuildNbOptions() => new()
    {
        Verbose = _verbose,
        McpManifestPath = _mcpManifest,
        DiagnosticsWriter = Console.Error,
    };

    // Assemble the program: an optional --seed premise prefix, then the body from the
    // positional file / stdin.
    private static async Task<List<TranscriptEvent>> BuildProgramAsync(IList<string> warnings)
    {
        var program = new List<TranscriptEvent>();

        if (_seedFile != null)
        {
            if (!File.Exists(_seedFile))
                throw new FileNotFoundException($"seed file not found: {_seedFile}");
            program.AddRange(TranscriptSerializer.Parse(await File.ReadAllTextAsync(_seedFile), warnings));
        }

        if (_programFile != null)
        {
            // Check first rather than letting File.ReadAllTextAsync decide: it raises
            // FileNotFoundException only when the directory exists, so a missing
            // directory (DirectoryNotFoundException) or a directory passed as the
            // program (UnauthorizedAccessException) would escape the caller's filter
            // and crash. Same shape as --seed above and --config.
            if (_programFile != "-" && !File.Exists(_programFile))
                throw new FileNotFoundException($"program file not found: {_programFile}");

            var source = _programFile == "-"
                ? await Console.In.ReadToEndAsync()
                : await File.ReadAllTextAsync(_programFile);
            program.AddRange(ParseProgramSource(source, warnings));
        }

        return program;
    }

    // --validate: parse succeeded (we got here); report structural warnings and
    // semantic errors (unknown provider, bad approval directive), run nothing. Exit 1
    // on any error, 0 otherwise.
    private static void ValidateProgram(IReadOnlyList<TranscriptEvent> program, IConfiguration config, IList<string> warnings)
    {
        var providers = _providerManager.GetConfiguredProviders(config)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();

        foreach (var ev in program)
        {
            if (ev is ProviderEvent p2 && providers.Count > 0 && !providers.Contains(p2.Name))
                errors.Add($"unknown provider '{p2.Name}'. Configured: {string.Join(", ", providers)}.");
        }

        errors.AddRange(CheckDirectiveShape(program));

        foreach (var w in warnings) Console.Error.WriteLine($"warning: {w}");
        foreach (var e in errors) Console.Error.WriteLine($"error: {e}");

        if (errors.Count > 0)
        {
            Console.Error.WriteLine($"invalid: {errors.Count} error(s).");
            Environment.ExitCode = 1;
        }
        else
        {
            Console.Error.WriteLine($"valid: {program.Count} directive(s).");
        }
    }

    // The config-free half of validation: directives whose value nb cannot honour. The
    // run path checks these too, before spending a token — an unhonorable directive was
    // otherwise dropped silently and only reported in the warning drain *after* the run,
    // which for `approval` means a safety directive going missing for the whole run.
    internal static List<string> CheckDirectiveShape(IReadOnlyList<TranscriptEvent> program)
    {
        var errors = new List<string>();

        foreach (var ev in program)
        {
            switch (ev)
            {
                case ApprovalEvent a when a.Key is not ("bash" or "mcp" or "search" or "fetch" or "default" or "sandbox"):
                    errors.Add($"invalid approval key '{a.Key}'. Valid: bash, mcp, search, fetch, default, sandbox.");
                    break;
                case ApprovalEvent { Key: "default" } a when a.Value is not ("prompt" or "deny"):
                    errors.Add($"invalid approval default '{a.Value}'. Valid: prompt, deny.");
                    break;
                case ApprovalEvent { Key: "search" } a when a.Value is not ("allow" or "prompt"):
                    errors.Add($"invalid approval search '{a.Value}'. Valid: allow, prompt.");
                    break;
                case ApprovalEvent { Key: "fetch" } a when a.Value is not ("allow" or "prompt"):
                    errors.Add($"invalid approval fetch '{a.Value}'. Valid: allow, prompt.");
                    break;
                case ApprovalEvent { Key: "sandbox" } a when !BwrapSandbox.TryParse(a.Value, out _, out _):
                    errors.Add($"invalid approval sandbox '{a.Value}'. Valid: none, bwrap, bwrap-net.");
                    break;
                case LoopEvent { Enabled: true } l when l.Threshold < 2:
                    errors.Add($"invalid loop threshold '{l.Threshold}'. Use an integer >= 2, or 'loop off'.");
                    break;
                // Third of three places the budget key set is written down (the others are
                // ProgramParser's parse error and ProgramEvaluator.ApplyBudget's switch).
                // This one is load-bearing: it hard-errors, where ApplyBudget only warns.
                case BudgetEvent b when b.Key is not ("tokens" or "tool_calls" or "wall_ms" or "oracle_turns"):
                    errors.Add($"invalid budget key '{b.Key}'. Valid: tokens, tool_calls, wall_ms, oracle_turns.");
                    break;
                case BudgetEvent b when b.Value <= 0:
                    errors.Add($"invalid budget value '{b.Value}' for '{b.Key}'. Use a positive integer.");
                    break;

                // `tools` takes nb's canonical names under every harness — see the
                // Vocabulary decision in plans/harness-emulation.md. Unchecked, an
                // unknown name folded into the allow-set and did nothing at all: a
                // program that believed it had removed a tool still exposed it, and
                // nothing said so.
                case ToolsEvent t:
                    foreach (var name in t.Add.Concat(t.Remove))
                        if (!ConversationManager.NativeToolNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                            errors.Add(UnknownNativeTool(name));
                    break;
            }
        }

        return errors;
    }

    /// <summary>
    /// The teaching error for a `tools` name nb does not have. Most of these will be
    /// typos, but the interesting case is a costume's wire name — someone who has read a
    /// transcript full of `Edit` and reasonably assumed that is what a program writes.
    /// </summary>
    private static string UnknownNativeTool(string name) =>
        $"unknown tool '{name}' in a `tools` directive. `tools` names nb's canonical tools, "
        + $"not another harness's names for them. Valid: {string.Join(", ", ConversationManager.NativeToolNames)}.";

    // --resolve: walk the directives without invoking, printing the effective
    // envelope at each run point (the ordering inspector for anywhere-config).
    private static void ResolveProgram(IReadOnlyList<TranscriptEvent> program, IConfiguration config)
    {
        string provider = "(default)", model = "(default)", output = _outputMode;
        // What the evaluator will resolve at the first run: the entry's Harness, or a
        // refusal. Printed as such rather than as `nb`, which a run would not silently get.
        string? harness = null;
        var surfaceDirectives = new List<SurfaceDirectiveEvent>();
        string approvalDefault = "prompt", sandbox = "none";
        int bashRules = 0, mcpRules = 0;
        string loop = "default";
        long? tokenBudget = null, toolCallBudget = null, wallBudget = null;
        int run = 0;

        foreach (var ev in program)
        {
            switch (ev)
            {
                case ProviderEvent p: provider = p.Name; break;
                case ModelEvent m: model = m.Name; break;
                case HarnessEvent h: harness = h.Name; break;
                case SurfaceDirectiveEvent sd: surfaceDirectives.Add(sd); break;
                case ApprovalEvent { Key: "default" } a: approvalDefault = a.Value; break;
                case ApprovalEvent { Key: "sandbox" } a: sandbox = a.Value; break;
                case ApprovalEvent { Key: "bash" }: bashRules++; break;
                case ApprovalEvent { Key: "mcp" }: mcpRules++; break;
                case LoopEvent l: loop = l.Enabled ? $"on({l.Threshold})" : "off"; break;
                case BudgetEvent { Key: "tokens" } b: tokenBudget = b.Value; break;
                case BudgetEvent { Key: "tool_calls" } b: toolCallBudget = b.Value; break;
                case BudgetEvent { Key: "wall_ms" } b: wallBudget = b.Value; break;
                case RunEvent:
                    run++;
                    harness ??= HarnessRegistry.ConfiguredDefault(config, provider == "(default)" ? null : provider);
                    var harnessStr = harness is null ? HarnessRegistry.Default
                        : HarnessRegistry.Refusal(harness) is { } refused ? $"{harness} (refused: {refused})" : harness;
                    // Fold through the same resolver the evaluator runs, so what this
                    // prints is provably what a run exposes (plans/tool-surface-directives.md).
                    var surface = ToolSurface.Fold(surfaceDirectives, ConversationManager.NativeToolNames);
                    var mcpStr = surface.McpServers is { Count: > 0 } s ? string.Join(",", s) : "(none)";
                    var toolStr = surface.NativeAllow is null
                        ? "all"
                        : surface.NativeAllow.Count > 0 ? string.Join(",", surface.NativeAllow.OrderBy(n => n)) : "(none)";
                    var budgetStr = $"tokens:{(tokenBudget?.ToString() ?? "-")} tool_calls:{(toolCallBudget?.ToString() ?? "-")} wall_ms:{(wallBudget?.ToString() ?? "-")}";
                    Console.WriteLine($"run {run}: provider={provider} model={model} harness={harnessStr} output={output} mcp=[{mcpStr}] tools={toolStr} approval={approvalDefault}(bash:{bashRules} mcp:{mcpRules}) sandbox={sandbox} loop={loop} budget=[{budgetStr}]");
                    break;
            }
        }

        if (run == 0)
            Console.WriteLine($"no runs. provider={provider} model={model} harness={harness ?? HarnessRegistry.Default} output={output}");
    }


    // First non-blank, non-comment line starting with '{' => JSONL bytecode.
    private static bool LooksLikeJsonl(string source)
    {
        foreach (var line in source.Split('\n'))
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith("#")) continue;
            return t.StartsWith("{");
        }
        return false;
    }

    private static IReadOnlyList<TranscriptEvent> ParseProgramSource(string source, IList<string> warnings) =>
        LooksLikeJsonl(source)
            ? TranscriptSerializer.Parse(source, warnings)
            : ProgramParser.Parse(source, ResolveInclude);

    // Resolve an @file include for the source parser: relative to the program
    // file's directory (or cwd for a stdin program), fail fast if missing.
    private static string ResolveInclude(string relPath)
    {
        var baseDir = _programFile is not null and not "-"
            ? Path.GetDirectoryName(Path.GetFullPath(_programFile)) ?? "."
            : Directory.GetCurrentDirectory();
        var full = Path.IsPathRooted(relPath) ? relPath : Path.Combine(baseDir, relPath);
        if (!File.Exists(full))
            throw new ProgramParseException($"@include not found: {relPath}");
        return File.ReadAllText(full);
    }
}
