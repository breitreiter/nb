# nb Conversation-Program Reference — Library API (`nb.Core`)

**Status:** stable reference (v1). Describes current behavior on the
`conversation-program` branch. Versioned contract — when the API changes, this
document changes with it.

**Audience:** an autonomous agent (e.g. Claude) or developer using nb **in-process
as a .NET library** — referencing `nb.Core`, building a program in C#, calling
`Nb.RunAsync`, and reading a typed result. Written to be loaded into context and
acted on directly.

> **Driving the `nb` command-line tool as a subprocess instead?** See
> `conversation-program-cli.md` for flags, the source-syntax grammar, and the
> JSONL text format. This doc assumes you build programs from typed objects
> in-process and never touch stdout parsing or source syntax.

> **If you have pre-de-soup assumptions:** output format is no longer part of a
> program — `NbProgramBuilder.Output(...)`, `RunResult.OutputMode`, and the
> `OutputEvent` record are removed. Everything else (`Nb.RunAsync`, the builder,
> `NbOptions`, `RunResult`, the event types) is unchanged.

---

## 1. What nb is (as a library)

nb is a **stateless evaluator of conversation-programs**. A program is an ordered
list of events carrying everything a run needs — provider, model, tool surface,
approval policy, fabricated history, and the live prompt. `nb.Core` exposes this
as a library: build a program, call `Nb.RunAsync(config, program, options)`, get
back a typed `RunResult`. No process is spawned, no `Environment.Exit` is called,
and nothing is written to your stdout — the whole engine runs in your process.

Reference the `nb.Core` assembly (a self-contained `net10.0` library; not on
NuGet — reference the built assembly or the project). Types live in `nb` (the
facade) and `nb.Transcript` (the event schema).

```csharp
using nb;             // Nb, NbProgramBuilder, NbOptions, RunResult, NbStartupException,
                      // ProviderUnavailableException
using nb.Transcript;  // TranscriptEvent and its subtypes, UsageInfo
```

---

## 2. The entry point

```csharp
public static class Nb
{
    // Primary: run a program (a list of events) and return a typed result.
    public static Task<RunResult> RunAsync(
        IConfiguration config,
        IReadOnlyList<TranscriptEvent> program,
        NbOptions? options = null,
        CancellationToken cancellationToken = default);

    // Sugar: start a fluent builder.
    public static NbProgramBuilder Program();
}
```

- `config` — any `Microsoft.Extensions.Configuration.IConfiguration` you build:
  the active provider, its endpoint/key/model, MCP config, etc. (§5). Connection
  secrets live here, never in the program.
- `program` — the ordered event list (build it with the builder, §3, or construct
  `TranscriptEvent`s directly, §4).
- `options` — per-invocation knobs (§6). Optional.

**Throws** on failure to assemble or a malformed program (§7); run *outcomes* come
back on the result, not as exceptions.

### Driving a session a prompt at a time — `NbSession`

`RunAsync` is a session that evaluates one program and reports. A host that wants the
prompts to arrive one at a time (what `nb --acp` does) holds the session itself:

```csharp
using var session = await NbSession.StartAsync(config, options);   // engine + MCP connect
await session.EvaluateAsync(setup);                                 // directives, history; no run needed
session.Journal.Written += entry => …;                              // each event as it happens
await session.PromptAsync(new ChatMessage(ChatRole.User, "do it"), ct);  // one run
var result = session.Result();                                      // the session so far, as a RunResult
```

A prompt is a `run`: the same budgets (tokens and `oracle_turns` cumulative, `tool_calls`
per prompt), loop detection and oracle. The wall-clock budget counts only time spent in
`PromptAsync`/`EvaluateAsync`, not the host's time between them. `Result()` can be read
between calls; `Duration` is likewise the time spent evaluating.

### One oracle judgement — `Nb.JudgeAsync`

A host that runs the conversation itself, and stands in for its user, can ask nb's oracle
about one message (what `nb --judge` does, CLI reference §8.3):

```csharp
var j = await Nb.JudgeAsync(config, sheetMarkdown, lastAgentMessage, provider: "Judge", options);
// j.Verdict: Hit | Done | Miss; j.Keys; j.Answer (the reply, on a hit); j.Raw; j.Usage; j.Warnings
```

The prompt, verdict rules and temperature are the `oracle` loop's. `provider` is a config
entry label, null for the active one. An entry that can't be built throws
`NbStartupException`; a provider failure on the call is thrown as it came, since there is
no run to carry it as an outcome.

---

