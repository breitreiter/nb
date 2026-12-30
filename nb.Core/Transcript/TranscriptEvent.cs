using System.Text.Json.Nodes;

namespace nb.Transcript;

/// <summary>
/// One event in nb's transcript schema — the single wire format for jsonl
/// output, seed input, /save export, and hooks. See plans/transcript-schema.md.
///
/// The event stream is the canonical form; a message array is a derived view.
/// Core events (<see cref="UserEvent"/>, <see cref="AssistantTextEvent"/>,
/// <see cref="SystemEvent"/>, <see cref="ToolCallEvent"/>,
/// <see cref="ToolResultEvent"/>) round-trip losslessly. Enrichment
/// (<see cref="ThinkingEvent"/>, <see cref="AssistantJsonEvent"/>,
/// <see cref="ResultEvent"/>, and the <c>approved</c>/<c>result</c> fields) is
/// emitted on output and ignored on seed-load: output is a superset, seed-load
/// reads the subset it needs.
/// </summary>
public abstract record TranscriptEvent
{
    /// <summary>Wire discriminator (the <c>"type"</c> field). Pinned by each subtype.</summary>
    public abstract string Type { get; }

    /// <summary>
    /// Monotonic per-round counter shared by every event of one assistant round,
    /// so a loader re-batches a turn's <see cref="ToolCallEvent"/>s into one
    /// assistant message and its <see cref="ToolResultEvent"/>s into the
    /// following tool message. Null on run-level events (the <see cref="ResultEvent"/>
    /// trailer) and on a bare <see cref="RunEvent"/>.
    /// </summary>
    public int? Turn { get; init; }
}

/// <summary>A role-tagged message carrying either flat <see cref="Text"/> or multipart <see cref="Content"/>.</summary>
public abstract record MessageEvent : TranscriptEvent
{
    /// <summary>Flat text content — the common case. Mutually exclusive with <see cref="Content"/>.</summary>
    public string? Text { get; init; }

    /// <summary>Multipart content (text + image parts). Emitted when a turn is multimodal.</summary>
    public IReadOnlyList<ContentPart>? Content { get; init; }
}

public sealed record UserEvent : MessageEvent
{
    public override string Type => "user";

    /// <summary>
    /// Enrichment: which of nb's injected reminders this turn is (<c>"loop"</c>,
    /// <c>"todo"</c>). Omitted for an ordinary user turn, so a plain transcript is
    /// unchanged; ignored on seed-load, like every enrichment field — the turn replays
    /// as an ordinary user message.
    /// </summary>
    public string? Source { get; init; }
}

public sealed record AssistantTextEvent : MessageEvent
{
    public override string Type => "assistant_text";
}

/// <summary>A plain system-role message. Round-trips like any other message — "the system prompt" is not special-cased.</summary>
public sealed record SystemEvent : MessageEvent
{
    public override string Type => "system";
}

/// <summary>Model reasoning. Output-only: reaches the stream for a debugging human, discarded on seed-load (must not re-enter model view).</summary>
public sealed record ThinkingEvent : TranscriptEvent
{
    public override string Type => "thinking";
    public string Text { get; init; } = "";
}

public sealed record ToolCallEvent : TranscriptEvent
{
    public override string Type => "tool_call";

    /// <summary>The only join key between a call and its result. Must survive every representation.</summary>
    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Call arguments with original JSON types preserved (numbers stay numbers, bools stay bools).</summary>
    public JsonObject? Arguments { get; init; }

    /// <summary>
    /// Enrichment: whether the call was authorized — <c>allow</c> or <c>deny</c>. Ignored on
    /// seed-load. Instrumented live (history does not carry it) and passed into the mapper,
    /// the same route <see cref="UsageInfo"/> takes to the trailer.
    ///
    /// A refusal is the load-bearing observation here: once nothing prompts, a denial is the
    /// only non-allow outcome, and a transcript that does not record it cannot be compared
    /// against one that does. See plans/approval-without-prompts.md.
    /// </summary>
    public string? Approved { get; init; }

