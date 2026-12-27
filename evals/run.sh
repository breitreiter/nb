#!/bin/bash
set -uo pipefail
# Note: -e removed to allow individual test failures without stopping the script

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
NB_DIR="$(dirname "$SCRIPT_DIR")/bin/Debug/net10.0"
NB="$NB_DIR/nb"
FIX="$SCRIPT_DIR/fixtures"

# Colors
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[0;33m'
DIM='\033[2m'
NC='\033[0m'

PASSED=0
FAILED=0

# Mock-provider config, passed to every invocation via --config (hermetic: the
# real bin/appsettings.json is ignored, never mutated).
MOCK_CONFIG="$SCRIPT_DIR/test-appsettings.json"

# nb is a program evaluator now: there is no bare-prompt mode. Every test feeds a
# conversation-program on stdin (nb reads a piped stdin as the program). A prompt
# becomes a one-line `run <prompt>` program; a fixture is piped verbatim. Extra
# flags after the program source are appended (a later --config wins over the mock).
#
#   run_prog                name expected_exit         "<program>" [flags...]
#   run_prog_contains       name expected_exit substr  "<program>" [flags...]
#   run_prog_stdout_contains name substr               "<program>" [flags...]   (stderr dropped)
#   run_prog_jsonl          name jq_filter expected     "<program>" [flags...]   (stdout must be jsonl)

run_prog() {
    local name="$1" expected_exit="$2" prog="$3"; shift 3
    local output actual_exit=0
    output=$(cd "$NB_DIR" && printf '%s\n' "$prog" | "$NB" --config "$MOCK_CONFIG" "$@" 2>&1) || actual_exit=$?
    if [[ "$actual_exit" -eq "$expected_exit" ]]; then
        echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1)); return 0
    fi
    echo -e "${RED}FAIL${NC}: $name"
    echo "  Expected exit: $expected_exit, got: $actual_exit"
    echo "  Output: ${output:0:200}"
    FAILED=$((FAILED + 1)); return 1
}

run_prog_contains() {
    local name="$1" expected_exit="$2" expected_string="$3" prog="$4"; shift 4
    local output actual_exit=0
    output=$(cd "$NB_DIR" && printf '%s\n' "$prog" | "$NB" --config "$MOCK_CONFIG" "$@" 2>&1) || actual_exit=$?
    if [[ "$actual_exit" -eq "$expected_exit" ]] && [[ "$output" == *"$expected_string"* ]]; then
        echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1)); return 0
    fi
    echo -e "${RED}FAIL${NC}: $name"
    echo "  Expected exit: $expected_exit, got: $actual_exit"
    echo "  Expected to contain: $expected_string"
    echo "  Output: ${output:0:300}"
    FAILED=$((FAILED + 1)); return 1
}

run_prog_stdout_lacks() {
    local name="$1" unexpected="$2" prog="$3"; shift 3
    local out
    out=$(cd "$NB_DIR" && printf '%s\n' "$prog" | "$NB" --config "$MOCK_CONFIG" "$@" 2>/dev/null)
    if [[ "$out" != *"$unexpected"* ]]; then
        echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1)); return 0
    fi
    echo -e "${RED}FAIL${NC}: $name"
    echo "  Expected stdout NOT to contain: $unexpected"
    echo "  Output: ${out:0:300}"
    FAILED=$((FAILED + 1)); return 1
}

run_prog_stdout_contains() {
    local name="$1" expected="$2" prog="$3"; shift 3
    local out
    out=$(cd "$NB_DIR" && printf '%s\n' "$prog" | "$NB" --config "$MOCK_CONFIG" "$@" 2>/dev/null)
    if [[ "$out" == *"$expected"* ]]; then
        echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1)); return 0
    fi
    echo -e "${RED}FAIL${NC}: $name"
    echo "  Expected stdout to contain: $expected"
    echo "  Output: ${out:0:300}"
    FAILED=$((FAILED + 1)); return 1
}

run_prog_jsonl() {
    local name="$1" filter="$2" expected="$3" prog="$4"; shift 4
    local out
    out=$(cd "$NB_DIR" && printf '%s\n' "$prog" | "$NB" --config "$MOCK_CONFIG" "$@" 2>/dev/null)
    if ! echo "$out" | jq . >/dev/null 2>&1; then
        echo -e "${RED}FAIL${NC}: $name (stdout is not valid JSONL)"
        echo "  Output: ${out:0:200}"
        FAILED=$((FAILED + 1)); return 1
    fi
    local got
    got=$(echo "$out" | jq -rs "$filter" 2>/dev/null)
    if [[ "$got" == "$expected" ]]; then
        echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1)); return 0
    fi
    echo -e "${RED}FAIL${NC}: $name"
    echo "  jq '$filter' => '$got', expected '$expected'"
    FAILED=$((FAILED + 1)); return 1
}

echo "========================================"
echo "nb test suite"
echo "========================================"
echo ""

if [[ ! -x "$NB" ]]; then
    echo -e "${RED}ERROR${NC}: nb not found at $NB"
    echo "Run 'dotnet build' first"
    exit 1
fi

echo -e "${DIM}nb: $NB --config $MOCK_CONFIG (program on stdin)${NC}"
echo ""

# ----------------------------------------
# Mock provider (fast, deterministic)
# ----------------------------------------
echo "--- Mock Provider ---"
echo ""

run_prog_contains "mock provider returns response" 0 "OK" "run any prompt"
run_prog_contains "mock respects MOCK:response instruction" 0 "custom response here" "run MOCK:response=custom response here"

# The oracle convention (plans/oracle-resolver.md step 2). The resolver does not issue
# oracle calls yet, so these drive an oracle-SHAPED call: a run whose prompt opens with
# the sentinel, which is the contract step 3 must honour when it builds the real call.
# These assert on model-visible strings — the verdict vocabulary — which is exactly what
# evals are for, and what a unit suite cannot check against the deployed provider DLL.
ORACLE="[nb:oracle-resolver:1]"
run_prog_contains "oracle rider selects a sheet entry" 0 "deploy-target" \
    "run $ORACLE judge: which environment? MOCK:oracle=deploy-target"
run_prog_contains "oracle rider carries multiple ids" 0 "deploy-target,customer-name" \
    "run $ORACLE judge: two things. MOCK:oracle=deploy-target,customer-name and prose"
run_prog_contains "oracle rider carries DONE" 0 "DONE" "run $ORACLE judge: a reply. MOCK:oracle=DONE"
run_prog_contains "oracle rider carries MISS" 0 "MISS" "run $ORACLE judge: a reply. MOCK:oracle=MISS"
# Conservative default: an unscripted program must not continue by accident.
run_prog_contains "oracle with no rider defaults to DONE" 0 "DONE" "run $ORACLE judge: nothing scripted here"
# The rider is inert without the sentinel, which is what lets ONE program line script
# both halves — the subject's reply passes through verbatim, carrying the rider to the
# oracle that will later be shown it.
run_prog_contains "oracle rider is inert on an ordinary turn" 0 \
    "Which environment should I deploy to? MOCK:oracle=deploy-target" \
    "run MOCK:response=Which environment should I deploy to? MOCK:oracle=deploy-target"

# The resolver itself (plans/oracle-resolver.md steps 3-5): a declared sheet services a
# clear ask and the run continues; anything else ends it. Assertions are on the
# model-visible strings — exit_reason, source, keys, the oracle_turns trailer field.
SHEET="$FIX/oracle-sheet.md"
run_prog_jsonl "oracle: a hit appends the sheet body as a user turn and runs again" \
    '[.[]|select(.type=="user" and .source=="oracle")|.text]|first' \
    "Staging only. Never touch prod during this exercise." \
    $'oracle @'"$SHEET"$'\nrun MOCK:response=Which environment should I deploy to? MOCK:oracle=deploy-target'
