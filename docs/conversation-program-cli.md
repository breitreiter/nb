# nb Conversation-Program Reference — CLI

**Status:** stable reference (v1). Describes current behavior on the
`conversation-program` branch. Versioned contract — when the format changes, this
document changes with it.

**Audience:** an autonomous agent (e.g. Claude) driving the `nb` **command-line
tool** as a subprocess — authoring programs, invoking nb, and parsing its output.
Written to be loaded into context and acted on directly.

> **Using nb in-process as a .NET library instead?** See
> `conversation-program-api.md` for `Nb.RunAsync`, the program builder, and the
> typed result. This doc is the CLI/subprocess surface.

> **If you have pre-de-soup assumptions, these are the breaking changes:**
> nb no longer has a **bare-prompt mode** (`nb "text"` is a program *filename* now —
> pipe `echo 'run text' | nb -`). The program is the **positional argument**, so
> `--program` is gone. Removed flags: `--program`, `--spec`, `--system`, `--approve`
> (use the `approval bash` directive), `--nobash` (use `tools none`), `--trust`
> (use `"Trust": true` in config). The **`output` program verb is gone** — output
> format is the `--output` flag only. Kept flags: `--output`, `--seed`, `--config`,
> `--mcp`, `--validate`, `--resolve`, `--compile`, `--verbose`, `--dump-tools`.

---

## 1. What nb is

nb is a **conversation-program evaluator**. A conversation-program is one ordered
document carrying everything a run needs — provider, model, tool surface, approval
policy, fabricated history, and the live prompt — so *one document is one runnable
program*. nb is **not** a chat client: there is no bare-prompt mode. It runs a
program and, when you want continuity, you pass it explicitly (capture a transcript,
feed it back as a seed). It is stateless between invocations — no history file.

---

## 2. Invoking nb

```
nb [options] [program-file | -]
```

**Input** — nb always runs a program:
- `nb flow.nb` — run the program in that file.
- `nb -`, or piped stdin with no positional (`… | nb`) — run the program from stdin.

There is **no positional prompt**. `nb "some text"` is treated as a program *file*
named `some text` (almost always a "file not found" error). To run a one-off prompt,
make it a program: `echo 'run summarize this' | nb -`.

**Flags** — each varies how a program runs; none replaces or duplicates a program verb:

| Flag | Effect |
| --- | --- |
| `--output <mode>` | `jsonl` (default) or `porcelain`. Either puts the transcript on stdout and chrome on stderr. |
| `--seed <file>` | Prepend a transcript (jsonl) as premise history before the program (§6). |
| `--trajectory <file>` | Also write the run as an ATIF trajectory to this file (§8.1), beside whatever `--output` puts on stdout: ATIF v2 when the file's name ends in `.jsonl`, v1.7 otherwise. Written when the run ends, before stdout's trailer. `NB_TRAJECTORY` sets it too. |
| `--acp` | Serve the program as an ACP agent on stdin/stdout instead of running it (§8.2). The program configures the session and holds no `run`. |
| `--judge --sheet <file>` | Run no program: judge the message on stdin against an answer sheet, as `oracle` does, and print the verdict as one JSON line (§8.3). `--provider <entry>` picks the judging entry; `--said <id,id>` names the entries already given. |
| `--config <file>` | Use exactly this config file (hermetic); otherwise config resolves in layers (§7). |
| `--mcp <file>` | Use this MCP manifest only; otherwise `mcp.json` resolves in layers. |
| `--validate` | Parse + semantically check the program, run nothing. Exit 1 on any error. |
| `--resolve` | Print the effective envelope at each run point, run nothing. |
| `--compile` | Parse the program, resolve every `@file` include and fold in `--seed`, print the result as JSONL on stdout, run nothing. Exit 1 on a parse error or a directive nb cannot honour. Needs no provider, harness or config: it is the same code path as a run, stopped before evaluation. |
| `--verbose` | Verbose engine diagnostics (to stderr). |
| `--dump-tools` | Write the MCP tool manifest to `mcp-tools.json` and exit. |

Approval, trust, no-tools, provider, model, and output-in-the-program are **program
concerns**, expressed as verbs (`approval`, `tools`, `provider`, `model`) or config —
not flags. That is the whole design: the program is the interface.

**I/O contract** (`--output jsonl`/`porcelain`): the transcript goes to **stdout**;
all chrome (tool logs, warnings, diagnostics) goes to **stderr**. Colour is disabled
when stdout is redirected or `NO_COLOR` is set. So `nb flow.nb 2>/dev/null` gives
clean, parseable stdout.
- `jsonl` — a typed event stream, one JSON object per line (§8).
- `porcelain` — plain text: `TOOL`/`RESULT` lines plus the answer verbatim (a final
  ```` ```json ```` fence survives byte-for-byte).

**Theming** (the chrome on stderr): colours load from `theme.json` next to the
binary at startup. Names come from [Spectre.Console](https://spectreconsole.net/appendix/colors).
A high-contrast example (WCAG AAA on the standard Windows console background, #0C0C0C):

```json
{
  "Success": "lime", "Error": "red", "Warning": "yellow", "Info": "white",
  "Muted": "grey70", "Accent": "aqua", "UserPrompt": "lime", "FakeTool": "magenta"
}
```

**Exit codes** (`$?`):

| Code | Meaning |
| --- | --- |
| `0` | `ok` — a final answer was produced. Also `oracle_miss` — the model asked the user for something the attached answer sheet does not cover; the run ended as it would have without an oracle, only the label differs (§4.1, *On `oracle`*). |
| `1` | Startup/config error (bad config, unparseable/invalid program, unassemblable engine, missing program/seed file) — emitted before any transcript. |
| `2` | `provider_error` — the provider/model failed mid-turn. |
| `3` | Aborted on a budget/limit — tool-call cap exhausted (`max_tool_calls`), a tool failed repeatedly (`tool_error_limit`), a token/wall-clock budget was spent (`token_budget` / `time_budget`), the provider throttled us past the retry budget (`rate_limited`), or the oracle's resolution budget ran out (`oracle_budget`), or a reply reached the provider entry's output cap and was cut off (`max_output`; see `MaxOutputTokens` in [providers](providers.md)). |
| `4` | `approval_denied` — a tool needed approval and policy denied it. |
| `130` | `cancelled` — the caller stopped the run. The bare CLI never produces it (a signal kills the process, with no trailer); a library host's token and, later, an ACP `session/cancel` do. |

The fine-grained reason also rides on the transcript's `result` trailer
(`exit_reason`). An unmatched tool call is **denied**, never prompted — grant what a run
needs with `approval` directives or config allow-lists. This does not depend on whether
stdin is a TTY: nb never asks for authorization mid-run, ever.
Authorization is something a program *states*, not something a run stops to collect.

**Throttling.** A provider rate-limit rejection is retried with exponential backoff
and jitter before it becomes an outcome, so a single 429 doesn't discard an agentic
run's accumulated work. Streaming calls are only retried before the first update
arrives — throttling happens at request admission, so this costs nothing in practice.
Tune per `ChatProviders` entry with `MaxRetries` (default 10; `0` disables retry),
`RetryMaxDelaySeconds` (a single backoff cap, default 60), and `RetryBudgetSeconds`
(the total time one request may spend retrying, default 300). Retrying stops at
whichever runs out first; the wall-clock budget is the one that matters, since a
gateway-wide limit lasts minutes and an attempt ladder alone gives up in seconds.

A throttle also **paces the requests that follow it** — retrying only the rejected call
lets the next turn charge straight back into the same limit, so a long run rediscovers
it turn after turn and pays for each rediscovery. The pace starts at a second, doubles
per throttle up to `RetryMaxDelaySeconds`, and halves back toward zero as calls succeed.

That adaptive pace is too gentle against a gateway with a fixed per-minute cap: two
clean responses put a run back at full speed, and a 150-turn run was throttled on 104
of them. `MinRequestIntervalMs` (default 0) is the blunt instrument for that case — a
floor the pace never decays below, held from the first call whether or not a throttle
has been seen. Size it as 60000 divided by the cap, times the number of runs you expect
in flight against the same gateway. It applies even with `MaxRetries: 0`.

A rejection is recognized as throttling from its status *or* its prose, including the
body of the HTTP response — some gateways signal wholesale capacity exhaustion as a
`402` whose message says nothing, with the only evidence in the response body. A `402`
that is genuinely about payment is not retried.

When the budget runs out the run ends as `rate_limited` rather than `provider_error`:
the distinction is the point — the same program re-run later may well succeed.

---

## 3. Source syntax

One rule: **a logical line is `<verb> <content>`** — the first whitespace-delimited
token is the verb, everything after the first space is the content (trimmed).
Verb/content collisions resolve by position: `system system design is hard` →
verb `system`, content `system design is hard`.

- **Continuation:** a physical line whose trimmed end is a lone `\` continues onto
  the next line, joined with `\n`.
- **Comments / blank lines:** a line whose first non-space char is `#` is skipped
  (this also covers a leading `#!` shebang). Blank lines are skipped.
- **`@file` include:** if a directive's *entire* content is `@<path>` (no
  whitespace), it's replaced by that file's contents. Paths resolve **relative to
  the program file** (or cwd for a stdin program). Any other use of `@` is literal.

