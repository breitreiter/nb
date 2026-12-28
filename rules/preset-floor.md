---
kind: rule
title: A program gets only the text and tools it asks for
created: 2026-07-12
updated: 2026-12-28
provenance:
  source: claude
enforces:
  - Program.cs
  - nb.Core/ProgramEvaluator.cs
---

# A program gets only the text and tools it asks for

nb adds nothing to a program. What is under test must not be wrapped in something the
program's author did not write.

## The clauses

1. **No implicit persona.** nb evaluates exactly the directives it is given. A program
   with no `system` directive sends no system message.

2. **`system` is a plain message.** There is no special "the system prompt". A program may
   write zero or more `system` directives anywhere. They round-trip like any other
   message, and a `--seed` transcript's own `system` messages are kept as premise.

3. **No implicit MCP tools.** A program reaches no MCP server until it writes
   `mcp +server` (`plans/tool-surface-directives.md`). Native tools are on by default and
   filtered with `tools`.

## How violations look

- Environment details (OS, cwd, installed tools) added to the system text by default.
- A seed's `system` messages dropped or merged.
- A configured MCP server offered to a program that never named it.

The first two are checked by `evals/run.sh` ("no persona", "own system message survives").

## Revisions

- **2026-12-28.** The rule was about a default persona for the bare `nb "prompt"` path,
  and about keeping it out of programs. That path and its `--spec chat` preset are gone,
  so there is no floor left to describe. The filename is kept because plans cite it.