## 3. Building a program — `NbProgramBuilder`

`Nb.Program()` returns a fluent builder. Each method appends one directive;
`RunAsync` (or `Build()`) yields the program.

```csharp
var result = await Nb.Program()
    .Provider("Anthropic")            // config directives (envelope, order matters)
    .Model("claude-sonnet-5")
    .System("You are a careful reviewer. Cite file:line.")
    .User("Review this diff:\n" + diffText)
    .Run()                            // invoke the model on the accumulated state
    .RunAsync(config, new NbOptions { ProvidersDirectory = nbProvidersPath });
```

Builder methods (each returns the builder):

| Method | Directive | Meaning |
| --- | --- | --- |
| `.Provider(name)` | provider | Select the active provider (matched to `ChatProviders[].Name`) for subsequent runs. |
| `.Model(name)` | model | Select the model for subsequent runs (mid-stream swap is supported — call again before another `Run`). |
| `.System(text)` | system | Append a system-role message (a plain message — **not** a special "the prompt"). |
| `.User(text)` | user | Append a user-role message. |
| `.Assistant(text)` | assistant | Append an assistant-role message (premise). |
| `.Run(prompt?)` | run | Invoke the model. `Run("x")` = `User("x")` then `Run()`. Multiple runs allowed; usage sums across them. |
| `.Loop(n)` / `.LoopOff()` | loop | Doom-loop detector for subsequent runs — threshold `n` (≥ 2), or off. On by default. |
| `.Budget(key, value)` | budget | Resource budget: `("tokens", n)` = session-cumulative token ceiling (abort `token_budget`), `("tool_calls", n)` = per-turn tool-call cap, `("wall_ms", n)` = wall-clock ceiling in ms (abort `time_budget`, cancels the in-flight call), `("oracle_turns", n)` = how many halts an answer sheet may service (abort `oracle_budget`; default 8). |
| `.Oracle(sheet)` | oracle | Attach an answer sheet — the markdown **body** (headed sections keyed by topic), not a path. After each run that ends `ok`, a side call judges the model's last message against it; on a confident hit the selected bodies are appended verbatim as a user turn and the run continues, otherwise the run ends (`ok`, or `oracle_miss` when it clearly asked for something the sheet lacks). Write bodies as the full answer a real user would give; the oracle is strict about whether an entry *covers* the ask. See the CLI reference §4.1 and `plans/oracle-resolver.md`. |
| `.Add(events)` | (any) | Append pre-built `TranscriptEvent`s — for directives the builder has no shortcut for (tool-surface, approval, fabricated tool rounds) and for seeding (§4). |

The builder deliberately covers the common directives. For **tool-surface**
(`mcp`/`tools`), **approval**, and **fabricated tool rounds**, construct the
events and `.Add()` them (§4).

Config directives set the envelope for **every run after them**; turn directives
buffer and flush at the next `Run`. **No implicit persona** is injected — a
program gets exactly the `System` messages you add (none if you add none). That's
the correct default for a harness.

---

## 4. The event model — `TranscriptEvent`

Every program is ultimately an `IReadOnlyList<TranscriptEvent>`, and
`RunResult.Events` is the completed conversation as the same typed records. Build
events directly when you need directives the builder doesn't expose, or when you
have a captured `Events` list to replay as premise. All live in `nb.Transcript`;
every event has `int? Turn` (a monotonic per-round counter — set it when
fabricating multi-event rounds; null for run-level events).

**Message events** (`MessageEvent` base: `string? Text` or
`IReadOnlyList<ContentPart>? Content`):
- `SystemEvent`, `UserEvent`, `AssistantTextEvent` — `{ Turn, Text }`. `UserEvent` also
  carries output-only enrichment `string? Source` / `IReadOnlyList<string>? Keys`, set to
  `"oracle"` and the selected entry ids on a turn an answer sheet supplied; null otherwise.

**Tool round** (author these to replay a past tool exchange as premise):
- `ToolCallEvent` — `{ Turn, string Id, string Name, JsonObject? Arguments, string? Approved, string? ApprovalReason }`.
- `ToolResultEvent` — `{ Turn, string Id, string Output }`. `Output` is the exact
  model-facing string. Every call needs a matching result (same `Id`) in the same
  program before a `Run` consumes it, or the program is rejected (§7).

**Invocation:**
- `RunEvent` — `{ Turn, string? Prompt }`. `Prompt` is the inline-user sugar.