    /// <summary>
    /// Enrichment: which rung of the approval ladder decided <see cref="Approved"/> —
    /// <c>pre-approved</c>, <c>safe</c>, <c>trust</c>, <c>default-deny</c>, <c>no-match</c>.
    /// Ignored on seed-load. Separate from the verdict because "allowed by the safe list"
    /// and "allowed because the run was trusted" are different experiments.
    /// </summary>
    public string? ApprovalReason { get; init; }

    /// <summary>
    /// Enrichment: the MCP server and tool the call names, null for any other tool. Ignored
    /// on seed-load. <see cref="Name"/> is the two joined by an underscore, which either may
    /// itself contain, so a reader cannot take them back out of it.
    /// </summary>
    public McpToolRef? Mcp { get; init; }
}

/// <summary>An MCP server's tool: the server as mcp.json names it, the tool as the server does.</summary>
public sealed record McpToolRef(string Server, string Tool);

public sealed record ToolResultEvent : TranscriptEvent
{
    public override string Type => "tool_result";

    public required string Id { get; init; }

    /// <summary>The exact model-facing payload — the one thing seed-load consumes and that must round-trip byte-for-byte.</summary>
    public required string Output { get; init; }

    /// <summary>Enrichment: structured mirror of <see cref="Output"/> (exit_code, entries, truncated, …). Ignored on seed-load.</summary>
    public JsonObject? Result { get; init; }
}

/// <summary>Enrichment: the parsed final <c>```json</c> fence, a convenience over the canonical <see cref="AssistantTextEvent"/>. Ignored on seed-load.</summary>
public sealed record AssistantJsonEvent : TranscriptEvent
{
    public override string Type => "assistant_json";
    public JsonNode? Value { get; init; }
}

/// <summary>
/// The sole invocation directive: sends the accumulated conversation to the
/// model. In a program (input) it marks where inference happens; in a recorded
/// transcript (output) a past run appears as the assistant result it produced,
/// so this event is an input-side directive. <see cref="Prompt"/> carries the
/// inline-prompt sugar (<c>run &lt;text&gt;</c> = <c>user &lt;text&gt;</c> then <c>run</c>).
/// </summary>
public sealed record RunEvent : TranscriptEvent
{
    public override string Type => "run";
    public string? Prompt { get; init; }
}

// ---- Config directives -----------------------------------------------------
// Set the envelope going forward; order matters (a directive governs every
// directive after it until overridden). Run-level, not conversation messages —
// Turn is null. See plans/conversation-program-evaluator.md ("The program model").

/// <summary>Select the active provider for subsequent runs.</summary>
public sealed record ProviderEvent : TranscriptEvent
{
    public override string Type => "provider";
    public required string Name { get; init; }
}

/// <summary>Select the model for subsequent runs.</summary>
public sealed record ModelEvent : TranscriptEvent
{
    public override string Type => "model";
    public required string Name { get; init; }
}

/// <summary>
/// Select the harness whose tool surface, result formatting and prompt preamble the
/// run wears — nb's own by default, or a costume imitating another agent's harness.
/// See plans/harness-emulation.md; names come from <c>HarnessRegistry</c>.
/// </summary>
public sealed record HarnessEvent : TranscriptEvent
{
    public override string Type => "harness";
    public required string Name { get; init; }
}

