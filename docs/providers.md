# Providers

nb has no built-in providers. Every provider is a plugin loaded at runtime from
`providers/` next to the binary, each in its own `AssemblyLoadContext`. All shipped
providers are compiled into `bin/{Config}/net10.0/providers/` during a build.

## Shipped providers

- **AzureOpenAI**: Chat Completions on classic Azure OpenAI resources.
- **AzureFoundry**: Responses API on classic Azure OpenAI resources. Needed for
  codex-family models such as `gpt-5-codex`, and any other Responses-API-only model.
- **OpenAI**: the direct OpenAI API.
- **Anthropic**: Claude models with function calling.
- **Google Gemini**: Google's generative AI models.
- **LocalLlm**: local servers on the OpenAI wire.
- **Mock**: a testing provider with no API key. See [`testing.md`](testing.md).

## Selecting a provider

A program selects with the `provider` and `model` directives, and can switch between
runs within one document. Connection details (endpoint and key) stay in config; only
the model name travels in the program.

Provider entries are labels, not implementations. An entry's `Name` is free-form. The
optional `Provider` field names the implementation behind it, so several entries can
share one:

```jsonc
{ "Name": "LocalCoder", "Provider": "LocalLlm", "Endpoint": "http://127.0.0.1:8081/v1", "Model": "qwen3-coder-next" },
{ "Name": "LocalAir",   "Provider": "LocalLlm", "Endpoint": "http://127.0.0.1:8082/v1", "Model": "glm-4.5-air" }
```

Omit `Provider` and it defaults to `Name`.

Per-entry fields worth knowing:

- `Harness`: optional, and `nb` is the only value. The costumes (`claude-code`,
  `codex`, `qwen-code`) retired on 2026-10-28, and an entry still naming one is refused
  with the replacement; delete the field.
- `MaxContextTokens`: set when a model's context window is non-standard.
- `MaxOutputTokens`: the cap on one reply, thinking included; default 10000. A thinking
  model asked for a long answer can spend all of 10000 thinking and say nothing, so
  raise it for one (Claude 5 models take up to 128000; nb streams the reply over the
  wire, so a long one does not time out). Some older models refuse a cap above their own
  limit, which is why the default stays low. A reply that reaches the cap ends the run as
  `max_output` (exit 3), with what it said kept.
- `PromptCache` (Anthropic entries): `5m` (the default), `1h` or `off`. nb asks Anthropic
  to cache the prompt at the end of the system prompt and at the end of each request, so
  a tool loop re-reads its history at the cache price instead of buying it again every
  round, and runs that share tools and system prompt share that prefix. The value is how
  long an unread cache entry lives. `5m` suits anything whose requests start under five
  minutes apart; `1h` costs twice as much to write (2x the input price against 1.25x)
  and pays off only when gaps run longer, such as a tool that builds for ten minutes.
  `off` sends no `cache_control`: use it behind a gateway that rejects the field, or for
  one-shot prompts that never repeat, which would pay the write premium and read nothing
  back. A prompt under the model's minimum (512 to 4096 tokens) is not cached and costs
  nothing extra. The trailer's `usage.cache_read` and `usage.cache_write` say what
  happened.
- `Api` (`OpenAI` and `LocalLlm` entries): `chat` (the default, Chat Completions at
  `/chat/completions`) or `responses` (OpenAI Responses API at `/responses`). Use
  `responses` for newer OpenAI reasoning models that reject function tools on Chat
  Completions or require `/v1/responses` for reasoning across tool turns. Unrecognized
  values fail at startup.
- `ReasoningEffort` (`OpenAI` and `LocalLlm` entries): optional explicit reasoning effort
  level sent on every call (`reasoning_effort` on Chat Completions; `reasoning.effort` on
  the Responses API). Accepted values are `none`, `minimal`, `low`, `medium`, `high`, and
  `xhigh` (case-insensitive). Omit it to leave the parameter off the wire and use the
  server's default. Unrecognized values fail at startup.
- `Temperature`: sent on every call for that entry. Leave it unset on an entry for a Claude 5 model; those
  models reject the parameter.

## Routing through an authenticated gateway

`Endpoint` points an entry at a proxy, and `Headers` supplies whatever that proxy needs
to authenticate you: a Cloudflare AI Gateway, a corporate LLM proxy, anything that
checks its own bearer token before forwarding upstream.

```jsonc
{ "Name": "GwSonnet", "Provider": "Anthropic",
  "Endpoint": "https://gateway.example.com/account/gw/anthropic",
  "ApiKey": "${ANTHROPIC_API_KEY}",
  "Headers": { "cf-aig-authorization": "Bearer ${CF_AIG_TOKEN}" },
  "Model": "claude-sonnet-5" }
```

Every header is sent on every request alongside the provider SDK's own auth header, or
instead of it if you name the same header, since a configured value replaces the SDK's.
Values are ordinary config values, so `${VAR}` is expanded at startup and the token
never has to live in the file.

If the gateway holds the upstream key itself (stored-keys or BYOK mode), leave `ApiKey`
out. An entry that carries `Headers` does not need one.

Supported on `Anthropic`, `OpenAI`, `LocalLlm`, `AzureOpenAI`, and `AzureFoundry`. Not
on `Gemini`, whose SDK accepts neither a custom base URL nor a custom HTTP stack.

## Which Azure provider do I want?

Match the API shape your deployment exposes:

| Your deployment URL looks like | Use |
|---|---|
| `https://<name>.{openai.azure.com,cognitiveservices.azure.com}/openai/deployments/<name>/chat/completions?...` | `AzureOpenAI` |
| `https://<name>.{openai.azure.com,cognitiveservices.azure.com}/openai/responses?...` | `AzureFoundry` |

Both accept either the resource root or the full deployment URL in `Endpoint`; the
plugin strips to the host. The `Model` field is your deployment name, not the model
family name. If Azure shows an endpoint on `services.ai.azure.com` with a
`/api/projects/<project>/...` path, that is the newer Foundry Unified Endpoint and
neither provider targets it directly. Open an issue if you need that variant.

## `EditToolStyle`

A per-entry field that selects the file-edit surface: `EditReplace` (default)
advertises `edit_file` and `write_file`; `ApplyPatch` advertises `apply_patch` instead.
They are mutually exclusive because GPT-family models confuse the two when both are
present. Set `ApplyPatch` on an entry for a GPT-family model: it offers that model its
preferred edit tool on nb's own surface.

## Writing your own provider

1. Create a project and add the abstractions package:
   ```bash
   dotnet add package nb.Providers.Abstractions
   ```
2. Implement `IChatClientProvider`: supply an `IChatClient` from
   Microsoft.Extensions.AI plus basic configuration wiring.
3. Build and copy the assembly to a new subdirectory under `providers/`.
4. Add the entry to `appsettings.json`.

See [nb.Providers.Abstractions](https://www.nuget.org/packages/nb.Providers.Abstractions)
for the interface documentation and examples. The interface is a versioned public
contract with out-of-tree implementers; additions to it keep default implementations.