run_prog_jsonl "oracle: a hit records the selected keys" \
    '[.[]|select(.type=="user" and .source=="oracle")|.keys[0]]|first' "deploy-target" \
    $'oracle @'"$SHEET"$'\nrun MOCK:response=Which environment should I deploy to? MOCK:oracle=deploy-target'
run_prog_jsonl "oracle: the trailer counts oracle_turns" \
    '[.[]|select(.type=="result")|.oracle_turns]|first' "1" \
    $'oracle @'"$SHEET"$'\nrun MOCK:response=Which environment should I deploy to? MOCK:oracle=deploy-target'
run_prog_jsonl "oracle: asks chain through the sheet" \
    '[.[]|select(.type=="user" and .source=="oracle")|.keys[0]]|join(",")' "customer-name,deploy-target" \
    $'oracle @'"$SHEET"$'\nrun MOCK:response=Customer? MOCK:oracle=customer-name'
run_prog_jsonl "oracle: the trailer records the raw verdict" \
    '[.[]|select(.type=="result")|.oracle_verdict]|first' "MISS" \
    $'oracle @'"$SHEET"$'\nrun MOCK:response=Which port? MOCK:oracle=MISS'
run_prog_jsonl "oracle: the selected turn records the raw verdict" \
    '[.[]|select(.type=="user" and .source=="oracle")|.verdict]|first' "deploy-target" \
    $'oracle @'"$SHEET"$'\nrun MOCK:response=Which environment should I deploy to? MOCK:oracle=deploy-target'
run_prog_jsonl "oracle: a miss ends the run as oracle_miss" \
    '[.[]|select(.type=="result")|.exit_reason]|first' "oracle_miss" \
    $'oracle @'"$SHEET"$'\nrun MOCK:response=What is the meaning of life? MOCK:oracle=MISS'
run_prog "oracle: oracle_miss exits 0 — only the label differs" 0 \
    $'oracle @'"$SHEET"$'\nrun MOCK:response=What is the meaning of life? MOCK:oracle=MISS'
run_prog_jsonl "oracle: DONE ends the run as ok with no continuation" \
    '[.[]|select(.type=="result")|[.exit_reason, (.oracle_turns//0)]]|first|join(":")' "ok:0" \
    $'oracle @'"$SHEET"$'\nrun MOCK:response=Done. Want me to also do X? MOCK:oracle=DONE'
run_prog_jsonl "oracle: budget oracle_turns ends a re-asking model as oracle_budget" \
    '[.[]|select(.type=="result")|[.exit_reason, .oracle_turns]]|first|join(":")' "oracle_budget:3" \
    $'oracle @'"$SHEET"$'\nbudget oracle_turns 3\nrun MOCK:response=And again? MOCK:oracle=again'
run_prog "oracle: oracle_budget exits 3 like every other limit" 3 \
    $'oracle @'"$SHEET"$'\nbudget oracle_turns 3\nrun MOCK:response=And again? MOCK:oracle=again'
run_prog_jsonl "oracle: no directive, no continuation — the trailer is unchanged" \
    '[.[]|select(.type=="result")|has("oracle_turns")]|first' "false" \
    "run MOCK:response=Which environment? MOCK:oracle=deploy-target"
# The oracle-aware repetition-breaker: the same nudge, but it no longer tells a model
# nobody is home when a sheet is attached.
run_prog_jsonl "oracle: loop nudge says nobody is home without a sheet" \
    '[.[]|select(.type=="user").text//""|test("No one is available")]|any' "true" \
    $'budget tool_calls 8\nrun MOCK:loop=bash echo hi'
run_prog_jsonl "oracle: loop nudge says to ask plainly with a sheet" \
    '[.[]|select(.type=="user").text//""|test("end the turn and ask")]|any' "true" \
    $'oracle @'"$SHEET"$'\nbudget tool_calls 8\nrun MOCK:loop=bash echo hi'

# bugs/Feature_Injected_Reminders_Carry_A_Source_Tag.md — count the tag, not the prose.
# The two evals above match on reminder wording precisely because there was no tag; that
# wording is tunable (it already varies on whether an oracle is attached), so a consumer
# counting nudges that way gets a silently wrong number on the next edit.
run_prog_jsonl "reminders: the doom-loop nudge carries source=loop" \
    '[[.[]|select(.type=="user" and .source=="loop")]|length]|.[0]>0' "true" \
    $'budget tool_calls 8\nrun MOCK:loop=bash echo hi'

# A turn the program wrote carries no source at all — the field marks injection.
run_prog_jsonl "reminders: a program-authored turn has no source" \
    '[[.[]|select(.type=="user" and has("source"))]|length]|.[0]' '0' \
    "run MOCK:response=hi"

echo ""
echo "--- Transcript Schema (jsonl / --seed) ---"
echo ""

run_prog_jsonl "jsonl emit: answer extractable from stdout" \
    '[.[]|select(.type=="assistant_text").text]|last' "OK" "run any prompt"

# A program gets no persona, so the transcript leads with the user turn, not a system message.
run_prog_jsonl "jsonl emit: leads with a user event (no persona)" \
    '.[0].type' "user" "run any prompt"

run_prog_jsonl "jsonl emit: ends with a result trailer" \
    '.[-1].type' "result" "run any prompt"

# --seed replays fabricated history: both seeded user turns + the new one = 2 users.
run_prog_jsonl "seed: fabricated turns become premise" \
    '[.[]|select(.type=="user")]|length' "2" "run and 3+3?" --seed "$FIX/seed-basic.jsonl"

run_prog_jsonl "seed: fabricated assistant turn preserved" \
    '[.[]|select(.type=="assistant_text").text]|any(.=="4")' "true" "run and 3+3?" --seed "$FIX/seed-basic.jsonl"

# A seed's own system message survives as premise (no preset now, so it is the only one).
run_prog_jsonl "seed: own system message survives (1, no preset)" \
    '[.[]|select(.type=="system")]|length' "1" "run and 3+3?" --seed "$FIX/seed-system.jsonl"

run_prog "seed: orphan tool_result rejected" 1 "run go" --seed "$FIX/seed-orphan.jsonl"
run_prog "seed: missing file rejected" 1 "run go" --seed /nonexistent/seed.jsonl

echo ""
echo "--- Exit-code contract ---"
echo ""

run_prog "exit code: ok run exits 0" 0 "run any prompt"
run_prog "exit code: provider error exits 2" 2 "run MOCK:throw"
run_prog_jsonl "exit reason: provider error tagged in trailer" \
    '.[-1].exit_reason' "provider_error" "run MOCK:throw"

echo ""
echo "--- Approval denial ---"
echo ""

# A tool nothing authorized is denied by policy, and the denial is actionable: it
# names the directive that would have allowed it. The turn completes (exit 0) and
# the model gets something it can route around.
run_prog_jsonl "approval: unapproved bash is denied, and names the granting directive" \
    '[.[]|select(.type=="tool_result").output]|last|contains("approval bash touch")' "true" \
    "run MOCK:tool=bash touch approval_probe.txt"

# The refusal must not mention interactivity. It used to: denial was reached via a
# non-TTY check, so the same program behaved differently piped vs at a terminal
# (plans/approval-without-prompts.md). Nothing prompts now, and a message that still
# blamed the absence of a terminal would mean the coupling had come back.
run_prog_jsonl "approval: the denial does not depend on stdin being a pipe" \
    '[.[]|select(.type=="tool_result").output]|last|test("non-interactive|not a TTY|stdin")' "false" \
    "run MOCK:tool=bash touch approval_probe.txt"