**Config directives** (run-level, `Turn` null):
- `ProviderEvent { Name }`, `ModelEvent { Name }`, `HarnessEvent { Name }`.
- `OracleEvent { string Sheet }` — the answer sheet's resolved markdown body (the builder's
  `.Oracle(sheet)`).
- `McpEvent` / `ToolsEvent` (both `SurfaceDirectiveEvent`): `{ IReadOnlyList<string> Add, IReadOnlyList<string> Remove, bool Reset }`.
  - `tools` baseline is all-on: `new ToolsEvent { Remove = ["bash"] }`, or
    `new ToolsEvent { Reset = true }` to clear. Native names: `bash`, `read_file`,
    `write_file`, `edit_file`, `find_files`, `grep`, `list_dir`, `apply_patch`, `fetch_url`,
    `todo`. `todo` (task-tracking tool + pending-todos nudge) rides the surface: on by
    default, `new ToolsEvent { Remove = ["todo"] }` strips it (and its nudge).
  - `mcp` baseline is **strict-empty** for a program: `new McpEvent { Add = ["figma"] }`
    exposes that server's tools (advertised as `figma_*`).
- `ApprovalEvent { string Key, string Value }` — `Key` ∈ `bash` (auto-approve a
  command pattern), `mcp` (an allow glob vs `{server}_{tool}`), `search`
  (`allow`|`prompt`, gates `search_web`), `fetch` (`allow`|`prompt`, gates `fetch_url`),
  `default` (`prompt`|`deny`), `sandbox` (`none`|`bwrap`|`bwrap-net`).
- `LoopEvent { bool Enabled, int Threshold }` — doom-loop detector. `Enabled=false`
  is `loop off`; otherwise `Threshold` (>= 2) repetitions trip a soft nudge. On by default.
- `BudgetEvent { string Key, long Value }` — `Key` in `tokens` (session-cumulative
  ceiling -> abort `token_budget`), `tool_calls` (per-turn cap, overrides `MaxToolCalls`),
  `wall_ms` (session-cumulative wall-clock ceiling in ms -> cancel the in-flight call,
  abort `time_budget`), `oracle_turns` (resolutions an answer sheet may make -> abort
  `oracle_budget`).

**Output-only enrichment** (present in `RunResult.Events`, ignored if you replay
them as input): `ThinkingEvent`, `AssistantJsonEvent`, `ResultEvent` (the run
trailer — see `RunResult` instead), and the `Approved`/`ApprovalReason`/`Result` fields.

Example — a fabricated tool round plus tool-surface control, via `.Add()`:
```csharp
var program = Nb.Program()
    .System("You summarize command output.")
    .Add(new TranscriptEvent[]
    {
        new UserEvent        { Turn = 1, Text = "what's here?" },
        new AssistantTextEvent { Turn = 2, Text = "Let me list it." },
        new ToolCallEvent    { Turn = 2, Id = "c1", Name = "bash",
                               Arguments = new JsonObject { ["command"] = "ls" } },
        new ToolResultEvent  { Turn = 2, Id = "c1", Output = "foo.txt bar.txt" },
    })
    .Add(new[] { new ToolsEvent { Remove = new[] { "write_file", "edit_file" } } })
    .Run("now summarize what you found")
    .Build();
var result = await Nb.RunAsync(config, program, options);
```

---

## 5. Configuration

You supply the `IConfiguration`. The engine reads the active provider and its
connection from a `ChatProviders` array; the program only carries the non-secret
model name.

```csharp
var config = new ConfigurationBuilder()
    .AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ActiveProvider"]         = "Anthropic",
        ["ChatProviders:0:Name"]   = "Anthropic",
        ["ChatProviders:0:ApiKey"] = apiKey,
        ["ChatProviders:0:Model"]  = "claude-sonnet-5",
        // optional: ["MaxToolCalls"], ["MaxContextTokens"], per-provider Temperature, etc.
        // provider plugin location for a library host (see §6):
        ["ProvidersPath"]          = nbProvidersPath,
    })
    .Build();
```

Provider/MCP-server *names* are installation-local (they must match what your
config defines). A `provider`/`model` directive whose client cannot be built —
unconfigured, implementation not loaded, required keys missing, or a throwing
`CreateClient` — throws `ProviderUnavailableException` out of `RunAsync` rather than
switching. It is not caught and folded into a `RunResult`: the run never happened, so
there is no outcome to report, and answering from whichever client was live before the
directive would attribute the result to a provider the program did not name.

---

## 6. Per-invocation options — `NbOptions`