/// <summary>
/// A tool-surface directive with delta semantics: <see cref="Add"/> /
/// <see cref="Remove"/> toggle named members and <see cref="Reset"/> (the source
/// <c>none</c> token) clears the surface. Presets establish a baseline; a program
/// layered after adds or drops without restating the set.
/// </summary>
public abstract record SurfaceDirectiveEvent : TranscriptEvent
{
    public IReadOnlyList<string> Add { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Remove { get; init; } = Array.Empty<string>();
    public bool Reset { get; init; }
}

/// <summary>Enable/disable MCP servers by name (baseline empty). <c>mcp +figma -tester</c>.</summary>
public sealed record McpEvent : SurfaceDirectiveEvent
{
    public override string Type => "mcp";
}

/// <summary>Enable/disable native tools by name (baseline all-on). <c>tools -bash</c>, <c>tools none</c>.</summary>
public sealed record ToolsEvent : SurfaceDirectiveEvent
{
    public override string Type => "tools";
}

/// <summary>
/// An approval-policy directive: <c>approval &lt;key&gt; &lt;value&gt;</c> where key is
/// <c>bash</c> (add an auto-approve command pattern), <c>mcp</c> (add an allow glob),
/// <c>search</c> / <c>fetch</c> (<c>allow</c> — grant the search_web / fetch_url tool),
/// <c>sandbox</c> (<c>none</c> | <c>bwrap</c> | <c>bwrap-net</c>), or <c>default</c>
/// (<c>prompt</c> | <c>deny</c> — how far an unmatched call climbs before it is refused;
/// both tiers refuse it). Layers onto the config-seeded policy
/// (plans/approval-policy-and-sandbox.md).
/// </summary>
public sealed record ApprovalEvent : TranscriptEvent
{
    public override string Type => "approval";
    public required string Key { get; init; }
    public required string Value { get; init; }
}

/// <summary>
/// A doom-loop-detector directive: <c>loop &lt;n&gt;</c> sets the repetition threshold
/// (a soft <c>&lt;system_reminder&gt;</c> nudge fires after N repeated tool-call
/// sequences); <c>loop off</c> (<see cref="Enabled"/> false) disables the detector.
/// On by default. Run-level; governs subsequent runs.
/// </summary>
public sealed record LoopEvent : TranscriptEvent
{
    public override string Type => "loop";

    /// <summary>Whether the detector runs at all. <c>loop off</c> sets this false.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Repetitions before the nudge fires. Meaningful only when <see cref="Enabled"/>.</summary>
    public int Threshold { get; init; }
}

/// <summary>
/// A resource-budget directive: <c>budget &lt;key&gt; &lt;value&gt;</c> where key is
/// <c>tokens</c> (session-cumulative token ceiling — the run aborts with
/// <see cref="ExitReasons.TokenBudget"/> once total usage crosses it),
/// <c>tool_calls</c> (a per-turn override of the tool-call cap) or <c>wall_ms</c>
/// (wall-clock ceiling). Run-level.
/// </summary>
public sealed record BudgetEvent : TranscriptEvent
{
    public override string Type => "budget";
    public required string Key { get; init; }
    public required long Value { get; init; }
}

/// <summary>Run-level trailer (Turn is null). Not a conversation message — carries telemetry and the exit reason. Ignored on seed-load.</summary>
public sealed record ResultEvent : TranscriptEvent
{
    public override string Type => "result";
    public string ExitReason { get; init; } = "ok";
    public UsageInfo? Usage { get; init; }
    public int? Turns { get; init; }
    public int? ToolCalls { get; init; }
    /// <summary>Wall-clock time evaluating the program, excluding engine startup.</summary>
    public long? DurationMs { get; init; }

    /// <summary>
    /// Of <see cref="DurationMs"/>, the part spent blocked on a provider: inference,
    /// pacing, backoff and retries. One bucket on purpose —
    /// a consumer cannot act on *why* a provider was slow, only on the complement.
    /// <c>duration_ms - provider_ms</c> is the run's own work, where a slow tool call
    /// shows up. bugs/Trailer_Never_Carries_Duration.md
    /// </summary>
    public long? ProviderMs { get; init; }

    /// <summary>
    /// The provider entry that actually answered. Always emitted, unlike
    /// <see cref="Harness"/>: omitting it when it matches the configured default would
    /// reintroduce the ambiguity this field exists to remove, because the default is
    /// config-dependent and a reader of the transcript cannot resolve it.
    /// bugs/Failed_Provider_Directive_Silently_Substitutes.md
    /// </summary>
    public string? Provider { get; init; }

    /// <summary>
    /// The model that actually answered. Always emitted, for the same reason as
    /// <see cref="Provider"/> and more urgently: the effective model is often in neither
    /// the program nor the config — a program may name no <c>model</c>, an entry may set
    /// no <c>Model</c>, and the plugin's own default then decides. A sweep across model
    /// names otherwise produces per-model results whose attribution comes from the
    /// harness's intent rather than from the run.
    /// bugs/Effective_Model_Is_Not_On_The_Trailer.md
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// The effective model and engine settings that governed the run, read off the live
    /// engine rather than looked up from config (#12). Always emitted on live runs (with
    /// defaults included; nullable entry knobs like <c>temperature</c> and
    /// <c>presence_penalty</c> omitted when unset) so transcripts from two <c>--config</c>
    /// sweeps cannot look identical when their conditions differed. Strict allowlist:
    /// connection details (<c>Endpoint</c>, <c>ApiKey</c>, <c>Headers</c>) never appear.
    /// </summary>
    public RunSettings? Settings { get; init; }