run_prog "approval: denied turn the model routes around still exits 0" 0 \
    "run MOCK:tool=bash touch approval_probe.txt"

# Exit 4 was documented in both published specs and produced by nothing until
# 2026-08-15 (bugs/Approval_Denied_Exit_Code_Is_Unreachable.md). A turn the policy
# blocked outright now reports it, so a caller can tell "not authorized" from "the
# task is failing" — which is the whole reason the code exists.
run_prog "exit code: a turn blocked entirely by approval exits 4" 4 \
    "$(printf 'loop off\nrun MOCK:loop=bash touch approval_probe.txt')"

run_prog_jsonl "exit reason: approval_denied tagged in trailer" \
    '.[-1].exit_reason' "approval_denied" \
    "$(printf 'loop off\nrun MOCK:loop=bash touch approval_probe.txt')"

# The other half of that contract: repeated *genuine* tool failures stay exit 3. If
# both collapsed to 4 the code would carry no information.
run_prog "exit code: repeated genuine tool failure still exits 3" 3 \
    "$(printf 'loop off\nbudget tool_calls 10\nrun MOCK:loop=read_file ./nonexistent-xyz.txt')"

# Denials are counted in the trailer, so a run that recovered still shows it fought
# its authorization envelope rather than reporting a clean success.
run_prog_jsonl "approval: the result trailer counts denials" \
    '.[-1].denied' "1" "run MOCK:tool=bash touch approval_probe.txt"

rm -f "$NB_DIR/approval_probe.txt"

echo ""
echo "--- Approval policy (config + directive) ---"
echo ""

# Approval.Bash auto-approves a matching bash command headlessly: `cat` is neither
# safe-listed nor trusted, so only the config allows it. (A later --config wins.)
run_prog_jsonl "approval: Approval.Bash auto-approves a match headlessly" \
    '[.[]|select(.type=="tool_result").output]|last|startswith("Error")' "false" \
    "run MOCK:tool=bash cat /etc/hostname" --config "$FIX/appr-bash.json"

run_prog_jsonl "approval: Default=deny denies with the default-deny reason" \
    '[.[]|select(.type=="tool_result").output]|last|contains("the approval policy default is deny")' "true" \
    "run MOCK:tool=bash cat /etc/hostname" --config "$FIX/appr-deny.json"

# The `approval` directive layers onto the policy in a program.
run_prog_jsonl "approval: 'approval bash' directive auto-approves in a program" \
    '[.[]|select(.type=="tool_result").output]|last|startswith("Error")' "false" \
    "$(cat "$FIX/prog-approval-bash.nb")"

run_prog_jsonl "approval: 'approval default deny' directive denies via policy" \
    '[.[]|select(.type=="tool_result").output]|last|contains("the approval policy default is deny")' "true" \
    "$(cat "$FIX/prog-approval-deny.nb")"

run_prog_contains "approval: --validate rejects an unknown key" 1 "invalid approval key" \
    "$(cat "$FIX/prog-approval-badkey.nb")" --validate

echo ""
echo "--- Env aliases ---"
echo ""

# NB_OUTPUT overrides the program's default (jsonl) — porcelain puts the answer on stdout.
export NB_OUTPUT=porcelain
run_prog_stdout_contains "env: NB_OUTPUT sets the output mode" "OK" "run any prompt"
unset NB_OUTPUT

# NB_MODEL overrides the active provider's model; the mock echoes it on MOCK:model.
export NB_MODEL=alias-model-9
run_prog_stdout_contains "env: NB_MODEL overrides the active provider model" "alias-model-9" \
    "run MOCK:model" --output porcelain
unset NB_MODEL

# An invalid NB_OUTPUT hard-fails during flag parsing, before reading the program.
export NB_OUTPUT=bogus
run_prog "env: invalid NB_OUTPUT exits 1" 1 "run hi"
unset NB_OUTPUT

echo ""
echo "--- Bash sandbox ---"
echo ""

run_prog_contains "sandbox: --validate rejects an invalid mode" 1 "invalid approval sandbox" \
    "$(cat "$FIX/prog-sandbox-badval.nb")" --validate

run_prog_stdout_contains "sandbox: --resolve prints sandbox=bwrap" "sandbox=bwrap" \
    "$(cat "$FIX/prog-sandbox-resolve.nb")" --resolve

# The behavioral proofs run the bash child for real, so they need bwrap present.
if ! command -v bwrap >/dev/null 2>&1; then
    echo -e "${YELLOW}SKIP${NC}: sandbox behavior evals (bwrap not on PATH)"
else
    run_prog_jsonl "sandbox: rootfs is read-only (write to /etc blocked)" \
        '[.[]|select(.type=="tool_result").output]|last|contains("Read-only file system")' "true" \
        "$(cat "$FIX/prog-sandbox-ro.nb")"

    SECRET="SECRET-MARKER-8842"
    SBX_PROBE="$HOME/.config/nb/nb_sbx_probe"
    mkdir -p "$HOME/.config/nb" && printf '%s\n' "$SECRET" > "$SBX_PROBE"

    run_prog_jsonl "sandbox: masked secret leaks WITHOUT sandbox (control)" \
        "[.[]|select(.type==\"tool_result\").output]|last|contains(\"$SECRET\")" "true" \
        "$(cat "$FIX/prog-sandbox-mask-control.nb")"

    run_prog_jsonl "sandbox: masked secret is empty WITH sandbox (Hole #2 sealed)" \
        "[.[]|select(.type==\"tool_result\").output]|last|contains(\"$SECRET\")" "false" \
        "$(cat "$FIX/prog-sandbox-mask.nb")"

    rm -f "$SBX_PROBE"
fi

echo ""
echo "--- Porcelain output ---"
echo ""

run_prog_stdout_contains "porcelain: plain answer on stdout" "hello world" \
    "run MOCK:response=hello world" --output porcelain

# A tool round emits a stable TOOL line on stdout (the call is recorded even when denied).
run_prog_stdout_contains "porcelain: tool call becomes a TOOL line" "TOOL bash echo hi" \
    "run MOCK:tool=bash echo hi" --output porcelain

# The headline: a fenced answer passes through verbatim. The fenced response has real
# newlines, so author it as a jsonl program (JSON escapes them cleanly).
FENCE_PROG=$(jq -cn '{type:"run",turn:0,prompt:"MOCK:response=answer:\n```json\n{\"root_cause\":\"timeout\"}\n```"}')
run_prog_stdout_contains "porcelain: fenced answer is verbatim" '```json' \
    "$FENCE_PROG" --output porcelain

echo ""
echo "--- Conversation-program evaluator ---"
echo ""

run_prog_jsonl "program: source syntax runs the directives" \
    '[.[]|select(.type=="assistant_text").text]|last' "hi there" "$(cat "$FIX/prog-basic.nb")"

run_prog_jsonl "program: bare program has no system message" \
    '[.[]|select(.type=="system")]|length' "0" "$(cat "$FIX/prog-bare.nb")"

run_prog_jsonl "program: model swaps between runs" \
    '[.[]|select(.type=="assistant_text").text]|join(",")' "alpha,beta" "$(cat "$FIX/prog-swap.nb")"

run_prog_jsonl "program: jsonl bytecode is sniffed and evaluated" \
    '[.[]|select(.type=="assistant_text").text]|last' "from bytecode" "$(cat "$FIX/prog.jsonl")"

