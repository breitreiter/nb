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
    // Provider label (null = active) -> that entry's configured Temperature, for a provider switch and the oracle's side call.
    private readonly Func<string?, float?>? _temperatureFor;
    private readonly Func<string?, int>? _maxOutputTokensFor;
    private readonly Func<string?, float?>? _presencePenaltyFor;
    private bool _harnessNamed;
    // A provider/model directive since the last client build. The client is built at the
    // next run, not at the directive: `provider X` + `model Y` must mean X on Y whichever
    // line comes first, and building at `provider` would use a model not yet named (#3).
    private bool _clientStale;

    public string? Provider { get; private set; }
    public string? Model { get; private set; }

    /// <summary>The harness in effect. Always nb's own surface; kept for the trailer and <c>--resolve</c>.</summary>
    public string Harness { get; private set; } = HarnessRegistry.Default;

    /// <summary>
    /// The answer sheet an <c>oracle</c> directive attached, or null when the program
    /// declared none (plans/oracle-resolver.md). With one attached, every run that ends
    /// <c>ok</c> is judged by <see cref="OracleResolver"/> and continues on a hit.
    /// </summary>
    public string? Oracle { get; private set; }

    /// <summary>How many times the oracle resolved a halt and continued the run.</summary>
    public int OracleTurnsUsed { get; private set; }

    /// <summary>The oracle's last raw verdict, or null if it was never consulted. Mirrors <c>oracle_verdict</c> on the trailer.</summary>
    public string? OracleVerdict { get; private set; }

    private AnswerSheet? _sheet;
    // The entry ids the oracle has given in full, which the sheet's `after:` and `once` rules read.
    private readonly HashSet<string> _said = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The config entry the oracle's side call goes to, or null for the subject's own client.</summary>
    public string? OracleProvider { get; private set; }

    // Built at the first resolution, not at the directive: a program that names an oracle
    // provider and never asks should run like one that doesn't.
    private IChatClient? _oracleClient;

    /// <summary>
    /// How many times the oracle may resolve a halt and continue the run before the run
    /// ends with <see cref="ExitReasons.OracleBudget"/>. Modest by default rather than
    /// unlimited: vague resolution → re-ask → vague resolution is the obvious infinite.
    /// Set by <c>budget oracle_turns &lt;n&gt;</c>, n positive like every other budget.
    /// </summary>
    public long OracleTurns { get; private set; } = DefaultOracleTurns;

    private const long DefaultOracleTurns = 8;

    /// <param name="defaultHarness">
    /// The harness config names for a program that names none by its first <c>run</c>,
    /// given the provider label in effect (null = the active one). Null means nb; a
    /// retired or unknown name is refused before any model call.
    /// </param>
    public ProgramEvaluator(ConversationManager conversation, Func<string?, string?, IChatClient?> clientFactory, IList<string>? warnings = null,
        Func<string?, string?>? defaultHarness = null, Func<string?, float?>? temperatureFor = null,
        Func<string?, int>? maxOutputTokensFor = null, Func<string?, float?>? presencePenaltyFor = null)
    {
        _presencePenaltyFor = presencePenaltyFor;
        _temperatureFor = temperatureFor;
        _maxOutputTokensFor = maxOutputTokensFor;
        _conversation = conversation;
        _clientFactory = clientFactory;
        _warnings = warnings ?? new List<string>();
        _defaultHarness = defaultHarness;
    }

    public async Task EvaluateAsync(IReadOnlyList<TranscriptEvent> program, CancellationToken cancellationToken = default)
    {
        foreach (var ev in program)
        {
            // A cancelled program stops where it is: no later run starts, or adds its prompt.
            if (cancellationToken.IsCancellationRequested)
            {
                _conversation.SetOutcome(ExitReasons.Cancelled);
                break;
            }
            await EvaluateEventAsync(ev, cancellationToken);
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
            case OracleEvent o:
                if (o.Provider is not null)
                {
                    OracleProvider = o.Provider;
                    _oracleClient = null;
                }
                if (o.Sheet is not null)
                {
                    Oracle = o.Sheet;
                    _sheet = AnswerSheet.Parse(o.Sheet);
                    _said.Clear();
                    foreach (var warning in _sheet.Warnings) _warnings.Add(warning);
                    if (_sheet.Entries.Count == 0)
                        _warnings.Add("oracle: the answer sheet has no headed entries — nothing can be selected, so every ask will be a miss");
                    _conversation.SetOracleAvailable(true);
                }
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
    /// may carry images. Buffered turns flush first, and an oracle judges the result.
    /// </summary>
    public async Task PromptAsync(ChatMessage? prompt, CancellationToken cancellationToken = default)
    {
        EnsureHarnessNamed();
        if (_clientStale) SwapClient();
        FlushTurns();
        _conversation.SetToolSurface(ToolSurface.Fold(_surfaceDirectives, ConversationManager.NativeToolNames));
        await _conversation.RunAsync(prompt, cancellationToken);
        await ResolveWithOracleAsync(cancellationToken);
    }

    // The oracle loop (plans/oracle-resolver.md, "Continuation rule"). After a run ends ok:
    // ask the oracle whether the model was clearly waiting on the user for something the
    // sheet covers. Continue ONLY on a confident hit; everything else ends the run. So a
    // false positive costs nothing — the run ends as it would have without an oracle —
    // and a false negative needs the oracle to miss a clear question that has an entry.
    //
    // A run that ends any other way (budget, error, denial) is not judged: it did not
    // halt on the user, and the reason it did halt is the more important one to keep.
    private async Task ResolveWithOracleAsync(CancellationToken cancellationToken)
    {
        if (_sheet is null) return;

        while (_conversation.LastOutcome == ExitReasons.Ok)
        {
            var last = _conversation.LastAssistantText;
            if (last.Length == 0) return;

            var options = OracleResolver.Options(_temperatureFor?.Invoke(OracleProvider ?? Provider));
            ChatResponse reply;
            // The judge sees only the entries whose reveal rules hold for this message.
            var sheet = _sheet.Visible(last, _said);
            try { reply = await _conversation.SideCallAsync(OracleResolver.BuildPrompt(sheet, last), options, cancellationToken, OracleClient()); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _conversation.SetOutcome(ExitReasons.Cancelled);
                return;
            }
            var verdict = OracleResolver.ParseVerdict(reply, sheet, _warnings);
            OracleVerdict = verdict.Raw;

            switch (verdict.Kind)
            {
                case OracleVerdictKind.Done:
                    return;
                case OracleVerdictKind.Miss:
                    // The unanswered question is already in the transcript as the last
                    // assistant_text — never paper over the ask. Only the label changes.
                    _warnings.Add("oracle: the model asked for something the answer sheet does not cover — the run ended as oracle_miss");
                    _conversation.SetOutcome(ExitReasons.OracleMiss);
                    return;
            }

            var answer = sheet.Reply(verdict.Keys);
            if (answer.Keys.Count == 0 && answer.Hinted.Count == 0)
            {
                _warnings.Add($"oracle: the model's ask selected {verdict.Keys.Count} entries, over the sheet's limit of {sheet.Limit}, and none of them has a brief — the run ended as oracle_miss");
                _conversation.SetOutcome(ExitReasons.OracleMiss);
                return;
            }

            if (OracleTurnsUsed >= OracleTurns)
            {
                _warnings.Add($"oracle: {OracleTurns} resolutions spent and the model asked again — the run ended as oracle_budget");
                _conversation.SetOutcome(ExitReasons.OracleBudget);
                return;
            }

            OracleTurnsUsed++;
            _said.UnionWith(answer.Keys);
            _conversation.AppendOracleAnswer(answer.Text, answer.Keys, verdict.Raw, answer.Hinted);
            await _conversation.RunAsync((ChatMessage?)null, cancellationToken);
        }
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
            case "oracle_turns":
                // Positive, like every other budget key — Program.cs rejects <= 0 for all
                // of them before the evaluator sees it. (Whether `oracle_turns 0` should
                // become a legal way to detect asks without servicing them is a real
                // question, but it is not this step's; it would need its own exit-reason
                // story rather than a quiet exception to a uniform rule.)
                OracleTurns = bg.Value;
                break;
            default:
                _warnings.Add($"budget key '{bg.Key}' unknown (tokens | tool_calls | wall_ms | oracle_turns) — ignored");
                break;
        }
    }

    // The judge's client: the named entry's, built once and hard-failing like SwapClient
    // does — a program naming an oracle provider is asserting a dependency, and judging
    // on the subject instead would answer with the wrong thing at exit 0.
    private IChatClient? OracleClient()
    {
        if (OracleProvider is null) return null;
        return _oracleClient ??= _clientFactory(OracleProvider, null)
            ?? throw new ProviderUnavailableException(
                $"could not build a client for oracle provider '{OracleProvider}'. The run is aborted rather than judged by the subject's provider.");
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
            // told from a working one. The REPL catches this and stays alive; the
            // program path reports it and exits 1.
            // bugs/Failed_Provider_Directive_Silently_Substitutes.md
            throw new ProviderUnavailableException(
                $"could not build a client for provider '{Provider ?? "(default)"}' model '{Model ?? "(default)"}'. " +
                "The run is aborted rather than answered by the previously selected provider.");
        }
        // The output cap and sampling settings are the entry's, so they follow the switch.
        _conversation.SwitchProvider(client, Provider ?? _conversation.GetCurrentProvider(),
            maxOutputTokens: _maxOutputTokensFor?.Invoke(Provider),
            temperature: _temperatureFor?.Invoke(Provider),
            presencePenalty: _presencePenaltyFor?.Invoke(Provider));
    }
}
