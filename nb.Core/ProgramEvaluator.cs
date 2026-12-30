using Microsoft.Extensions.AI;
using nb.Harness;
using nb.Shell;
using nb.Transcript;

namespace nb;

/// <summary>
/// Evaluates a conversation-program: an ordered stream of transcript events.
/// Config directives set the envelope going forward (a provider/model change swaps
/// the chat client at the next run), turn directives append messages, and each
/// <c>run</c> invokes the model on the accumulated state. See
/// plans/conversation-program-evaluator.md.
///
/// v1 scope: provider/model/output config, mcp/tools surface directives,
/// system/user/assistant/tool_call/tool_result turns, and run (with mid-stream
/// provider/model swap). Message-bearing turns buffer and flush through
/// <see cref="TranscriptLoader.ToHistory"/> at each run (and at the end), so a
/// turn's assistant text + its tool calls batch into one assistant message and
/// its results into one tool message — exactly as a seed loads. tool_call/
/// tool_result are fabricated premise (author them in JSONL; source syntax has no
/// verb for them), not live invocations.
/// </summary>
public sealed class ProgramEvaluator
{
    private readonly ConversationManager _conversation;
    // (provider, model) -> a chat client, or null on failure. Either may be null
    // (fall back to the configured default). The factory owns config/model override.
    private readonly Func<string?, string?, IChatClient?> _clientFactory;
    private readonly IList<string> _warnings;
    // Surface directives seen so far; re-folded into a ToolSurface before each run
    // so mcp/tools deltas take effect (plans/tool-surface-directives.md).
    private readonly List<SurfaceDirectiveEvent> _surfaceDirectives = new();
    // Message-bearing events awaiting the next run (or the final flush). Batched
    // per turn by TranscriptLoader.ToHistory, the same path a seed takes.
    private readonly List<TranscriptEvent> _turnBuffer = new();
    private readonly Func<string?, string?>? _defaultHarness;
    // Provider label (null = active) -> that entry's settings, for a provider switch.
    private readonly Func<string?, EntrySettings>? _settingsFor;
    private bool _harnessNamed;
    // A provider/model directive since the last client build. The client is built at the
    // next run, not at the directive: `provider X` + `model Y` must mean X on Y whichever
    // line comes first, and building at `provider` would use a model not yet named (#3).
    private bool _clientStale;

    public string? Provider { get; private set; }
    public string? Model { get; private set; }

    /// <summary>The harness in effect. Always nb's own surface; kept for the trailer and <c>--resolve</c>.</summary>
    public string Harness { get; private set; } = HarnessRegistry.Default;

    /// <param name="defaultHarness">
    /// The harness config names for a program that names none by its first <c>run</c>,
    /// given the provider label in effect (null = the active one). Null means nb; a
    /// retired or unknown name is refused before any model call.
    /// </param>
    /// <param name="settingsFor">
    /// The settings of the entry a switch lands on, given its label (null = the active
    /// one). A host that supplies none keeps the settings the conversation was built with.
    /// </param>
    public ProgramEvaluator(ConversationManager conversation, Func<string?, string?, IChatClient?> clientFactory, IList<string>? warnings = null,
        Func<string?, string?>? defaultHarness = null, Func<string?, EntrySettings>? settingsFor = null)
    {
        _settingsFor = settingsFor;
        _conversation = conversation;
        _clientFactory = clientFactory;
        _warnings = warnings ?? new List<string>();
        _defaultHarness = defaultHarness;
    }

    public async Task EvaluateAsync(IReadOnlyList<TranscriptEvent> program, CancellationToken cancellationToken = default)
    {
        for (var i = 0; i < program.Count; i++)
        {
            // A cancelled program stops where it is: no later run starts, or adds its prompt.
            if (cancellationToken.IsCancellationRequested)
            {
                _conversation.SetOutcome(ExitReasons.Cancelled);
                break;
            }
            await EvaluateEventAsync(program[i], cancellationToken);

            // The model never answered, so every later run would build on a missing turn,
            // and its outcome would replace this one (issue #18).
            if (program[i] is RunEvent && _conversation.LastOutcome is ExitReasons.ProviderError or ExitReasons.RateLimited)
            {
                var skipped = program.Skip(i + 1).OfType<RunEvent>().Count();
                if (skipped > 0)
                    _warnings.Add($"stopped at {_conversation.LastOutcome}: {skipped} later run{(skipped == 1 ? "" : "s")} did not start");
                break;
            }
        }

        // Trailing turns with no run after them still join the built conversation.
        FlushTurns();
    }