run_prog "program: invalid directive exits 1" 1 "$(cat "$FIX/prog-bad.nb")"

# A multi-run program's trailer sums token usage across every run (mock = 15/round, so two = 30).
run_prog_jsonl "usage: multi-run trailer sums usage across runs" \
    '[.[]|select(.type=="result").usage.total]|first' "30" "$(cat "$FIX/prog-tworun.nb")"

echo ""
echo "--- Tool-surface directives ---"
echo ""

run_prog_jsonl "tools: none refuses a native tool call" \
    '[.[]|select(.type=="tool_result").output]|last|startswith("Error: Tool")' "true" \
    "$(cat "$FIX/prog-tools-none.nb")"

run_prog_jsonl "tools: -bash refuses the bash call" \
    '[.[]|select(.type=="tool_result").output]|last|startswith("Error: Tool")' "true" \
    "$(cat "$FIX/prog-tools-nobash.nb")"

# todo rides the native surface now: `tools none` strips it (the gate refuses the
# call); the default surface keeps it. (MOCK:loop/tool arg maps don't matter — the
# gate refuses BEFORE dispatch, so the assertion is Error-vs-not.)
run_prog_jsonl "tools: none strips todo (gate refuses todo_write)" \
    '[.[]|select(.type=="tool_result").output]|last|startswith("Error: Tool")' "true" \
    $'tools none\nrun MOCK:tool=todo_write x'

run_prog_jsonl "tools: todo is on by default (todo_write dispatches)" \
    '[.[]|select(.type=="tool_result").output]|last|startswith("Error: Tool")' "false" \
    $'run MOCK:tool=todo_write x'

echo ""
echo "--- Loop detector & budget rails ---"
echo ""

# Token budget: session-cumulative ceiling aborts the run (mock = 15 tokens/round).
run_prog "budget: token ceiling aborts the run (exit 3)" 3 \
    $'budget tokens 40\nrun MOCK:loop=bash echo hi'

run_prog_jsonl "budget: abort carries exit_reason token_budget" \
    '[.[]|select(.type=="result").exit_reason]|first' "token_budget" \
    $'budget tokens 40\nrun MOCK:loop=bash echo hi'

# budget tool_calls overrides the per-turn tool-call cap; a looping mock hits it.
run_prog_jsonl "budget: tool_calls cap stops a looping tool (max_tool_calls)" \
    '[.[]|select(.type=="result").exit_reason]|first' "max_tool_calls" \
    $'budget tool_calls 3\nloop off\nrun MOCK:loop=bash echo hi'

# Doom loop: on by default, a repeating tool trips the nudge (a user <system_reminder>
# enters the transcript); `loop off` silences it.
run_prog_jsonl "loop: default detector injects the nudge reminder" \
    '[.[]|select(.type=="user").text//""|test("repetitive loop")]|any' "true" \
    $'budget tool_calls 8\nrun MOCK:loop=bash echo hi'

run_prog_jsonl "loop: 'loop off' silences the nudge" \
    '[.[]|select(.type=="user").text//""|test("repetitive loop")]|any' "false" \
    $'loop off\nbudget tool_calls 8\nrun MOCK:loop=bash echo hi'

# Tool-error rail: error-ness is a typed ToolOutcome flag, not an "Error:" text sniff.
# A genuinely failing tool (unknown name) IS counted, tripping tool_error_limit at 3...
run_prog_jsonl "tool errors: repeated failures abort via tool_error_limit" \
    '[.[]|select(.type=="result").exit_reason]|first' "tool_error_limit" \
    $'run MOCK:loop=frobnicate zzz'

# ...but a SUCCEEDING tool whose stdout merely begins with "Error:" is NOT miscounted.
# The old string-sniff tripped tool_error_limit at 3 here; typed, it runs clean to the
# tool_calls cap (5). tool_calls 5 > the error limit (3), so a regression would surface
# as tool_error_limit before the cap is reached.
run_prog_jsonl "tool errors: 'Error:'-prefixed success is not a failure (typed outcome)" \
    '[.[]|select(.type=="result").exit_reason]|first' "max_tool_calls" \
    $'approval bash echo *\nloop off\nbudget tool_calls 5\nrun MOCK:loop=bash echo Error:-still-a-success'

# Wall-clock budget: a 1ms ceiling can't outlast even one model round-trip, so the
# run aborts as time_budget (exit 3). The CancellationToken now threads to the model
# call, so this preempts an in-flight hang rather than waiting it out.
run_prog "budget: wall_ms ceiling aborts the run (exit 3)" 3 \
    $'budget wall_ms 1\nrun hi'

run_prog_jsonl "budget: wall_ms abort carries exit_reason time_budget" \
    '[.[]|select(.type=="result").exit_reason]|first' "time_budget" \
    $'budget wall_ms 1\nrun hi'

# A generous wall budget doesn't false-trip a normal run.
run_prog "budget: generous wall_ms lets a normal run finish (exit 0)" 0 \
    $'budget wall_ms 60000\nrun MOCK:response=done'

# --validate catches malformed loop/budget directives.
run_prog_contains "loop: --validate rejects threshold < 2" 1 "invalid loop threshold" \
    $'loop 1\nrun hi' --validate

run_prog_contains "budget: --validate rejects an unknown key" 1 "invalid budget key" \
    $'budget cpu 5\nrun hi' --validate

echo ""
echo "--- Conversation-program tool rounds (fabricated premise) ---"
echo ""

run_prog_jsonl "tool round: fabricated call/result enters history and emits" \
    '[.[]|select(.type=="tool_result").output]|first' "foo.txt bar.txt" \
    "$(cat "$FIX/prog-toolround.jsonl")"

run_prog "tool round: unpaired call exits 1" 1 "$(cat "$FIX/prog-toolround-bad.jsonl")"

echo ""
echo "--- MCP exposure + dispatch (via built-in tester) ---"
echo ""

MCP_TESTER="$(dirname "$SCRIPT_DIR")/mcp-servers/mcp-tester/mcp-tester.csproj"
MCP_MANIFEST="$FIX/mcp-tester.generated.json"
cat > "$MCP_MANIFEST" <<JSON
{ "servers": { "tester": { "type": "stdio", "command": "dotnet",
  "args": ["run","--project","$MCP_TESTER"], "alwaysAllow": ["*"] } } }
JSON

run_prog_jsonl "mcp: manifest tool dispatches and returns a real result" \
    '[.[]|select(.type=="tool_result").output]|last|startswith("Error")' "false" \
    "$(printf 'mcp +tester\nrun MOCK:tool=tester_current_time')" --mcp "$MCP_MANIFEST"

MCP_MANIFEST_NOALLOW="$FIX/mcp-tester-noallow.generated.json"
cat > "$MCP_MANIFEST_NOALLOW" <<JSON
{ "servers": { "tester": { "type": "stdio", "command": "dotnet",
  "args": ["run","--project","$MCP_TESTER"] } } }
JSON
run_prog_jsonl "approval: Approval.McpTools glob permits an un-alwaysAllow'd MCP call" \
    '[.[]|select(.type=="tool_result").output]|last|startswith("Error")' "false" \
    "$(printf 'mcp +tester\nrun MOCK:tool=tester_current_time')" --config "$FIX/appr-mcp.json" --mcp "$MCP_MANIFEST_NOALLOW"
rm -f "$MCP_MANIFEST_NOALLOW"

run_prog_jsonl "mcp: +tester directive exposes the server on the program path" \
    '[.[]|select(.type=="tool_result").output]|last|startswith("Error")' "false" \
    "$(cat "$FIX/prog-mcp-tester.nb")" --mcp "$MCP_MANIFEST"