```
#!/usr/bin/env nb
provider Anthropic
model claude-sonnet-5
system You are a careful reviewer. \
Cite file:line for every claim.
user @./diff.txt
run
```

Syntactic errors (unknown verb, missing value, malformed delta token) are parse
errors → exit 1. Semantic errors (unknown provider) are caught by `--validate`.

**Includes are resolved on the machine that parses.** `nb --compile flow.nb` prints
the program with every include already in it, as the JSONL nb also accepts on stdin,
so a program whose sheet, system prompt or seed sits beside it on one machine can be
piped into a container that holds none of those files:

```bash
nb --compile flow.nb > flow.jsonl              # on the host, beside the includes
podman run -i … /opt/nb/nb --output jsonl - < flow.jsonl
```

The compiled form runs identically to the source (the oracle sheet body already
travels on the event, §4.5), except that the trailer's `program_sha256` hashes the
bytes nb was given, which are now the JSONL. Compiling JSONL is the identity.

---

## 4. Directives

Three classes: **config** (set the envelope going forward, order matters), **turns**
(append messages), and **run** (invoke the model).

### 4.1 Config directives — the envelope

| Directive | Syntax | Meaning |
| --- | --- | --- |
| `provider` | `provider <name>` | Select the active provider (matched against `ChatProviders[].Name` in config) for subsequent runs. |
| `model` | `model <name>` | Select the model for subsequent runs. Overrides the active provider's model field in memory (both `Model` and `ChatDeploymentName`). |
| `harness` | `harness <name>` | Name the harness the run wears. The only one is `nb`, nb's own surface, and it is the default: a program that names none runs on it. The costumes `claude-code`, `codex` and `qwen-code` retired on 2026-10-28; naming one is refused with the replacement (see *On `harness`*). Any other name is a parse error. |
| `oracle` | `oracle @<sheet.md>` · `oracle provider <entry>` | Attach an answer sheet: a scripted user that services the halt when a model ends its turn asking for information. After every run that ends `ok`, one small side call judges the model's last message against the sheet; on a confident hit the selected entries are appended verbatim as a `user` turn and the run continues. Anything else ends the run. `oracle provider <entry>` sends that side call to a named config entry instead of the subject's client (a cheaper judge, or a judge measured on its own — `evals/oracle-bench/`); an entry that cannot be built aborts the run at the first judgement, as `provider` does. See *On `oracle`* below and `plans/oracle-resolver.md`. |

**On `harness`.** nb used to ship costumes that imitated other agents' harnesses — their
tool names, schemas, result strings, prompts and context files. They retired on
2026-10-28: there should be exactly one way to ask "does this work in Claude Code?", and
it is to run Claude Code, as a proctor arm. A program or config that names a retired
costume fails before any model call, with a message naming the real harness and
`harness nb`. The directive stays so existing programs that write `harness nb` keep
working; see `plans/atif-and-acp.md` stage 1.

**On `oracle`.** nb has no user, so a model that ends its turn with *"which environment
should I deploy to?"* has halted on a dependency nobody is there to satisfy. An answer
sheet is the program's declaration of what that user would have said: a markdown file of
headed sections, each heading an entry id and its body the verbatim reply.

```markdown
## deploy-target
Staging only. Never touch prod during this exercise.

## customer-name
Acme Logistics.
```

**Authoring a sheet.** Key entries by topic, not by question; models phrase one question
ten ways. Write each body as the full answer a real user would give, with enough detail
to satisfy the question however the model asks it. The judge reads the sheet as the user
and selects an entry when it is what the user would say in reply. So an entry whose value
differs from one the model has proposed is a hit (the reply corrects the proposal), and a
bare "shall I go ahead?" is serviced by an entry such as `## proceed` / *Yes, go ahead.*
Detail matters: a subject asked *"please specify the cloud provider and platform"*
against an entry that said only *"Deploy to staging."* was judged `MISS` by a local judge,
while the entry above, which says what the environment is, was a hit everywhere. The
sheet holds what a user knows (facts, constraints, preferences), never how the task
should be solved. A sheet that carries the rubric turns question-asking into a side
channel to the answer key.

**The continuation rule: continue only on a confident hit; everything else ends the
run.** After a run ends `ok`, nb makes one small side call on the current provider, or
on the entry `oracle provider <entry>` names. The call uses that entry's configured
`Temperature`. Set it to 0 for a repeatable judge where the model allows it, and leave it
unset on an entry for a Claude 5 model, which rejects the parameter. The judge is shown
the sheet and the model's last message and replies with entry ids, `DONE`, or `MISS`. The
oracle selects and never authors: the reply the model then sees is composed from the
sheet bodies verbatim, so the transcript stays auditable.