    /// <summary>
    /// Evaluate one directive against the running state, WITHOUT the end-of-program
    /// flush — so a library host can drive the same evaluator one directive at a time.
    /// A <c>run</c> flushes buffered turns and invokes; trailing turns are flushed by
    /// <see cref="EvaluateAsync"/>.
    ///
    /// (This was the REPL's entry point until it was deleted 2026-09-09; it stays public
    /// for the incremental library host — plans/retire-the-repl.md, open question 3.)
    /// </summary>
    public async Task EvaluateEventAsync(TranscriptEvent ev, CancellationToken cancellationToken = default)
    {
        switch (ev)
        {
            case ProviderEvent p:
                Provider = p.Name;
                _clientStale = true;
                break;
            case ModelEvent m:
                Model = m.Name;
                _clientStale = true;
                break;
            case HarnessEvent h:
                // The parser refuses a bad name with a line number; JSONL bytecode reaches
                // here unchecked, so the evaluator is where both paths meet.
                if (HarnessRegistry.Refusal(h.Name) is { } refusal)
                    throw new NbStartupException(refusal);
                _harnessNamed = true;
                break;
            case SurfaceDirectiveEvent sd:
                _surfaceDirectives.Add(sd);
                break;
            case ApprovalEvent ap:
                ApplyApproval(ap);
                break;
            case LoopEvent lp:
                _conversation.SetDoomLoop(lp.Enabled, lp.Threshold);
                break;
            case BudgetEvent bg:
                ApplyBudget(bg);
                break;
            case SystemEvent or UserEvent or AssistantTextEvent or ToolCallEvent or ToolResultEvent:
                // A message-bearing turn: buffer until the next run flushes it.
                _turnBuffer.Add(ev);
                break;
            case RunEvent r:
                await PromptAsync(r.Prompt is null ? null : new ChatMessage(ChatRole.User, r.Prompt), cancellationToken);
                break;
            // ThinkingEvent / AssistantJsonEvent / ResultEvent: output-only, ignored on input.
        }
    }

    /// <summary>
    /// What a <c>run</c> does, with its prompt as a message: an ACP prompt arrives as one, and
    /// may carry images. Buffered turns flush first.
    /// </summary>
    public async Task PromptAsync(ChatMessage? prompt, CancellationToken cancellationToken = default)
    {
        EnsureHarnessNamed();
        if (_clientStale) SwapClient();
        FlushTurns();
        _conversation.SetToolSurface(ToolSurface.Fold(_surfaceDirectives, ConversationManager.NativeToolNames));
        await _conversation.RunAsync(prompt, cancellationToken);
    }

    // A program that names no harness runs on nb's own surface, unless config names one,
    // which is then checked like a directive: a config written before the costumes retired
    // fails with the redirect rather than silently running bare.
    private void EnsureHarnessNamed()
    {
        if (_harnessNamed) return;
        _harnessNamed = true;

        if (_defaultHarness?.Invoke(Provider) is { } name && !string.IsNullOrWhiteSpace(name)
            && HarnessRegistry.Refusal(name) is { } refusal)
            throw new NbStartupException(refusal);
    }

    // Batch buffered turns into history via the same loader a seed uses, so a
    // turn's assistant text + tool calls become one assistant message and its
    // results one tool message. ToHistory validates tool_call/tool_result pairing
    // (a program's fabricated rounds must be complete before the run consuming them).
    private void FlushTurns()
    {
        if (_turnBuffer.Count == 0) return;
        _conversation.AppendHistory(TranscriptLoader.ToHistory(_turnBuffer));
        _turnBuffer.Clear();
    }