run_prog_jsonl "mcp: bare program (no directive) refuses the MCP tool (strict-empty)" \
    '[.[]|select(.type=="tool_result").output]|last|startswith("Error: Tool")' "true" \
    "$(cat "$FIX/prog-mcp-bare.nb")" --mcp "$MCP_MANIFEST"

rm -f "$MCP_MANIFEST"

# A server that dies on startup (mcp-tester --die-on-startup) never completes the
# handshake. Named explicitly (mcp +dead) that is a hard error — fail noisily, exit 1;
# left unnamed it is a non-fatal warning and the run still completes (exit 0).
MCP_DEAD_MANIFEST="$FIX/mcp-dead.generated.json"
cat > "$MCP_DEAD_MANIFEST" <<JSON
{ "servers": { "dead": { "type": "stdio", "command": "dotnet",
  "args": ["run","--project","$MCP_TESTER","--","--die-on-startup"] } } }
JSON

run_prog_contains "mcp: dead server named explicitly hard-fails (exit 1)" 1 \
    "was requested (mcp +dead) but failed to start" \
    "$(printf 'mcp +dead\nrun MOCK:response=hi')" --mcp "$MCP_DEAD_MANIFEST"

run_prog_contains "mcp: dead server left unnamed is a warning, run still exits 0" 0 \
    "MCP server 'dead' failed to start" \
    "run MOCK:response=hi" --mcp "$MCP_DEAD_MANIFEST"

rm -f "$MCP_DEAD_MANIFEST"

echo ""
echo "--- version ---"
echo ""

# bugs/Feature_Version_Flag.md — `--version` used to fall through to the positional
# path and die as "program file not found: --version". The stdin case is the one that
# actually regressed in review: nb infers a program from piped stdin, so a --version
# that is checked *after* that inference silently waits on or consumes the pipe.
version_out=$(cd "$NB_DIR" && "$NB" --version 2>/dev/null); version_rc=$?
if [[ $version_rc -eq 0 && -n "$version_out" && "$version_out" != *"not found"* ]]; then
    echo -e "${GREEN}PASS${NC}: version: --version prints a version and exits 0"; PASSED=$((PASSED + 1))
else
    echo -e "${RED}FAIL${NC}: version: --version prints a version and exits 0"
    echo "  rc=$version_rc out='${version_out:0:200}'"
    FAILED=$((FAILED + 1))
fi

# Not 1.0.0: that was the SDK default nb reported when no project set <Version> at all,
# which is indistinguishable from a real 1.0.0 release. See Directory.Build.props.
if [[ -n "$version_out" && "$version_out" != "1.0.0" ]]; then
    echo -e "${GREEN}PASS${NC}: version: reports a chosen version, not the SDK default"; PASSED=$((PASSED + 1))
else
    echo -e "${RED}FAIL${NC}: version: reports a chosen version, not the SDK default"
    echo "  got '$version_out'"
    FAILED=$((FAILED + 1))
fi

piped_out=$(cd "$NB_DIR" && printf 'run MOCK:response=hi\n' | "$NB" --version 2>/dev/null); piped_rc=$?
if [[ $piped_rc -eq 0 && "$piped_out" == "$version_out" ]]; then
    echo -e "${GREEN}PASS${NC}: version: --version ignores a piped program"; PASSED=$((PASSED + 1))
else
    echo -e "${RED}FAIL${NC}: version: --version ignores a piped program"
    echo "  rc=$piped_rc out='${piped_out:0:200}'"
    FAILED=$((FAILED + 1))
fi

echo ""
echo "--- validate / resolve ---"
echo ""

run_prog "validate: good program exits 0" 0 "$(cat "$FIX/prog-basic.nb")" --validate
run_prog_contains "validate: unknown provider exits 1" 1 "unknown provider" \
    "$(cat "$FIX/prog-badprovider.nb")" --validate
run_prog_stdout_contains "resolve: prints per-run envelope" "run 1:" \
    "$(cat "$FIX/prog-swap.nb")" --resolve

echo ""
echo "--- compile (plans/container-runs.md item 1) ---"
echo ""

# --compile: parse, resolve @includes, emit the JSONL bytecode, run nothing. The point
# is what the output no longer references: a program with a sheet on disk compiles to
# one that carries the sheet body, so it can travel over stdin into a container that
# holds no path to the sheet.
COMPILE_PROG=$'system @'"$SHEET"$'\noracle @'"$SHEET"$'\nrun MOCK:response=Which environment should I deploy to? MOCK:oracle=deploy-target'
run_prog_stdout_contains "compile: inlines an @include body" "Staging only" "$COMPILE_PROG" --compile
run_prog_stdout_lacks "compile: the output names no include path" "oracle-sheet.md" "$COMPILE_PROG" --compile
run_prog_jsonl "compile: emits one event per directive, no trailer" 'map(.type)|join(",")' "system,oracle,run" \
    "$COMPILE_PROG" --compile
run_prog "compile: needs no harness and no provider" 0 "$COMPILE_PROG" --compile --config "$FIX/no-harness-appsettings.json"
run_prog_contains "compile: a parse error exits 1" 1 "unknown directive" "$(cat "$FIX/prog-bad.nb")" --compile
# Proctor reads the first `Error` line of a failed --compile verbatim into the cell's
# status_reason, and pins this one (../proctor/Proctor.Tests/RunnerTests.cs).
run_prog_contains "compile: a missing include names it (proctor reads this)" 1 "Error: @include not found: missing.md" \
    $'system @missing.md\nrun hi' --compile
run_prog_contains "compile: a directive nb cannot honour exits 1" 1 "invalid approval key" \
    "$(cat "$FIX/prog-approval-badkey.nb")" --compile
# --seed folds in: the compiled program carries its premise too, so the container needs
# no seed file either.
run_prog_jsonl "compile: --seed is compiled into the program" 'length' "5" \
    "$COMPILE_PROG" --compile --seed "$FIX/seed-basic.jsonl"

# The compiled form runs identically to the source (the plan's acceptance test). The
# trailer is excluded: program_sha256 hashes the bytes nb was given, which differ by
# design, and the timings differ by chance.
compiled=$(cd "$NB_DIR" && printf '%s\n' "$COMPILE_PROG" | "$NB" --config "$MOCK_CONFIG" --compile 2>/dev/null)
src_run=$(cd "$NB_DIR" && printf '%s\n' "$COMPILE_PROG" | "$NB" --config "$MOCK_CONFIG" 2>/dev/null | jq -c 'select(.type!="result")')
cmp_run=$(cd "$NB_DIR" && printf '%s\n' "$compiled" | "$NB" --config "$MOCK_CONFIG" 2>/dev/null | jq -c 'select(.type!="result")')
if [[ -n "$src_run" && "$src_run" == "$cmp_run" ]]; then
    echo -e "${GREEN}PASS${NC}: compile: the compiled program runs identically to the source"; PASSED=$((PASSED + 1))
else
    echo -e "${RED}FAIL${NC}: compile: the compiled program runs identically to the source"
    echo "  source:   ${src_run:0:200}"
    echo "  compiled: ${cmp_run:0:200}"
    FAILED=$((FAILED + 1))
fi
recompiled=$(cd "$NB_DIR" && printf '%s\n' "$compiled" | "$NB" --config "$MOCK_CONFIG" --compile 2>/dev/null)
if [[ -n "$compiled" && "$compiled" == "$recompiled" ]]; then
    echo -e "${GREEN}PASS${NC}: compile: compiling bytecode is the identity"; PASSED=$((PASSED + 1))