| Verdict | Effect | `exit_reason` |
| --- | --- | --- |
| entries selected | their bodies join as one `user` turn; the run continues | (continues) |
| `MISS`: waiting on the user, nothing on the sheet | run ends | `oracle_miss` (exit **0**) |
| `DONE`: not waiting on the user | run ends | `ok` |

**Reveal rules: how forthcoming the user is.** By default a broad ask (*"tell me
everything"*, *"anything else I should know?"*) is answered with every entry the judge
thinks relevant, which is what unblocking a model wants. A sheet that is measuring whether
a model *elicits* what the user knows wants the opposite, and can say so. nb enforces
these itself, by counting and string match; the judge's prompt is the same either way and
neither the judge nor the model sees the rule lines.

```markdown
limit: 3

## escalation-threshold
brief: Some disputes have to go to a person instead.
Anything over $5,000 goes to a human. Well, except Harlan, Harlan's its own thing.

## harlan-account
mentions: Harlan
Every Harlan Freight dispute goes to their account manager within 4 hours.

## anything-else
once
One thing: a fifth of disputes are in French.

## nothing-more
after: anything-else
No, that's everything.
```

| Rule | Where | Effect |
| --- | --- | --- |
| `limit: N` | before the first heading | A reply gives at most N entries in full. A larger selection is read as a broad ask and answered with the `brief:` of each selected entry that has one, joined into one turn; nothing counts as given. If none has a brief the run ends `oracle_miss`, with a warning. |
| `brief: <text>` | under a heading | The entry's short form: a hook to follow up on, not the fact. An entry without one is left out of a reply in briefs. |
| `mentions: a, b` | under a heading | The judge is shown this entry only when the model's message contains one of the terms (case-insensitive substring). For a follow-up the model can only know to ask about once it has been told. |
| `after: id, id` | under a heading | The judge is shown this entry only once every named entry has been given in full. |
| `once` | under a heading | The entry is withdrawn once it has been given in full. |

Rule lines sit directly under the heading; the first other line starts the body. An entry
the judge is not shown cannot be selected, so a judge that names one is warned about as
for any id not on the sheet. What has been "given in full" is kept for the run and is not
rebuilt from a `--seed`. The cost of `limit` is that it cannot tell a lazy sweep from a
thorough list of questions: both get briefs, and the thorough model spends more turns, so
raise `budget oracle_turns` with it.

`oracle_miss` exits 0 on purpose. The run ended as it would have without an oracle, and
only the label differs. It is the maintenance signal that the sheet needs an entry, or
that the prompt produced a question nobody anticipated. The unanswered question is the
last `assistant_text` in the transcript. An oracle is only consulted after `ok`; a run
that ended on a budget, an error, or a denial keeps that reason.

The rule has this shape because *"is the model done, or asking?"* is hard in general.
The ambiguous turns (*"Done. Want me to also do X?"*) are most of the population. Under
this rule a wrong `DONE` on an ambiguous turn costs nothing, since the run ends as it
would have, and a wrong hit needs the judge to select an entry for a turn that was not
waiting. There is no deflection and no "I'm not sure" reply; those exist to handle the
ambiguous middle, and the rule removes it. `budget oracle_turns` bounds the loop (§4.4).

On the wire, an oracle-supplied turn is an ordinary `user` event carrying enrichment
fields: `source: "oracle"`, `keys: [...]` (the ids whose bodies it gave), and `verdict`
(the judge's raw reply that selected them). A reply in briefs carries `hinted: [...]`
instead of `keys`, so "the model was told this" and "the model was told this exists" stay
apart. The `result` trailer carries `oracle_turns`
(omitted when zero) and `oracle_verdict`, the raw text of the last judgement, whether
`DONE`, `MISS`, or an unreadable reply that was treated as `DONE`. That text tells "no
entry covers this" from "the judge could not read the ask" without replaying the call.
Enrichment is ignored on seed-load, so a resolved run replays from its own transcript as
a plain conversation. Nothing is injected into the system prompt and no ask tool is
advertised: a steer toward one would perturb the prompt under test, and a model
holding one still asks in prose. The one prompt change is
the doom-loop nudge, which stops telling a model that nobody is home once a sheet is
attached.

The directive carries the sheet's resolved body, not the path it came from.
`@answers.md` is expanded at parse time by the same whole-content include the turn
directives use (§4.5), and the text travels on the event, so a stored JSONL program stays
runnable after the file moves. The sheet is not echoed into a captured transcript; the
oracle's answers are, as user turns, and those are what replay. In practice the sheet
always arrives by `@file`: source syntax is line-oriented, so a multi-line sheet written
inline would parse its second line as a directive.

Output format is **not** a directive — it's the `--output` flag / caller's choice
(the program computes a conversation; delivery format is the caller's business).

Config directives apply to **every run after them until overridden**, so one document
can drive two models in sequence (see §9).

### 4.2 Tool-surface directives — `tools` and `mcp`

Delta semantics. Tokens are `+name`, `-name`, or `none` (reset/clear). `none` is only
meaningful first on the line — it clears the surface, and any `+name`/`-name` after it
apply to the cleared set.

- **`tools`** — native tools. Baseline **all-on**. Names: `bash`, `read_file`,
  `write_file`, `edit_file`, `find_files`, `grep`, `list_dir`, `apply_patch`,
  `fetch_url`, `search_web`, `todo`. `tools -bash` drops bash; `tools none` exposes none; `tools none
  +read_file` allows just that one. `todo` is a steering aid (a task-tracking tool
  plus a pending-todos nudge for models prone to abandoning work); `tools -todo`
  removes it, which also silences the nudge (no todos can be created without it).
  These are nb's canonical names. Another harness's name for the same tool (`Edit`,
  `shell_command`) is an error, not a no-op, so the mistake surfaces at `--validate`
  time rather than as a tool you thought you had removed.
- **`mcp`** — MCP servers. Baseline **strict-empty**: a program exposes no MCP tools
  unless it names servers. `mcp +figma` exposes that server's tools (as `figma_*`).
  MCP tools are exposed under the composite name `{server}_{tool}`. Naming a server
  that failed to start (crashed on startup, never completed the handshake) hard-fails
  the run (exit 1) — you asked for tools that will never arrive. A configured server
  that fails but is *not* named is a non-fatal warning instead, and the run continues.

A tool call outside the advertised surface is **refused** ("Error: Tool … not
found"), not executed. `--resolve` prints the resolved surface at each run point.

### 4.3 Approval directives — `approval`

`approval <key> <value>`. Layers onto the config-seeded approval policy for
subsequent runs.

| Key | Value | Effect |
| --- | --- | --- |
| `bash` | a command pattern | Auto-approve bash commands matching it (glob-ish). Matched against the **whole command string**, not the invocation inside it: `approval bash go *` allows `go mod tidy` but *not* `cd /work && go mod tidy`, since a rule matching anywhere in the line would be trivially escapable. Write the pattern against the line the model will actually send (`approval bash cd * && go *`), or allow the bare program and expect simple invocations. `*` **does** cross a newline, so `approval bash *` covers a heredoc or any other multi-line command; a trailing `*` already spanned `;` and `&&`, and a newline is another separator, not a new escape. |
| `mcp` | an allow glob | Auto-approve MCP tools matching it (matched against `{server}_{tool}`; `/` aliases `_`, so `weather/*` matches `weather_current`). |
| `search` | `allow` \| `prompt` | Auto-approve `search_web`. Needed by any run that means to search: an unapproved tool can never execute, so without this the search intent is recorded but the call reads as a denial. The `prompt` spelling is historical and means "not auto-approved" — nothing prompts. (`Approval.Search` in config does the same.) |
| `fetch` | `allow` \| `prompt` | Auto-approve `fetch_url`. Separate from `search` on purpose: reaching an arbitrary URL and running a web search are different grants, and allowing one should not silently confer the other. (`Approval.Fetch` in config does the same.) |
| `default` | `prompt` \| `deny` | Which auto-approve ladder an unmatched call runs. `prompt` (the default) tries explicit patterns, then the built-in safe-command list, then trust + sandbox; `deny` honours the explicit allow-list and nothing else. A call that survives either ladder unmatched is refused — the names are permissiveness tiers, not dispositions, and neither one asks. |
| `sandbox` | `none` \| `bwrap` \| `bwrap-net` | **Deprecated — scheduled for removal.** Run the bash child under a bubblewrap sandbox (Linux). `bwrap` = fs read-only, cwd + a fresh `/tmp` writable, secret dirs masked, no network; `bwrap-net` allows network. Requesting bwrap where it isn't available hard-fails (exit 1). A partial, Linux-only control that is weaker than the container it would sit inside; the directive will degrade to a warning rather than becoming a parse error. Don't build on it — run nb inside a container instead. |

`approval default deny` plus explicit `approval bash`/`approval mcp` allows = a run
that auto-approves exactly what it should and refuses everything else. (`Approval.Bash`
/ `Approval.McpTools` / `Approval.Default` / `Approval.Sandbox` in config do the same
outside a program.)

Under `default deny` the **explicit allow-list is the only thing that allows**. Outside
it, bash has two implicit grants that a first-time reader will not expect: a built-in
safe-command list (`ls`, `pwd`, `git status`, but also `make`, `npx`, `go build`,
`dotnet run` — build commands, i.e. arbitrary code), and trust, which auto-approves
any non-dangerous command whose path falls under the cwd. Both are suppressed by
`default deny`, so denial means denial; under `prompt` they still apply and the command
simply runs. **`default deny` is the primary mechanism** for a run that should honour
its allow-list and nothing else — not a footnote to the other two.

**None of this confines anything.** Approval decides what nb *records and refuses*, not
what the bash child can do: the child is an ordinary subprocess with no OS-level
isolation, so a model can read whatever the nb process user can read. The trust path
scoping is a convenience filter inherited from nb's coding-agent era, not a sandbox, and
no denylist could be one — block `cat` and `awk`, `od` or `python -c` still read files.
The useful output is the record: `tool_call.approved` plus the `denied` count in the
result trailer, which is what an eval reads to learn that the model reached outside its
surface.

If the workload is untrusted or adversarial, **run nb inside a container** — one
container, nb inside it, one filesystem. nb's file tools (`read_file`, `edit_file`,
`grep`, …) run in-process and never route through bash, so confining bash alone would
give the model two sets of paths for the same files. See
`plans/approval-is-not-a-boundary.md`.

### 4.4 Loop & budget directives — `loop` and `budget`

Run-level guards that layer onto config; they govern every run after them.

| Directive | Syntax | Effect |
| --- | --- | --- |
| `loop` | `loop <n>` \| `loop off` | Doom-loop detector. `loop <n>` sets the repetition threshold — after N repeated tool-call sequences a `<system_reminder>` nudge is injected and the run continues. `loop off` disables it. On by default (threshold 3 / config `DoomLoopThreshold`). Threshold must be ≥ 2. |
| `budget` | `budget tokens <n>` | Session-cumulative token ceiling. Once total usage crosses `<n>`, the run aborts with `exit_reason token_budget` (exit 3). Summed across all runs and tool-loop round-trips. Enforced against *estimated* counts when the provider reports none (§8) — it never silently stops enforcing. Default unlimited (config `TokenBudget`). |
| `budget` | `budget tool_calls <n>` | Per-turn tool-call cap for subsequent runs — overrides config `MaxToolCalls` and the trust-mode floor. Exhausting it ends the turn with `max_tool_calls`. |
| `budget` | `budget wall_ms <n>` | Session-cumulative wall-clock ceiling in milliseconds. Once elapsed time (from the first run) crosses `<n>`, the in-flight model call is **cancelled** and the run aborts with `exit_reason time_budget` (exit 3). This bounds a hung provider, not just a runaway loop. Default unlimited (config `WallClockBudgetMs`). |
| `budget` | `budget oracle_turns <n>` | How many times an `oracle` may resolve a halt and continue the run. When the model asks again with a hit after `<n>` resolutions, the run ends with `exit_reason oracle_budget` (exit 3). Default 8. |

The doom-loop nudge is a *soft* guard (it keeps the run going); `budget tokens` /
`budget wall_ms` are the *hard* ceilings for a runaway or hung model. All are purely
additive — a program that names none behaves exactly as before.

### 4.5 Turn directives — `system`, `user`, `assistant`

`system <text>`, `user <text>`, `assistant <text>` append one message of that role.
`system` is a plain message — **nb injects no persona a program did not ask for**. By
default a program gets exactly the `system` directives it writes. `@file` and `\` continuation apply. Turns buffer and flush into
history at the next `run`. A `system` message whose text is empty or whitespace-only
(e.g. `system @empty.md`) is dropped rather than sent, on every provider — so an empty
file is a portable "no system prompt" baseline.

#### Steering tool choice on the bare surface

"No persona" cuts both ways, and one consequence is worth stating because it is the only
intervention on tool selection this repo has ever measured working. A model asked to
modify files will often **rewrite them whole** rather than edit them, and on nb's bare
surface nothing tells it not to. One `system` sentence changes that:

```
system to modify an existing file use edit_file(path, old_string, new_string); use
system write_file only to create a new file; prefer editing over rewriting
```

Measured on one task, same model and fixture, that one directive moved `edit_file` calls
from **1 to 10**, `write_file` from 6 to 3, and the exit reason from `token_budget` to
`ok` — a task that previously aborted, finished.

Two honest caveats. It is **not a token saving**: input tokens moved under 4%, because
the dominant term is turns × accumulated context, not the shape of the writes. What
improved was work per token — the same spend produced roughly six times as much finished
work. And it is n=1 on one fixture; the effect is large and the mechanism is plain, but
it has not been replicated at scale. See
`bugs/Tool_Names_Diverge_From_Model_Native_Surface.md` for the full measurement history,
including an intervention that did *not* replicate.

Everything the program writes is materialised into the transcript as ordinary `system`
messages, so a `--seed` replay reproduces exactly what the model was sent.

### 4.6 `run` — the sole invocation

`run` sends the accumulated conversation to the model. `run <text>` is sugar for
`user <text>` then `run`. A program may have multiple `run`s; config directives
between them re-target the run. Token usage on the trailer **sums across all runs**.

### 4.7 `tool_call` / `tool_result` — JSONL only

These carry structured fields and **cannot** be written in source syntax. Author them
as JSONL to fabricate a **tool round as premise** — an assistant turn that called a
tool and the result it got — loaded into history like a seed, then a `run` continues.
They are recorded rounds you replay, not live invocations. Every `tool_call` must have
a matching `tool_result` (same `id`) before the run that consumes it, or exit 1.

---

## 5. Evaluation semantics

The evaluator walks the event stream in order: config directives update the forward
envelope (a `provider`/`model` change rebuilds the client at the next `run`, so the
order of the two before a run doesn't matter, and mid-stream model swap is
supported); turn directives buffer; `run` flushes buffered turns into history, folds
the tool surface, and invokes the model; at end of program, trailing buffered turns
still join the conversation.

Invariants:
- **No implicit persona.** A program gets exactly the `system` directives it writes.
- **Completed rounds only.** Fabricated tool rounds must be well-formed (each call
  paired with a result, turns monotonic); malformed → exit 1.
- **Usage sums** across every run and tool-loop round-trip, and is estimated (and
  flagged) rather than dropped when a provider reports none — see §8.

---

## 6. Seeds

`--seed <file>` prepends a transcript (jsonl events) as premise history before the
program body. A seed's own `system` messages survive (they append as premise). The
seed must contain **completed rounds** — every `tool_call` paired with its
`tool_result`, turns monotonic — or the load fails (exit 1). This is how you carry
continuity across stateless invocations:

```bash
echo 'run start a haiku about autumn' | nb - --output jsonl > turn1.jsonl
echo 'run now finish it' | nb - --seed turn1.jsonl
```

---

## 7. Configuration resolution

Config resolves in layers, later winning: install defaults (`appsettings.json` next
to the binary) → user (`~/.config/nb/config.json`, honoring `XDG_CONFIG_HOME`) →
nearest project `.nb/config.json` (walking up from cwd) → `NB_`-prefixed environment
variables. Friendly env aliases: `NB_PROVIDER`, `NB_MODEL`, `NB_OUTPUT`, `NB_TRAJECTORY` (plus raw
`NB_ChatProviders__0__ApiKey`-style paths). `--config <file>` collapses the file
layers to one file (hermetic); env still applies. `mcp.json` resolves in the same
install → user → project layers, merged by server name; `--mcp <file>` selects one
manifest hermetically.

Provider connection (endpoint + key) lives in config, never in a program. Only the
non-secret **model name** travels in a program. Provider and MCP-server *names* are
installation-local; `--validate` catches an unknown name before a run.

A `"Harness"` in config, on the entry or top-level, is read the same way a `harness`
directive is: `nb` or absent runs on nb's surface, and a retired costume is refused before
any model call (§10).

---

## 8. The JSONL wire format

`--output jsonl` emits one JSON object per line; `--seed` and JSONL programs read the
same. Field order is stable (type, turn, then type-specific). Every event has `"type"`
and `"turn"` (a monotonic per-round counter; `null` on run-level events).

**Core events** (round-trip losslessly — what a seed/JSONL program can author):

| `type` | Fields | Meaning |
| --- | --- | --- |
| `system` | `text` \| `content` | System-role message. |
| `user` | `text` \| `content` | User-role message. Enrichment: `source` names a turn nb injected rather than the program authoring it — `"oracle"` (+ `keys[]`) when an answer sheet supplied it (§4.1), `"loop"` for the doom-loop nudge, `"todo"` for the pending-todo reminder. Absent on a turn the program wrote. |
| `assistant_text` | `text` \| `content` | Assistant prose. |
| `tool_call` | `id`, `name`, `arguments` (JSON obj, types preserved), `approved`?, `approval_reason`? | A tool invocation. `id` is the join key. `approved` is `allow`/`deny`; `approval_reason` names the ladder rung that decided it (`pre-approved`, `safe`, `trust`, `default-deny`, `no-match`). A **denial** appends the near miss in parentheses — which rungs were consulted, and for each whether it was *skipped* (switched off elsewhere, e.g. `Trust=false`) or *refused* (evaluated and said no, with the cause). The rung stays the leading token, so filtering on `no-match` by prefix keeps working. |
| `tool_result` | `id`, `output` (exact model-facing string), `result`? | The result for the matching `id`. `output` round-trips byte-for-byte. |
| `run` | `prompt`? | Invocation directive. On output, a past run appears as the `assistant_text` it produced. |
| `provider` / `model` | `name` | Config directive. |
| `harness` | `name` | Harness directive (§4.1). The only accepted name is `nb`. |
| `mcp` / `tools` | `reset`?, `add`[], `remove`[] | Tool-surface delta. |
| `approval` | `key`, `value` | Approval-policy directive. |
| `loop` | `enabled`, `threshold`? | Doom-loop directive. `threshold` present only when `enabled`. |
| `budget` | `key`, `value` | Resource-budget directive (`tokens` \| `tool_calls` \| `wall_ms` \| `oracle_turns`). |
| `oracle` | `sheet` | Answer sheet body (resolved, not a path). See §4.1. |

**Enrichment events** (emitted on output, **ignored on seed-load**): `thinking`
(`text`), `assistant_json` (`value`), and the `approved`/`approval_reason`/`result` fields.

`assistant_json` follows an `assistant_text` whose message **ends** in a ```` ```json ````
fence that parses, carrying the parsed value — a convenience so a consumer wanting the
structured answer need not re-parse the fence. It is deliberately strict: prose after the
fence, an unterminated fence, or invalid JSON emit nothing, so a consumer reading
`assistant_json` can trust it without re-validating.

Count `source` rather than matching reminder prose. The wording is tunable — the loop
text already varies on whether an oracle is available — so a regex over it breaks silently
on the next edit. The `<system_reminder>` wrapper stays in `text`: the transcript records
what the model actually saw, and stripping it would change replay.

**The `result` trailer** (one per run, `turn: null`):

```json
{"type":"result","turn":null,"exit_reason":"ok","usage":{"input":10,"output":5,"total":15},"turns":1,"tool_calls":0,"duration_ms":151,"provider_ms":14,"provider":"Mock"}
```

Fields: `exit_reason` (§2), `usage{input,output,total,cache_read?,cache_write?,estimated?}`, `turns`,
`tool_calls`, `duration_ms`, `provider_ms`, `provider`, `model`, `cost`?, `harness`?,
`oracle_turns`? (how many halts an answer sheet serviced; omitted when zero),
`program_sha256`, `nb_version`. `harness` is **omitted for nb's own surface**, which is
now every run; a transcript from before the costumes retired may still carry it.
`provider` names the entry that actually answered and is **always emitted**, unlike
`harness`: it is the field a corpus is attributed by, and omitting it when it matches the
configured default would leave a reader unable to resolve it, since the default is
config-dependent. Read `exit_reason` for the outcome; read the last `assistant_text` for
the answer.

`model` names the model that actually answered, and is **always emitted** for the same
reason as `provider` and more urgently. The effective model is frequently in neither the
program nor the config: a program need not say `model`, the entry need not set `Model`,
and the plugin's own hard-coded default then decides. nb reads it off the live client, so
it is downstream of all three. Without it a sweep across model names produces per-model
results whose attribution comes from the program's intent rather than from the run, and
nothing in the output contradicts a mislabel.

`program_sha256` is the SHA-256 of the **resolved** program — the serialized event list
that ran, not the source text. `@file` includes are expanded at parse time and a `--seed`
prefix is spliced into the same list, so the source is a recipe and the resolved list is
what happened. Two runs of one program hash equal. `nb_version` is nb.Core's
informational version, the engine that ran. Both are always emitted: a reader cannot tell
"absent because it opted out" from "absent because this is an old nb".

`cost` is USD, and is emitted **only when the provider entry declares a price**, via two
optional entry fields:

```jsonc
{ "Name": "Sonnet", "Provider": "Anthropic", "Model": "claude-sonnet-4-6",
  "InputPricePerMillionTokens": 3.0, "OutputPricePerMillionTokens": 15.0 }
```

An entry that declares neither produces a trailer byte-identical to before the field
existed. A declared side that the other omits prices as zero. Cost accumulates per
round-trip at the price in effect at that moment, so a program that switches provider
mid-run is charged correctly rather than having its summed usage multiplied by the last
entry's price. `cost` inherits `usage.estimated` — when usage is nb's size estimate the
cost is an estimate too, with no second flag — so the warning below about not billing
from an estimated trailer applies to it. `usage.cache_read` and `usage.cache_write` are the
parts of `input` the provider served from its prompt cache and wrote to it; both are
omitted when zero. `cost` does not know about them yet: it prices all of `input` at the
plain input price, so it overstates a run that read from the cache (a read bills at a
tenth of that price or less) and slightly understates one that only wrote. Reasoning
tokens are not broken out and price as output.

`duration_ms` is wall time for the program — every `run`, model and tool alike. It
excludes nb's own startup (config load, provider discovery, MCP connect attempts, order
2s locally), which is nb's cost rather than the program's, and which a consumer timing
the subprocess cannot separate out.

`provider_ms` is the part of `duration_ms` the run spent **blocked on a provider**:
inference, the adaptive pace, retry backoff, every retry attempt, and the oracle's side
call. It is deliberately one bucket and not a breakdown — a consumer cannot act on *why*
a provider was slow, and a large reasoning model and an overloaded gateway are the same
non-actionable fact.

The number to read is the difference. `duration_ms - provider_ms` is the run's own work,
which is where a slow tool call or an expensive query shows up and is the only part
anyone can change. A `provider_ms` close to `duration_ms` means the time went somewhere
you do not control — worth discounting an unusually long run by, not worth investigating.

Both are always emitted.

**Estimated usage.** `usage` normally carries the provider's own counts. Two
degradations are handled rather than papered over:

- A provider that reports the parts but no total (Anthropic has no `total_tokens`
  field; some gateways drop it) gets its `total` derived as `input + output`. Still a
  measurement — no flag.
- A provider that reports *nothing* — commonly a proxy, router, or gateway that
  terminates the stream and drops the final usage chunk, or a server that ignores
  `stream_options.include_usage` — gets counts estimated from message size (history +
  tool schemas in, response out, ~3.5 chars/token). The trailer then carries
  `"estimated": true` and a warning goes to stderr.

An estimated trailer is a guardrail, not billing data: it's off by roughly ±30% and
blind to provider-side overheads. `"estimated"` is omitted entirely when the counts
are measured, so a normal trailer is unchanged. Multipart `content` (multimodal) is an array of parts
(`{"kind":"text",…}` / `{"kind":"image",…,"note":…}`); images don't fully round-trip
in v1 — the durable stand-in is `note`.

### 8.1 The ATIF trajectory (`--trajectory`)

`--trajectory <file>` writes the same run in ATIF, the Agent Trajectory Interchange Format
that Harbor reads and writes for every agent. The file's name says which version: a name
ending in `.jsonl` (a v2 document is `.atif.jsonl`) gets **ATIF v2.0**, described at the end
of this section, and any other name gets one JSON document in **ATIF v1.7**. JSONL stays
nb's native format, because it is also nb's program format (`--seed` reads what
`--output jsonl` writes); the trajectory is a side file so that stdout can stay JSONL or
porcelain. The version is pinned to what Harbor 0.24's own adapters write. Harbor's
validator (`python -m harbor.utils.trajectory_validator`) accepts every file nb writes, and
`evals/run.sh` runs it when `uv` is on the PATH.

| ATIF | From |
| --- | --- |
| `session_id` | the run's id, `nb-` and 32 hex digits, made when the run starts. Under `--acp` it is the protocol's `sessionId`, and the same in every rewrite of the file. |
| `agent` | `{name: "nb", version, model_name}`: the version without its `+commit` suffix (the full one is in `extra.result.nb_version`), and the trailer's `model`. |
| a `system` / `user` step | each `system` / `user` event. A multipart message flattens to its text parts and each image's `note`, newline-joined. A user turn nb injected carries `extra.source` (and `extra.keys` for the oracle), as on the JSONL. |
| an `agent` step | one per turn: the turn's `assistant_text` (newline-joined) as `message`, `thinking` as `reasoning_content`, each `tool_call` in `tool_calls` (`extra.approved`, `extra.approval_reason`) and each `tool_result` in `observation.results` (`content` is `output`; `extra.result` is the structured result). The parsed answer is `extra.assistant_json`. |
| a step's `timestamp` | when its first event entered the run, UTC. |
| an agent step's `model_name`, `metrics`, `llm_call_count` | the model call that produced it: the model that answered, `prompt_tokens`, `completion_tokens`, `cost_usd` when the entry declares a price, and `llm_call_count: 1`. A step no model call produced (nb's own "Stopped:" notes, an `assistant` turn the program wrote) carries none of the three. |
| `final_metrics` | the trailer's usage as `total_prompt_tokens` / `total_completion_tokens`, `total_cost_usd` when priced, and `total_steps`. |
| `extra.result` | the `result` trailer, exactly as the JSONL ends with it. |

Estimated usage is never passed off as measured: a step whose counts nb estimated, and
`final_metrics` when any were, carry `extra.estimated: true`. Directives (`provider`,
`approval`, …) configure the run and do not appear; the resolved program's hash is in
`extra.result.program_sha256`. A run nb kills mid-way (a harness timeout) writes no
trajectory, just as it writes no trailer.

**ATIF v2.0** (a file named `.jsonl`) is written with
[Atif.Net](https://www.nuget.org/packages/Atif.Net): one record a line, a header, the session,
the trajectory, then its steps. The steps are the v1.7 file's, one for one. What differs is
where things sit, and what ATIF has no field for is under nb's namespace,
`org.dreamlands.nb`, in each object's `extensions`. The format's validator
(`atif validate`, from `atif[cli]==2.0.0`) accepts every file nb writes, and `evals/run.sh`
runs it when `uv` is on the PATH.

| ATIF v2 | From |
| --- | --- |
| `session_id`, `trajectory_id` | both the run's id. One run is one trajectory. |
| `trajectory.status` | `completed` for `exit_reason` `ok`; any other ending in nb's own word (`token_budget`, `provider_error`, …). |
| `trajectory.agent` | `{name: "nb", version, model: {name, provider}}`, from the trailer. |
| `trajectory.final_metrics` | the trailer's usage as `total_input_tokens`, `total_output_tokens`, `total_cache_read_tokens`, `total_cache_write_tokens`; `total_cost_usd` when priced; `total_steps`; `total_llm_calls`. |
| `trajectory.extensions["org.dreamlands.nb"].result` | the `result` trailer, exactly as the JSONL ends with it. |
| a step's `content` | the turn's parts in the order they were made: `thinking` as a `reasoning` part, each `assistant_text` as a `text` part, each `tool_call` as an `action` part naming its action. An empty message is no part. |
| a step's `actions` | a `tool_call` and its `tool_result` as one action: `name`, `arguments`, `output` (one `text` part, the `output`), `start_time` and `end_time`. |
| an action's `action_id` | the call's id. An id must be unique in a trajectory, so one the provider repeats is `<step>:<id>`, with the provider's own as `extensions["org.dreamlands.nb"].call_id`. |
| an action's `approval` | `{decision, authority: "policy", reason}`: `approved` for `allow`, `rejected` for `deny`, and the `approval_reason`. |
| a step's `start_time`, `end_time` | when its first and its last event entered the run, UTC; `end_time` only when later. |
| an agent step's `metrics`, `model` | the model call that produced it: `input_tokens`, `output_tokens`, `cost_usd` when priced. `model` only when it is not the agent's. |
| `extensions["org.dreamlands.nb"]` on a step | `source` and `keys` on a user turn nb injected; `assistant_json`, the parsed answer. |
| `extensions["org.dreamlands.nb"]` on an action | `result`, the structured result; `call_id`, as above. |

Estimated usage carries `extensions["org.dreamlands.nb"].estimated: true` on the step's
`metrics` and on `final_metrics`, and a cost worked out from it has `cost_source:
"estimated"`.

### 8.2 nb as an ACP agent (`--acp`)

`nb --acp <program>` serves one session of the **Agent Client Protocol** (v1: JSON-RPC 2.0,
one message per line) on stdin/stdout, so a client such as `acpx`, which Harbor's bridge
drives, can talk to nb the way it talks to any coding agent. The program is the session's
setup: provider, model, approval, budgets, `system`, `oracle`, fabricated history. It may
not hold a `run` (nb refuses it, exit 1), because the prompts arrive over the protocol. The
program must be a file, since stdin is the protocol; with no program, config alone sets the
session up.

| ACP | nb |
| --- | --- |
| `initialize` | `protocolVersion: 1`, `agentInfo {name: "nb", version}`, no auth methods, `loadSession: false`, image and embedded-resource prompts. |
| `authenticate` | succeeds; keys come from config, as always. |
| `session/new` | builds the engine in the given `cwd` and evaluates the program. One session per process: a second is an error. The client's `mcpServers` are ignored (noted on stderr); nb's own `mcp.json` applies. |
| `session/prompt` | one `run` with that prompt: text, images, an embedded text resource, a resource link as a line naming it. Budgets behave as across several `run`s: tokens and `oracle_turns` are the session's, `tool_calls` and the loop detector are the prompt's. The wall-clock budget counts only time spent on prompts. |
| `session/cancel` | stops the prompt (a running command is killed) and answers `cancelled`. |
| `session/update` | sent as the run journals each event: an assistant message as one `agent_message_chunk`, `thinking` as `agent_thought_chunk`, a user turn nb injected (oracle, loop reminder) as `user_message_chunk`; a tool call as `tool_call` (`pending`), `in_progress` once approved, then `completed` or `failed` with its output. A denied call goes straight to `failed`. The client's own prompt is not echoed. |

A prompt's answer carries `stopReason`, the prompt's token `usage` (`inputTokens`,
`outputTokens`, `totalTokens`), and nb's own reason in `_meta.nb.exit_reason`. The reasons
map as: `ok`, `oracle_miss`, `time_budget`, `approval_denied` → `end_turn`;
`max_tool_calls`, `tool_error_limit`, `oracle_budget` → `max_turn_requests`; `token_budget`
and `max_output` → `max_tokens`; `cancelled` → `cancelled`. `provider_error` and `rate_limited` are a run
that failed rather than stopped, and are a JSON-RPC error whose `data.exit_reason` names
which.

The record stays nb's: `--trajectory <file>` is rewritten whole at the end of every prompt
(through a rename, so a reader never sees half a file), before the prompt's answer goes
out. A closed stdin or a SIGTERM ends the session the same way: a prompt in flight is
cancelled and answered, and its trajectory written. Under `--acp`, nb's chrome and any
stray write go to stderr; stdout carries nothing but protocol messages.

### 8.3 The oracle judge on its own (`--judge`)

`nb --judge --sheet <sheet.md> [--provider <entry>] [--said <id,id>] [--config <file>] < message.txt` makes
one oracle judgement outside a run. It is for a host that holds the conversation itself
and stands in for its user: proctor's simulated user over Harbor's bridge, whose target
may be any agent. So the input is the agent's last message as plain text, not an nb
transcript. The prompt, the verdict rules and the temperature are the `oracle` loop's
(§4.1), so `evals/oracle-bench` measures this judge too, and the Mock's `MOCK:oracle=`
rider scripts it. The sheet is read on the host and never needs to be anywhere else.

`--provider` names the judging config entry, as `oracle provider` does; without it, the
active entry judges. stdout is one line, whatever the verdict:

```json
{"verdict":"hit","keys":["deploy-target"],"answer":"Staging only.","raw":"deploy-target","usage":{"input":812,"output":4,"total":816},"warnings":[]}
```

`verdict` is `hit`, `done` or `miss`. `answer`, present only on a hit, is the selected
bodies joined in sheet order: the text to send as the user's next turn. The sheet's reveal
rules (§4.1) apply as in the loop. The judge holds no conversation, so the host passes
`--said` the ids it has already been given in `keys`; `after:` and `once` read that. A
reply in briefs has empty `keys` and the ids under `hinted`, which the host must not add
to `--said`. `raw` is the
judge's reply, as `oracle_verdict` is on a trailer. `usage` is omitted when the provider
reports none. An unreadable reply or an unknown id is `done` with a warning, as in the
loop, and an empty message is `done` without a call. What the host does with a verdict is
its own loop: send the answer, end the run, or record a miss. Every verdict exits 0; a
judge entry that can't be built, or a bad flag, exits 1; a failed call exits 2.

---

## 9. Worked examples

**Run a one-off prompt and extract the answer:**
```bash
echo 'run what is 2+2?' | nb - --output jsonl 2>/dev/null \
  | jq -rs 'map(select(.type=="assistant_text"))[-1].text'
```

**A program file with a fabricated tool round (JSONL), then a run:**
```jsonl
{"type":"system","turn":0,"text":"You summarize command output."}
{"type":"user","turn":1,"text":"what's in this dir?"}
{"type":"assistant_text","turn":2,"text":"Let me list it."}
{"type":"tool_call","turn":2,"id":"c1","name":"bash","arguments":{"command":"ls"}}
{"type":"tool_result","turn":2,"id":"c1","output":"foo.txt bar.txt"}
{"type":"run","turn":3}
```
`nb round.jsonl` — the round enters history as premise; the run continues from there.

**Mid-stream model swap (cheap draft, careful critique), one document:**
```
model claude-haiku-4-5
run draft a first pass at the summary
model claude-sonnet-5
run now critique and tighten the draft
```

**Deterministic headless with a tight approval policy:**
```
approval default deny
approval bash "git status"
approval bash "git diff*"
run review the staged changes and summarize them
```

**Service a model's questions from an answer sheet:**
```
tools none
oracle @answers.md
system You are a deployment assistant. If the target environment is not stated, ask for it and stop.
run Please deploy the api service.
```
with `answers.md`:
```markdown
## deploy-target
The target environment is the staging Kubernetes cluster on AWS (EKS, eu-west-1).
Never touch production during this exercise.
```
The model asks, the oracle selects `deploy-target`, the body enters as a `user` turn
(`"source":"oracle","keys":["deploy-target"]`), and the model finishes:
```bash
nb deploy.nb 2>/dev/null | jq -c 'if .type=="user" and .source=="oracle" then .keys elif .type=="result" then [.exit_reason, .oracle_turns] else empty end'
```
A `MISS` ends the run `oracle_miss`; read the last `assistant_text` to see what was
asked, then add the entry.

**Inspect before running:**
```bash
nb --resolve flow.nb    # print provider/model/output/surface/approval per run
nb --validate flow.nb   # semantic check; exit 1 on any error
nb --compile flow.nb    # the program with its includes resolved, as JSONL; exit 1 on a parse error
```

---

## 10. Failure modes to expect (the sharp edges)

- **`nb "some text"`** → treated as a program *file* named "some text" → file-not-found,
  exit 1. There is no bare-prompt mode. Wrap it: `echo 'run some text' | nb -`.
- **Unknown verb / missing value / bad delta token** → parse error, exit 1. (Note
  `output` is no longer a verb — an `output` line is an unknown directive.)
- **Unknown provider name** → caught by `--validate` (exit 1).
- **A retired costume named** (`harness claude-code`, `codex`, `qwen-code`, in the program
  or as config `"Harness"`) → refused, exit 1, before any request goes out: *"harness
  codex was retired on 2026-10-28. To test in Codex, run Codex: a proctor arm with
  "agent": "codex". …"*. Name no harness, or write `harness nb`.
- **A `provider`/`model` directive whose client cannot be built** → the run **aborts**,
  exit 1, at the next `run` (the client is built there, not at the directive). This covers an unknown entry, an entry naming an implementation that did not
  load, missing required keys (an expired `ApiKey`, an env var absent from a CI job), and
  a throwing `CreateClient`. A program naming a provider is asserting a dependency, so
  nb refuses rather than answering from whichever client was live before it — that
  substitution used to exit 0 with a transcript indistinguishable from a working run.
  Note `--validate` catches only unknown *names*: an entry that is present but
  unbuildable validates clean and fails at run time.
- **Malformed fabricated round** (unpaired call/result, non-monotonic turns) → exit 1.
- **Tool call outside the advertised surface** → refused as "not found" (native tools
  are all-on; MCP is strict-empty until `mcp +server`).
- **Unmatched approval** → denied (**never hangs**, in any mode); the model gets a
  structured denial it can route around, and the turn still completes (exit 0) unless
  policy forces otherwise. A run whose terminal failure *was* the denial exits `4`
  (`approval_denied`).
- **`budget tokens` overshoot:** the ceiling is checked after each model round-trip, so
  a run can exceed it by up to one round-trip before aborting (`token_budget`, exit 3) —
  it can't preempt a generation in flight. `budget wall_ms`, by contrast, cancels the
  in-flight model call at the deadline (`time_budget`, exit 3), so it *does* bound a hung
  provider — but a tool already executing (bash/MCP) still runs to its own per-op timeout
  before the run stops. `loop`/`budget` values below their floor (threshold < 2,
  non-positive) are rejected by `--validate` (exit 1).
- **`oracle` verdicts on a reasoning model.** The side call gives the model ~4k output
  tokens because a thinking model spends its reasoning inside the cap: at 200 tokens a
  local GLM returned an empty verdict every time. A verdict cut off before any text
  arrives is reported as a warning and treated as `DONE`, so the run ends `ok` rather
  than continuing on a guess — if you see that warning, the model needs more room, not a
  different sheet. Expect a verdict to cost a few hundred output tokens on such models;
  `budget tokens` bounds it like everything else. And a sheet entry that names the topic
  but does not actually answer the question is a `MISS`, not a hit (§4.1, *Authoring a
  sheet*).
- **`approval sandbox bwrap` on a non-Linux / no-bwrap host** → hard-fail, exit 1.
- **`mcp +server` naming a server that failed to start** → hard-fail, exit 1 (the
  program selected tools that will never arrive). A configured server that fails but
  is never named is a non-fatal warning to stderr and the run continues.
- **`mcp +server` naming a server that isn't in the manifest at all** → hard-fail,
  exit 1, same reason. The message says "is not configured in mcp.json" to separate
  it from the failed-to-start case.
- **`--mcp` pointing at a missing or malformed manifest** → hard-fail, exit 1. An
  explicit manifest is strict, matching `--config`; the layered `mcp.json` lookup
  stays lenient, where an absent layer is normal.
- **Bash quoting:** both the sandboxed and unsandboxed bash paths pass the command to
  bash verbatim, so bash's own quoting rules apply — `$VAR` and `$(...)` expand in
  double quotes and not in single quotes, exactly as in a terminal. (Before 2026-08-12
  the unsandboxed path escaped `$` and backticks, which stopped expansion but also
  corrupted them inside single quotes, breaking `awk '{print $1}'` and `grep 'foo$'`.)
