---
kind: plan
title: Clear out what the chat client left behind
created: 2026-12-28
updated: 2026-12-28
status: accepted
state: done
touches:
  files:
    - rules/preset-floor.md
    - rules/model-policy-in-prompt-layers.md
    - nb.Core/Utilities/UIColors.cs
    - nb.Core/Utilities/MarkdownRenderer.cs
    - nb.Core/ConversationManager.cs
    - nb.Core/RateLimitRetry.cs
    - nb.Core/Shell/ShellEnvironment.cs
    - theme.json
---

# Clear out what the chat client left behind

`plans/retire-the-repl.md` deleted the REPL. It did not cover the furniture around it: a
theme file, a robot logo, incremental rendering, and prose that still describes a persona
and a REPL. Some of that is tracked in `TODO.md`, which is gitignored, and some nowhere.
This is the one tracked list. Each stage is its own change and is green on its own.

**Check for every stage:** `dotnet build && dotnet test --no-build && ./evals/run.sh --skip-llm`.

## Stage 1. Prose that is false today

No behaviour change. First, because agents read this text as fact.

- **`rules/preset-floor.md`.** It describes a default persona built by
  `BuildDefaultPresetEvents`, a `--spec chat` preset and a bare `nb "prompt"` path. None
  of the three is in the code. What survives is clause 1 (a program is never given an
  implicit persona) and clause 3 (`system` is a plain message). Rewrite it to those two.
- **`rules/model-policy-in-prompt-layers.md`.** Clause 2 puts per-model policy in layered
  `system.*.md` files assembled in `Program.cs`. There are no such files. The live part is
  the prohibition: no engine branch on a model or provider name. Per-model steering now
  belongs to the program or to a config key such as `EditToolStyle`.
- **REPL comments in the present tense.** `ProviderManager.cs`,
  `ProviderUnavailableException.cs` and `ProgramEvaluator.cs` (at the null-client throw)
  say the REPL catches the exception or is a caller.
- **Old plans.** Mark each with a status line, don't rewrite it. Likely superseded:
  `At_Mention_Files`, `TaskHandoff`, `Skills`, `Approval_Enhancements`,
  `console-output-audit`, `console-output-design`, `onboarding-and-kit-ux`,
  `Context_Management`, `Streaming_Output`. Read each one before marking it: `@file`
  includes, for one, are live.

## Stage 2. Dead code and theming

- **The robot.** `UIColors.robot_img_*` has no caller. Delete it with
  `Resources/robot-logo.bmp`, its `EmbeddedResource` line, the `PxSharp` package (use
  `dotnet remove package`; this is its only use) and its `THIRD-PARTY-NOTICES.md` row.
- **Unused colors.** `SpectreAccent`, `SpectreUserPrompt` and the three `Native*`
  constants have no callers.
- **Theming.** Delete `theme.json`, `LoadTheme` and its call in `Program.cs`, and the
  entries in `nb.csproj`, `.dockerignore`, the README and `docs/conversation-program-cli.md`
  §2. Keep the remaining `UIColors` names as constants, so no call site changes.
- **`ShellEnvironment.BuildSystemPromptSection()`** has no caller. Delete it.
- **`.gitignore`** still lists `.nb_conversation_history.*`, `.nb_active_kits.json` and
  `.nb_turn_dumps/`. No code names them.

## Stage 3. Streaming

nb consumes a stream, renders prose as it arrives, then collapses the updates into one
`ChatResponse`. Replace that with one `GetResponseAsync` call.

- **Goes:** the enumerator loop in `ConversationManager`, the streaming override in
  `RetryingChatClient`, and Mock's streaming path once nothing uses it. The test clients
  that implement only the streaming method need moving over.
- **Gain:** a throttle partway through a reply becomes retryable. Today retry stops once
  the first update is out.
- **Already fine:** the Anthropic caching wrapper marks both paths, so prompt caching
  carries over. Its streaming override can go too.
- **Risk 1, token counts.** A provider may report usage differently off the streaming
  path. Compare the trailer's usage before and after on every provider we can reach, and
  list the ones we could not.
- **Risk 2, long replies.** A non-streaming call can sit silent for minutes, and HTTP
  clients, gateways and vendor SDKs may time it out or refuse a large output cap. Entries
  here run `MaxOutputTokens: 64000`, so test one long Claude 5 reply directly and one
  through the gateway. **If that fails, keep streaming on the wire** and delete only the
  incremental rendering.

## Stage 4. Console output in the engine

nb.Core writes status lines straight to the process-global `AnsiConsole`, mostly from
`NbHarness`, `ConversationManager` and `ProviderManager`. Concurrent sessions therefore
share one sink, which is issue #5.

Give each session its own writer, passed in, and send every status line to it. A concrete
class is enough; there is no plugin boundary here, so no interface. Do this after stages
2 and 3, which remove call sites. `MarkdownRenderer` goes here if nothing needs formatted
prose by then. The repro is two overlapping sessions where the first disposes its writer.
The PR says `Fixes #5`.

If #5 needs relief sooner, dropping writes to a disposed sink is a small separate fix.

## Tracked elsewhere

- Trust's cwd rule and the bwrap code: `plans/approval-is-not-a-boundary.md`.
- Moving `plans/`, `bugs/` and `rules/` under `project/`: `plans/repo-structure-cleanup.md`.

## Not leftovers

`@file` includes, `ProgramEvaluator.EvaluateEventAsync`, fabricated history, fake tools
and `ApplyPatch` are current features, some of them for evaluating in-product
chatbots. Leave them alone.

## Decided by the owner, 2026-12-28

1. **Delete `BuildSystemPromptSection()`.** Injecting it by default would break the promise
   that a program gets exactly the system text it writes.
2. **Keep a fixed palette** when theming goes. No call sites change.

## Outcome, 2026-12-28

All four stages landed. Where they differ from the plan:

- **Stage 2** also removed tool detection: every startup ran `which` for 13 tools, and
  only `BuildSystemPromptSection()` read the answer.
- **Stage 3 kept the stream on the wire.** Against a local server that took 130 seconds to
  reply, Anthropic and LocalLlm entries both gave up at 100 seconds without streaming, and
  finished with it. `RetryingChatClient` now streams and returns the whole reply, so a
  throttle partway through is retried. Compaction's summary call had been hitting the
  100-second limit too. Token counts matched before and after on Anthropic and
  AzureFoundry. OpenAI (its configured model returned 404) and Gemini were not checked.
- **Stage 4** deleted `MarkdownRenderer`: replies go to stderr as plain text. A denial now
  goes to the session's `DiagnosticsWriter` like other status lines, so a library host that
  set none no longer sees it on stderr. `NO_COLOR` is honoured again; sessions had been
  replacing the console it was set on.

Found and left alone:

- A provider SDK timeout ends the run as `time_budget`, though no budget was set.
- `SecretScanner` is used only by its own tests.
