---
kind: rule
title: Per-model behavior is data, not engine control flow
created: 2026-06-03
updated: 2026-12-28
provenance:
  source: human
enforces:
  - nb.Core/ConversationManager.cs
  - nb.Core/MCP/McpManager.cs
  - nb.Core/Shell/**
  - "*Tool.cs"
---

# Per-model behavior is data, not engine control flow

The engine must be correct on any untuned `IChatClient`, and all
model- or provider-specific *behavior* must live in data — the program's
own directives, or a `ChatProviders` entry's config keys — never in
engine control flow. We support capability **tiers**, not an
enumerated list of models.

## The three clauses

1. **Correct untuned.** With no model-specific text or config, the
   engine produces correct (if not optimal) behavior on any model that
   speaks `IChatClient`. Tuning may *improve* behavior; the
   baseline must never be *wrong* without it. A model that is wrong
   untuned is a tier-3 model failing the bar — drop it from the
   supported set rather than bending the engine around it.

2. **Policy is data, not code.** Per-model steering is text the program
   writes, or a key on the provider entry that any entry may set
   (`EditToolStyle`, `MaxOutputTokens`, `Temperature`). The engine — the
   turn loop, tool registration, the reminder logic, provider dispatch —
   contains **no conditional branch keyed on a model or provider
   identity**. Branching on a config key's value is allowed; branching on
   the model's name is not.

3. **Provider mechanics stay behind the plugin.** Provider-unique turn
   mechanics (e.g. OpenAI `phase` / `previous_response_id`) stay inside a
   plugin's `IChatClient`, or are not built. They do not enter the shared
   engine and `IChatClientProvider` is not widened to carry them. See the
   provider-boundary note distilled from the todo-tool work.

## Why

- The data plane (messages, tools, streaming) genuinely converged into
  `IChatClient` and still holds. What diverges across models is the
  *policy* plane (how to prompt, when to plan, how hard to push
  completion) — which was never converged; pre-GPT-5 it only looked
  unified because the field was a two-model monoculture.
- Tiering bounds maintenance to ~constant (number of capability tiers),
  not unbounded (number of models). The long tail gets the default tier
  and "good enough."
- nb is the proving ground for downstream projects. The artifact that
  fans out is this discipline — `IChatClient` core, policy as data, no
  model branches in code — not any individual model's prompt. Inherit the
  discipline and the downstream projects are inoculated; inherit
  per-model handling and they rot in lockstep.

## How violations look

- A model- or provider-name string comparison in the engine, e.g.
  `if (model.Contains("qwen"))` or `if (providerName == "AzureFoundry")`
  inside `ConversationManager`'s turn/tool/reminder path. (The canary:
  the engine currently has **zero** such branches. Keep it zero.)
- A provider plugin that requires the engine to special-case its
  request/response handling instead of absorbing it behind `IChatClient`.
- A new field on `IChatClientProvider` whose purpose is to carry
  provider-specific turn metadata into shared code.
- Behavioral steering (plan-first nudges, completion pressure) hard-coded
  into a globally-registered tool description instead of the program,
  when that steering helps some tiers and hurts others.

## Revisions

- **2026-12-28.** Clause 2 named layered `system.*.md` prompt files, which left with the
  default persona. Policy now lives in the program and in provider entries. The
  prohibition on engine branches is unchanged. The filename is kept because plans cite it.