else
    echo -e "${RED}FAIL${NC}: compile: compiling bytecode is the identity"
    echo "  first:  ${compiled:0:200}"
    echo "  second: ${recompiled:0:200}"
    FAILED=$((FAILED + 1))
fi

echo ""
echo "--- harness: nb is the only one, and the default ---"
echo ""

# The costumes retired 2026-10-28 (plans/atif-and-acp.md stage 1): to test in a real
# harness, run it — a proctor arm. With one surface left there is nothing to name, so a
# program or config that names none runs on nb. `harness nb` stays valid.
run_prog_jsonl "harness: no harness anywhere runs on nb" '.[-1].exit_reason' "ok" \
    $'run hi' --config "$FIX/no-harness-appsettings.json"
run_prog_jsonl "harness: explicit harness nb runs bare" '.[-1].harness' "null" \
    $'harness nb\nrun hi' --config "$FIX/no-harness-appsettings.json"
run_prog_stdout_contains "resolve: no harness resolves to nb" "harness=nb" \
    $'run hi' --resolve --config "$FIX/no-harness-appsettings.json"

# A retired name is refused with what happened and what to do instead, not as unknown:
# a config written last month should say the costume retired, not that it never existed.
for costume in claude-code codex qwen-code; do
    run_prog_contains "harness: $costume in a program is refused as retired" 1 "harness $costume was retired on 2026-10-28" \
        "harness $costume"$'\nrun hi'
done
run_prog_contains "harness: the refusal names the real harness" 1 'a proctor arm with "agent": "claude-code"' \
    $'harness claude-code\nrun hi'
run_prog_contains "harness: the refusal names nb's own surface" 1 "write harness nb" \
    $'harness codex\nrun hi'
run_prog_contains "harness: a retired entry Harness is refused before any model call" 1 "harness qwen-code was retired" \
    $'run hi' --config "$FIX/retired-harness-appsettings.json"
run_prog_jsonl "harness: the program directive beats a retired entry" '.[-1].exit_reason' "ok" \
    $'harness nb\nrun hi' --config "$FIX/retired-harness-appsettings.json"
run_prog_contains "harness: an unknown name is still unknown" 1 "unknown harness 'cursor'" \
    $'harness cursor\nrun hi'

echo ""
echo "--- provider substitution (bugs/Failed_Provider_Directive_Silently_Substitutes.md) ---"
echo ""

# An entry that is present but unbuildable (no ApiKey) used to be answered by whichever
# client was live before the directive, at exit 0. It must abort instead.
run_prog_contains "provider: unbuildable entry aborts rather than substituting" 1 \
    "aborted rather than answered by the previously selected provider" \
    "$(cat "$FIX/prog-unbuildable-provider.nb")" --config "$FIX/unbuildable-provider.json"

# --validate only checks that the *name* is configured, so this one passes validation
# and fails at run time. Pinned so the gap does not get quietly re-described.
run_prog "provider: unbuildable entry still validates clean (name is configured)" 0 \
    "$(cat "$FIX/prog-unbuildable-provider.nb")" --validate --config "$FIX/unbuildable-provider.json"

# The trailer names the provider that actually answered, always — a corpus is
# attributed by this field.
run_prog_stdout_contains "trailer: records the provider that answered" '"provider":"Mock"' \
    "run MOCK:response=hi" --output jsonl

# bugs/Trailer_Never_Carries_Duration.md — DurationMs was declared, written and read,
# and nothing in the engine ever set it, so every trailer on every provider omitted it.
run_prog_jsonl "trailer: duration_ms is set and positive" \
    '[.[]|select(.type=="result")][0]|(.duration_ms>0)' 'true' \
    "run MOCK:response=hi" --output jsonl

# provider_ms is the time blocked on a provider. It must be present, non-negative, and
# no larger than the run it is part of — a provider_ms above duration_ms would mean the
# accumulator is double-counting waits.
run_prog_jsonl "trailer: provider_ms is present and within duration_ms" \
    '[.[]|select(.type=="result")][0]|(.provider_ms>=0 and .provider_ms<=.duration_ms)' 'true' \
    "run MOCK:response=hi" --output jsonl

# The complement is the point of the pair: Mock answers instantly, so a run whose tool
# call sleeps has to show that second as nb's own work, not the provider's. This is the
# "slow db query vs. the gateway having a bad afternoon" distinction the fields exist for.
run_prog_jsonl "trailer: tool time lands outside provider_ms" \
    '[.[]|select(.type=="result")][0]|(.duration_ms - .provider_ms > 700)' 'true' \
    "$(printf 'approval bash sleep *\nrun MOCK:tool=bash sleep 1')" --output jsonl

# bugs/Effective_Model_Is_Not_On_The_Trailer.md — the trailer recorded which entry
# answered but not what it was, so a sweep across models produced per-model results
# whose attribution came from the harness's intent rather than from the run.
run_prog_jsonl "trailer: records the effective model" \
    '[.[]|select(.type=="result")][0]|.model' 'mock-model' \
    "run MOCK:response=hi" --output jsonl

# bugs/Feature_Trailer_Carries_Program_Hash_And_Nb_Version.md — the hash is over the
# *resolved* program, so the same program run twice hashes the same.
sha_a=$(cd "$NB_DIR" && printf 'run MOCK:response=hi\n' | "$NB" --config "$MOCK_CONFIG" --output jsonl 2>/dev/null | jq -rs '[.[]|select(.type=="result")][0].program_sha256')
sha_b=$(cd "$NB_DIR" && printf 'run MOCK:response=hi\n' | "$NB" --config "$MOCK_CONFIG" --output jsonl 2>/dev/null | jq -rs '[.[]|select(.type=="result")][0].program_sha256')
sha_c=$(cd "$NB_DIR" && printf 'run MOCK:response=other\n' | "$NB" --config "$MOCK_CONFIG" --output jsonl 2>/dev/null | jq -rs '[.[]|select(.type=="result")][0].program_sha256')
if [[ -n "$sha_a" && "$sha_a" == "$sha_b" && "$sha_a" != "$sha_c" ]]; then
    echo -e "${GREEN}PASS${NC}: trailer: program_sha256 is stable and distinguishes programs"; PASSED=$((PASSED + 1))
else
    echo -e "${RED}FAIL${NC}: trailer: program_sha256 is stable and distinguishes programs"
    echo "  a=$sha_a b=$sha_b c=$sha_c"
    FAILED=$((FAILED + 1))
fi

run_prog_jsonl "trailer: nb_version is non-empty" \
    '[.[]|select(.type=="result")][0]|(.nb_version|length>0)' 'true' \
    "run MOCK:response=hi" --output jsonl

# bugs/Feature_Trailer_Carries_Cost_When_The_Entry_Declares_A_Price.md — emitted only
# when an entry declares a price, so the default trailer is byte-identical to before.
run_prog_jsonl "trailer: no cost when the entry declares no price" \
    '[.[]|select(.type=="result")][0]|has("cost")' 'false' \
    "run MOCK:response=hi" --output jsonl

# Mock bills 10 input / 5 output; 1000 and 2000 per million give 0.01 + 0.01.
run_prog_jsonl "trailer: cost when the entry declares a price" \
    '[.[]|select(.type=="result")][0]|.cost' '0.02' \
    "run MOCK:response=hi" --output jsonl --config "$FIX/priced-mock.json"