```csharp
new NbOptions
{
    ProvidersDirectory = "/path/to/nb/providers", // REQUIRED for a library host (see below)
    Cwd                = Directory.GetCurrentDirectory(), // shell/native-tool working dir
    Trust              = false,   // auto-approve non-dangerous tools within the cwd sandbox
    NoBash             = false,   // expose no native tools (MCP-only)
    Harness            = null,    // only "nb" is accepted; null = config's entry/top-level Harness, else nb. A retired costume = NbStartupException
    Verbose            = false,
    McpManifestPath    = null,    // explicit MCP manifest; null = layered mcp.json
    ApprovePatterns    = new[] { "git status" }, // bash auto-approve patterns
    DoomLoopThreshold  = null,    // null = default (3, on); <= 0 disables; `loop` directive overrides
    TokenBudget        = null,    // session-cumulative token ceiling (abort token_budget); null = unlimited
    WallClockBudgetMs  = null,    // session-cumulative wall-clock ceiling in ms (abort time_budget); null = unlimited
    DiagnosticsWriter  = null,    // where engine chrome goes; null suppresses it
}
```

**`ProvidersDirectory` — the one you must set as a library host.** nb's AI
providers (Anthropic, AzureOpenAI, …) are separate plugin DLLs loaded at runtime
from a `providers/` directory. In your process `AppContext.BaseDirectory` is *your*
output dir, which has no `providers/` — so point `ProvidersDirectory` (or
`config["ProvidersPath"]`) at where nb's providers are deployed (e.g. an nb
install's `bin/.../providers`). If no provider can be loaded/created, `RunAsync`
throws `NbStartupException`. A provider that fails to load emits a diagnostic to
`DiagnosticsWriter`.

**Approval.** An unmatched tool call is denied, never prompted — not because there is no
TTY in-process, but because nb does not collect authorization mid-run in any mode. Grant
what a run needs via `ApprovePatterns`, `Trust`, or `ApprovalEvent`s in the program;
`ApprovalEvent{Key="default",Value="deny"}` plus explicit allows is the deterministic
posture. `RunResult.Denied` reports how many calls were refused, mirroring `denied` on the
transcript trailer.

---

## 7. The result, outcomes, and exceptions

```csharp
public sealed record RunResult
{
    public IReadOnlyList<TranscriptEvent> Events { get; init; } // the completed conversation
    public string  Answer     { get; init; }   // last non-empty assistant text
    public UsageInfo? Usage   { get; init; }    // { Input, Output, Total, Estimated }, summed across runs
    public string  ExitReason { get; init; }    // "ok" | "provider_error" | "max_tool_calls" | ...
    public int     ExitCode   { get; init; }    // 0 | 2 | 3 | 4
    public string? Provider   { get; init; }    // the entry that actually answered
    public string? Harness    { get; init; }    // null: nb's own surface is the only one
    public int     Denied     { get; init; }    // tool calls the approval policy refused
    public int     OracleTurns { get; init; }   // halts an answer sheet serviced (0 without one)
    public IReadOnlyList<string> Warnings { get; init; } // non-fatal evaluator warnings
    public string  SessionId  { get; init; }    // the run's id; the trajectory's session_id
    public IReadOnlyList<JournalEntry> Journal { get; init; } // Events, each with its timestamp and model round
    public ResultEvent Trailer();                // the JSONL's closing `result` event
    public AtifTrajectoriesDocument Trajectory(); // the run as ATIF v2, in Atif.Net's types
    public JsonObject  TrajectoryV1();           // the run as ATIF v1.7
    public void WriteTrajectory(string path);    // what --trajectory does: v2 to a .jsonl file, v1.7 otherwise
}
```

`Journal` is the run's record as it happened: each event with when it was written and,
for an assistant event, the model round that produced it (`RoundMetrics`: index, token
counts, whether they were estimated, model, cost). `Trajectory()` and `TrajectoryV1()` are
pure functions of it, `SessionId` and the trailer (`AtifV2Writer.Write`, `AtifWriter.Write`);
both mappings are in the CLI reference, §8.1. `Trajectory()` returns an
`Atif.Net.AtifTrajectoriesDocument`, so a host reads steps and actions as typed objects and
saves with `Save(path)`. Atif.Net is a pre-release package: its types may change between
nb versions until it reaches 1.0.

**Run outcomes are on the result, never thrown.** A provider failure, an aborted
turn, or an approval denial come back as `ExitReason`/`ExitCode`:

| `ExitReason` | `ExitCode` | Meaning |
| --- | --- | --- |
| `ok` | 0 | A final answer was produced. |
| `oracle_miss` | 0 | The model clearly asked the user for something the attached answer sheet does not cover. The run ended as it would have without an oracle; only the label differs. Read `Answer` for the question, then add the entry. |
| `provider_error` | 2 | The provider/model failed mid-turn. |
| `max_tool_calls` / `tool_error_limit` / `token_budget` / `time_budget` / `oracle_budget` / `max_output` | 3 | Aborted on a budget/limit (tool-call cap / repeated tool failure / token or wall-clock budget spent / answer-sheet resolutions exhausted / a reply cut off at the entry's `MaxOutputTokens`). |
| `approval_denied` | 4 | A tool needed approval and policy denied it. |
| `cancelled` | 130 | The `CancellationToken` you passed to `RunAsync` was cancelled (below). |

**Exceptions are for things that stop a run from happening at all:**
- `NbStartupException` — the engine couldn't be assembled: no usable chat client
  (bad/missing provider, no `ProvidersDirectory`), an invalid `Approval.Sandbox`,
  or `bwrap` requested where unavailable.
- `ProviderUnavailableException` — a `provider`/`model` directive named an entry whose
  client could not be built. Distinct from `NbStartupException`, which is the same
  failure at *assembly* time: this one is raised mid-program, when a directive re-targets
  the run and the new target cannot be built. The run aborts rather than continuing on
  the previously selected client.
- `TranscriptFormatException` — the program is malformed (an unpaired/ill-ordered
  fabricated tool round).

**Cancellation is an outcome too.** The `CancellationToken` you pass to `RunAsync` reaches
the model call and the bash tool, which kills the command's process tree. The run ends with
`ExitReason` `cancelled` (exit code 130) and a transcript that still reads: every tool call
the model made has a result, the ones the stop interrupted saying
`Error: the run stopped before this tool finished.`, and no later `run` in the program
starts. So a `CancellationTokenSource(timeout)` is a caller-side deadline, told apart from
the in-program `budget wall_ms` by its reason (`cancelled`, not `time_budget`). Before
2026-10-28 a cancel surfaced as `OperationCanceledException` instead.

```csharp
try
{
    var r = await Nb.RunAsync(config, program, options);
    if (r.ExitReason != "ok") { /* inspect r.ExitReason, r.Warnings */ }
    Use(r.Answer, r.Events, r.Usage);
}
catch (NbStartupException e)      { /* config/provider/environment problem */ }
catch (ProviderUnavailableException e) { /* a provider directive could not be honored */ }
catch (TranscriptFormatException e) { /* the program you built is malformed */ }
```

---

## 8. Notes and sharp edges

- **No implicit persona.** A program gets only the `System` messages you add.
  "Missing system prompt" is a choice, not a bug.
- **Tool calls outside the advertised surface are refused** ("not found"), not
  executed. `tools` is all-on by default; `mcp` is strict-empty until you add a
  server.
- **Usage sums** across every run and tool-loop round-trip in the program.
- **Usage may be estimated.** When the provider reports no token counts — typical of a
  proxy or gateway that drops the streamed usage chunk — nb estimates them from message
  size instead of counting zero, sets `Usage.Estimated`, and adds a `Warnings` entry.
  This keeps `budget tokens` enforceable behind a usage-blind endpoint, at roughly ±30%
  accuracy. Check `Usage.Estimated` before treating counts as billing data. A provider
  that reports the parts but no total gets `Total` derived; that stays unflagged.
- **Chrome suppression is global for the call.** `RunAsync` redirects the engine's
  `AnsiConsole` to `DiagnosticsWriter` (or discards it) for the duration and
  restores it after — so it isn't safe to run many `Nb.RunAsync` calls truly
  concurrently in one process today (they'd race on that global). Sequential calls
  are fine.
- **Bash quoting.** The unsandboxed bash tool escapes `$` and backticks, so command
  substitution / `$VAR` expansion don't run there; a bwrap sandbox
  (`ApprovalEvent{Key="sandbox",Value="bwrap"}`, Linux) passes the command raw.
- **Cancellation.** `RunAsync` takes a `CancellationToken`; pass one for long runs.
- **Answer-sheet verdicts cost a model call each.** With `.Oracle(...)` every run that
  ends `ok` makes one side call on the same client; on a reasoning model that is a few
  hundred output tokens, counted in `Usage`. A verdict truncated before any text is a
  `Warnings` entry and ends the run `ok` — the model needed more room, not a different
  sheet. Write sheet bodies as the full answer a user would give: an entry that names
  the topic without answering the question is judged a miss.