    // Layer an `approval` directive onto the config-seeded policy. Takes effect for
    // subsequent runs, like the other config directives (plans/approval-policy-and-sandbox.md).
    private void ApplyApproval(ApprovalEvent ap)
    {
        var policy = _conversation.ApprovalPolicy;
        switch (ap.Key)
        {
            case "bash":
                policy.AddBashPattern(ap.Value);
                break;
            case "mcp":
                policy.AddMcpGlob(ap.Value);
                break;
            case "default":
                if (ap.Value.Equals("deny", StringComparison.OrdinalIgnoreCase))
                    policy.SetDefault(ApprovalDefault.Deny);
                else if (ap.Value.Equals("prompt", StringComparison.OrdinalIgnoreCase))
                    policy.SetDefault(ApprovalDefault.Prompt);
                else
                    _warnings.Add($"approval default '{ap.Value}' unknown (prompt | deny) — ignored");
                break;
            case "search":
                // search_web is a single capability with no argument worth matching,
                // so it grants as a flag rather than a pattern list.
                if (ap.Value.Equals("allow", StringComparison.OrdinalIgnoreCase))
                    policy.SetSearchAllowed(true);
                else if (ap.Value.Equals("prompt", StringComparison.OrdinalIgnoreCase))
                    policy.SetSearchAllowed(false);
                else
                    _warnings.Add($"approval search '{ap.Value}' unknown (allow | prompt) — ignored");
                break;
            case "fetch":
                // Same shape as search: a single capability, granted as a flag.
                if (ap.Value.Equals("allow", StringComparison.OrdinalIgnoreCase))
                    policy.SetFetchAllowed(true);
                else if (ap.Value.Equals("prompt", StringComparison.OrdinalIgnoreCase))
                    policy.SetFetchAllowed(false);
                else
                    _warnings.Add($"approval fetch '{ap.Value}' unknown (allow | prompt) — ignored");
                break;
            case "sandbox":
                // Requested-but-unavailable hard-fails the run (ratified), like a bad
                // config Sandbox value — caught by RunProgramAsync → exit 1.
                if (!BwrapSandbox.TryParse(ap.Value, out var mode, out var allowNet))
                    _warnings.Add($"approval sandbox '{ap.Value}' unknown (none | bwrap | bwrap-net) — ignored");
                else if (mode == SandboxMode.Bwrap && !BwrapSandbox.IsAvailable())
                    throw new SandboxUnavailableException("Sandbox 'bwrap' requested but bubblewrap (bwrap) is not available on this host (Linux + bwrap on PATH required).");
                else
                    policy.SetSandbox(mode, allowNet);
                break;
            default:
                _warnings.Add($"approval key '{ap.Key}' unknown (bash | mcp | search | default | sandbox) — ignored");
                break;
        }
    }

    // Layer a `budget` directive onto the running conversation (subsequent runs).
    private void ApplyBudget(BudgetEvent bg)
    {
        switch (bg.Key)
        {
            case "tokens":
                _conversation.SetTokenBudget(bg.Value <= 0 ? null : bg.Value);
                break;
            case "tool_calls":
                _conversation.SetMaxToolCalls((int)Math.Clamp(bg.Value, 0, int.MaxValue));
                break;
            case "wall_ms":
                _conversation.SetWallBudget(bg.Value <= 0 ? null : bg.Value);
                break;
            default:
                _warnings.Add($"budget key '{bg.Key}' unknown (tokens | tool_calls | wall_ms) — ignored");
                break;
        }
    }

    private void SwapClient()
    {
        _clientStale = false;
        var client = _clientFactory(Provider, Model);
        if (client is null)
        {
            // Hard-fail rather than warn: a program naming a provider is asserting a
            // dependency, and keeping the previous client live answers the question with
            // the wrong thing — silently, at exit 0, with a transcript that cannot be
            // told from a working one. The program path reports it and
            // exits 1.
            // bugs/Failed_Provider_Directive_Silently_Substitutes.md
            throw new ProviderUnavailableException(
                $"could not build a client for provider '{Provider ?? "(default)"}' model '{Model ?? "(default)"}'. " +
                "The run is aborted rather than answered by the previously selected provider.");
        }
        _conversation.SwitchProvider(client, Provider ?? _conversation.GetCurrentProvider(), _settingsFor?.Invoke(Provider));
    }
}