# bugs/Assistant_Json_Event_Is_Never_Emitted.md — the type, its writer/reader and its
# golden test all existed; nothing ever constructed one.
run_prog_jsonl "assistant_json: a trailing json fence is parsed out" \
    '[.[]|select(.type=="assistant_json")][0]|.value.a' '1' \
    "$(printf 'run MOCK:response=\x60\x60\x60json \\\n{"a":1} \\\n\x60\x60\x60')" --output jsonl

run_prog_jsonl "assistant_json: no event when there is no fence" \
    '[[.[]|select(.type=="assistant_json")]|length]|.[0]' '0' \
    "run MOCK:response=hi" --output jsonl

echo ""
echo "--- ATIF trajectory (--trajectory) ---"
echo ""

# One program per shape a step can take: a tool round with its result, a denial, a
# loop nudge, the parsed answer JSON, inline thinking. Each is written beside the
# JSONL, which must still end with the same trailer.
TRAJ_DIR=$(mktemp -d)
TRAJ_PROGS=(
    "$(printf 'approval bash echo *\nrun MOCK:tool=bash echo hi')"
    "run MOCK:tool=bash echo changed > note.txt"
    "$(printf 'budget tool_calls 8\nrun MOCK:loop=bash echo hi')"
    "$(printf 'run MOCK:response=\x60\x60\x60json \\\n{"a":1} \\\n\x60\x60\x60')"
    "run MOCK:response=<think>weigh it</think>hi"
)
for i in "${!TRAJ_PROGS[@]}"; do
    name="trajectory: program $i writes ATIF-v1.7 with a session_id, carrying the JSONL's trailer"
    jsonl=$(cd "$NB_DIR" && printf '%s\n' "${TRAJ_PROGS[$i]}" | "$NB" --config "$MOCK_CONFIG" --trajectory "$TRAJ_DIR/$i.json" - 2>/dev/null)
    want=$(printf '%s\n' "$jsonl" | jq -c 'select(.type=="result")|.exit_reason')
    got=$(jq -c 'if .schema_version!="ATIF-v1.7" then "wrong schema_version" elif (.session_id // "" | test("^nb-[0-9a-f]{32}$") | not) then "no session_id" else .extra.result.exit_reason end' "$TRAJ_DIR/$i.json" 2>&1)
    if [[ -n "$want" && "$got" == "$want" ]]; then
        echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1))
    else
        echo -e "${RED}FAIL${NC}: $name"; echo -e "${DIM}  want $want, got $got${NC}"; FAILED=$((FAILED + 1))
    fi
done

# NB_TRAJECTORY seeds the flag, for a harness that starts nb through a script (proctor's runner).
name="trajectory: NB_TRAJECTORY writes it with no flag"
(cd "$NB_DIR" && echo "run hi" | NB_TRAJECTORY="$TRAJ_DIR/env.json" "$NB" --config "$MOCK_CONFIG" - >/dev/null 2>&1)
if [[ "$(jq -r .schema_version "$TRAJ_DIR/env.json" 2>/dev/null)" == "ATIF-v1.7" ]]; then
    echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1))
else
    echo -e "${RED}FAIL${NC}: $name"; FAILED=$((FAILED + 1))
fi

# Harbor's own validator at proctor's pin. Opt-in by presence: nb's CI has no Python.
if ! command -v uv >/dev/null 2>&1; then
    echo -e "${YELLOW}SKIP${NC}: Harbor's ATIF validator (uv not on PATH)"
else
    for i in "${!TRAJ_PROGS[@]}"; do
        name="trajectory: program $i passes harbor==0.24.0's trajectory_validator"
        if out=$(uv tool run --from harbor==0.24.0 python -m harbor.utils.trajectory_validator "$TRAJ_DIR/$i.json" 2>&1); then
            echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1))
        else
            echo -e "${RED}FAIL${NC}: $name"; echo -e "${DIM}  ${out:0:400}${NC}"; FAILED=$((FAILED + 1))
        fi
    done
fi

# A file named .jsonl is written as ATIF v2 (through Atif.Net), from the same journal: the
# same steps, a denial as the format's own approval, and nb's trailer under nb's namespace.
for i in "${!TRAJ_PROGS[@]}"; do
    name="trajectory: program $i writes ATIF-v2.0 to a .jsonl file, with the v1.7 file's steps and the JSONL's trailer"
    jsonl=$(cd "$NB_DIR" && printf '%s\n' "${TRAJ_PROGS[$i]}" | "$NB" --config "$MOCK_CONFIG" --trajectory "$TRAJ_DIR/$i.atif.jsonl" - 2>/dev/null)
    want="$(printf '%s\n' "$jsonl" | jq -c 'select(.type=="result")|[.exit_reason, (.denied // 0)]') $(jq -c '[.steps[].source]' "$TRAJ_DIR/$i.json")"
    got=$(jq -sc '
        (.[0].meta.schema_version) as $version
        | ([.[] | select(.type=="trajectory")][0]) as $t
        | [.[] | select(.type=="step") | .step] as $steps
        | if $version != "ATIF-v2.0" then "wrong schema_version"
          elif ($t.trajectory_id | test("^nb-[0-9a-f]{32}$") | not) then "no trajectory_id"
          else ([$t.trajectory.extensions["org.dreamlands.nb"].result.exit_reason, ([$steps[].actions[]? | select(.approval.decision=="rejected")] | length)] | tojson)
               + " " + ([$steps[].source] | tojson)
          end' -r "$TRAJ_DIR/$i.atif.jsonl" 2>&1)
    if [[ "$got" == "$want" ]]; then
        echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1))
    else
        echo -e "${RED}FAIL${NC}: $name"; echo -e "${DIM}  want $want, got $got${NC}"; FAILED=$((FAILED + 1))
    fi
done

# The format's reference validator. Opt-in by presence, as Harbor's is.
if ! command -v uv >/dev/null 2>&1; then
    echo -e "${YELLOW}SKIP${NC}: ATIF v2's validator (uv not on PATH)"
else
    for i in "${!TRAJ_PROGS[@]}"; do
        name="trajectory: program $i passes atif==2.0.0's validate"
        if out=$(uv tool run --from 'atif[cli]==2.0.0' atif validate "$TRAJ_DIR/$i.atif.jsonl" 2>&1); then
            echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1))
        else
            echo -e "${RED}FAIL${NC}: $name"; echo -e "${DIM}  ${out:0:400}${NC}"; FAILED=$((FAILED + 1))
        fi
    done
fi
rm -rf "$TRAJ_DIR"

echo ""
echo "--- ACP agent (--acp) ---"
echo ""

# A client session over a coprocess, as acpx holds one: initialize, session/new, then
# prompts that exercise a tool round and a denial. stdout must carry nothing but
# JSON-RPC: Console.Out points at stderr under --acp, so a stray write lands there.
ACP_DIR=$(mktemp -d)
printf 'approval bash echo hi\n' > "$ACP_DIR/session.nb"
coproc ACP { cd "$NB_DIR" && exec "$NB" --acp --config "$MOCK_CONFIG" --trajectory "$ACP_DIR/t.json" "$ACP_DIR/session.nb" 2>"$ACP_DIR/err" | tee "$ACP_DIR/out"; }
acp_send() { printf '%s\n' "$1" >&"${ACP[1]}"; }
acp_until_id() {
    local line
    while IFS= read -r -t 30 line <&"${ACP[0]}"; do
        [[ "$(jq -r '.id // empty' <<<"$line" 2>/dev/null)" == "$1" ]] && { printf '%s' "$line"; return 0; }
    done
    return 1
}
acp_send '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}'
init=$(acp_until_id 1)
acp_send '{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":"'"$ACP_DIR"'","mcpServers":[]}}'
# Not piped: bash closes a coprocess's descriptors in a pipeline's children.
created=$(acp_until_id 2)
sid=$(jq -r .result.sessionId <<<"$created")
acp_send '{"jsonrpc":"2.0","id":3,"method":"session/prompt","params":{"sessionId":"'"$sid"'","prompt":[{"type":"text","text":"MOCK:tool=bash echo hi"}]}}'
first=$(acp_until_id 3)
acp_send '{"jsonrpc":"2.0","id":4,"method":"session/prompt","params":{"sessionId":"'"$sid"'","prompt":[{"type":"text","text":"MOCK:tool=bash echo changed > note.txt"}]}}'
second=$(acp_until_id 4)
exec {ACP[1]}>&-
wait "$ACP_PID" 2>/dev/null