    /// <summary>
    /// USD, emitted only when a provider entry declared a price — so a trailer from an
    /// unpriced entry (every entry in appsettings.example.json, and Mock) is byte-identical
    /// to before this field existed. Inherits <c>usage.estimated</c>.
    /// bugs/Feature_Trailer_Carries_Cost_When_The_Entry_Declares_A_Price.md
    /// </summary>
    public double? Cost { get; init; }

    /// <summary>SHA-256 of the resolved program — the serialized event list that ran,
    /// not the source text. Always emitted.</summary>
    public string? ProgramSha256 { get; init; }

    /// <summary>nb.Core's informational version. Always emitted: a reader cannot tell
    /// "no version because it opted out" from "no version because this is an old nb".</summary>
    public string? NbVersion { get; init; }

    /// <summary>
    /// The harness the run wore, when it was not nb's own. Omitted for the default, so a
    /// plain trailer stays byte-identical to before this field existed. Recorded for the
    /// same reason the model is: a corpus of runs spanning more than one costume cannot
    /// be interpreted without it.
    /// </summary>
    public string? Harness { get; init; }

    /// <summary>
    /// How many tool calls were refused. Omitted when zero, so a run that hit no denials
    /// keeps a trailer byte-identical to before this field existed.
    ///
    /// The run-level counterpart to <see cref="ToolCallEvent.Approved"/>: a reader
    /// scanning trailers across a corpus can see that a run was fighting its authorization
    /// envelope without replaying it call by call.
    /// </summary>
    public int? Denied { get; init; }
}

/// <summary>
/// Allowlisted effective engine settings recorded on the run-level <see cref="ResultEvent"/>
/// trailer (and embedded in both ATIF trajectory formats). Captures the values the engine
/// actually ran with, never connection credentials or endpoints (#12).
/// </summary>
public sealed record RunSettings
{
    public float? Temperature { get; init; }
    public float? PresencePenalty { get; init; }
    public int? MaxOutputTokens { get; init; }
    public int? MaxContextTokens { get; init; }
    public string? EditToolStyle { get; init; }
    public bool? Trust { get; init; }
    public int? MaxToolCalls { get; init; }
    public double? CompactionThreshold { get; init; }
}

/// <summary>Token usage on the run-level <see cref="ResultEvent"/> trailer.</summary>
public sealed record UsageInfo
{
    public long? Input { get; init; }
    public long? Output { get; init; }
    public long? Total { get; init; }

    /// <summary>
    /// Input tokens the provider served from its prompt cache, and input tokens it wrote
    /// to it. Both are parts of <see cref="Input"/>, not additions to it: what was billed
    /// at the plain input price is <c>input - cache_read - cache_write</c>. Omitted when
    /// zero, so a run that cached nothing has the trailer it always had.
    /// </summary>
    public long? CacheRead { get; init; }
    public long? CacheWrite { get; init; }

    /// <summary>
    /// True when the counts are nb's own size estimate rather than the provider's report
    /// — the provider (or something between nb and it) sent no usage. Emitted as
    /// <c>"estimated": true</c> and omitted otherwise, so a measured trailer is
    /// byte-identical to before. Don't bill from an estimated trailer.
    /// </summary>
    public bool Estimated { get; init; }
}

/// <summary>One part of a multipart message body.</summary>
public abstract record ContentPart
{
    public abstract string Kind { get; }
}

public sealed record TextPart : ContentPart
{
    public override string Kind => "text";
    public string Text { get; init; } = "";
}

/// <summary>
/// An image part. Images don't fully round-trip in v1: <see cref="Data"/> (base64)
/// is emitted when present, but the durable stand-in is <see cref="Note"/> — the
/// text placeholder the model actually saw (e.g. "[Image loaded: x.png]").
/// </summary>
public sealed record ImagePart : ContentPart
{
    public override string Kind => "image";
    public string? MediaType { get; init; }
    public string? Data { get; init; }
    public string? Note { get; init; }
}