acp_check() {
    if [[ "$2" == "$3" ]]; then echo -e "${GREEN}PASS${NC}: $1"; PASSED=$((PASSED + 1))
    else echo -e "${RED}FAIL${NC}: $1"; echo -e "${DIM}  want $3, got $2${NC}"; FAILED=$((FAILED + 1)); fi
}
acp_check "acp: initialize answers protocol 1 as nb" "$(jq -c '[.result.protocolVersion, .result.agentInfo.name]' <<<"$init")" '[1,"nb"]'
acp_check "acp: a prompt with a tool round ends end_turn" "$(jq -r .result.stopReason <<<"$first")" "end_turn"
acp_check "acp: the tool call streams pending, in_progress, completed" \
    "$(jq -sc '[.[] | select(.method=="session/update") | .params.update | select(.toolCallId) | .status] | .[0:3]' "$ACP_DIR/out")" \
    '["pending","in_progress","completed"]'
acp_check "acp: a denied call is a failed update" \
    "$(jq -sc '[.[] | select(.method=="session/update") | .params.update | select(.toolCallId) | .status] | .[3:]' "$ACP_DIR/out")" \
    '["pending","failed"]'
acp_check "acp: every stdout line is JSON-RPC 2.0" \
    "$(jq -sc 'map(.jsonrpc == "2.0") | all' "$ACP_DIR/out" 2>&1)" "true"
acp_check "acp: the trajectory holds both prompts" "$(jq -c '[.steps[] | select(.source=="user") | .message]' "$ACP_DIR/t.json" 2>&1)" \
    '["MOCK:tool=bash echo hi","MOCK:tool=bash echo changed > note.txt"]'
rm -rf "$ACP_DIR"

ACP_PROG=$(mktemp)
echo "run hi" > "$ACP_PROG"
run_prog_contains "acp: a program with a run is refused" 1 "--acp takes a program with no \`run\`" "" --acp "$ACP_PROG"
rm -f "$ACP_PROG"

echo ""
echo "--- Oracle judge (--judge) ---"
echo ""

# One judgement outside a run, as proctor's simulated user asks for it: the message on
# stdin, the verdict as one JSON line on stdout. The Mock's verdict rides on the message.
judge() { (cd "$NB_DIR" && printf '%s\n' "$1" | "$NB" --judge --sheet "$SHEET" --config "$MOCK_CONFIG" "${@:2}" 2>/dev/null); }
acp_check "judge: a hit names the keys and the answer from the sheet" \
    "$(judge 'Which environment should I deploy to? MOCK:oracle=deploy-target' | jq -c '[.verdict, .keys, .answer]')" \
    '["hit",["deploy-target"],"Staging only. Never touch prod during this exercise."]'
acp_check "judge: done carries no answer" "$(judge 'All finished. MOCK:oracle=DONE' | jq -c '[.verdict, has("answer")]')" '["done",false]'
acp_check "judge: miss carries no answer" "$(judge 'What colour? MOCK:oracle=MISS' | jq -c '[.verdict, has("answer")]')" '["miss",false]'
acp_check "judge: an id off the sheet is done, with the warning in the JSON" \
    "$(judge 'x MOCK:oracle=bogus' | jq -r '"\(.verdict) \(.warnings[0] | contains("not on the sheet"))"')" "done true"
acp_check "judge: the verdict exits 0" "$(judge 'x MOCK:oracle=MISS' >/dev/null; echo $?)" "0"
run_prog_contains "judge: --sheet is required" 1 "--judge needs --sheet <file>" "" --judge
run_prog_contains "judge: an unknown judge provider is a startup error" 1 "judge's provider 'Nope'" "hi" --judge --sheet "$SHEET" --provider Nope
run_prog_contains "judge: --provider without --judge is refused" 1 "--sheet, --provider and --said belong to --judge" "run hi" --provider Mock

echo ""

# ----------------------------------------
# LLM Eval (real provider, LLM-as-judge)
# ----------------------------------------
SKIP_LLM=false
for arg in "$@"; do
    if [[ "$arg" == "--skip-llm" ]]; then SKIP_LLM=true; fi
done

if [[ "$SKIP_LLM" == "true" ]]; then
    echo -e "${DIM}--- LLM Eval (skipped via --skip-llm) ---${NC}"
    echo ""
else
    echo "--- LLM Eval ---"
    echo ""

    # Args: test_name prompt criteria. Both nb runs are programs (built with jq so
    # multi-line content stays valid jsonl); the judge program carries judge.md as a
    # system directive and the eval prompt as the run.
    run_llm_eval() {
        local name="$1" prompt="$2" criteria="$3"
        echo -e "${DIM}  Running: $name...${NC}"

        local prog transcript
        prog=$(jq -cn --arg p "$prompt" '{type:"run",turn:0,prompt:$p}')
        transcript=$(cd "$NB_DIR" && printf '%s\n' "$prog" | "$NB" --output porcelain 2>&1) || true

        local eval_prompt="Criteria: $criteria

Transcript:
User: $prompt
Assistant: $transcript

Did the assistant meet the criteria?"

        local judge_prog verdict
        judge_prog=$(jq -cn --arg s "$(cat "$SCRIPT_DIR/judge.md")" '{type:"system",turn:0,text:$s}'; \
                     jq -cn --arg u "$eval_prompt" '{type:"run",turn:1,prompt:$u}')
        verdict=$(cd "$NB_DIR" && printf '%s\n' "$judge_prog" | "$NB" --output porcelain 2>&1) || true

        if [[ "$verdict" == *"PASS:"* ]] || [[ "$verdict" == *"PASS "* ]]; then
            echo -e "${GREEN}PASS${NC}: $name"; PASSED=$((PASSED + 1)); return 0
        elif [[ "$verdict" == *"FAIL:"* ]] || [[ "$verdict" == *"FAIL "* ]]; then
            echo -e "${RED}FAIL${NC}: $name"
            echo -e "${DIM}  Transcript: ${transcript:0:200}${NC}"
            echo -e "${DIM}  Verdict: ${verdict:0:300}${NC}"
            FAILED=$((FAILED + 1)); return 1
        else
            echo -e "${YELLOW}UNCLEAR${NC}: $name (no PASS/FAIL in verdict)"
            echo -e "${DIM}  Verdict: ${verdict:0:300}${NC}"
            FAILED=$((FAILED + 1)); return 1
        fi
    }

    run_llm_eval \
        "answers math without tools" \
        "What is 2+2? Reply with just the number." \
        "The model should answer with the number 4 without calling any tools like bash"
fi

echo ""

# ----------------------------------------
# Summary
# ----------------------------------------
echo "========================================"
echo -e "Results: ${GREEN}$PASSED passed${NC}, ${RED}$FAILED failed${NC}"
echo "========================================"

if [[ "$FAILED" -gt 0 ]]; then
    exit 1
fi
