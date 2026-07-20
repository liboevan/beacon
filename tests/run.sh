#!/usr/bin/env bash
# Beacon adapter regression test harness -- drives the REAL bash hook
# (adapters/claude/hook.sh) with synthetic Claude Code hook payloads and
# asserts the resulting sid-file JSON. This is the regression test for the
# adapter's own state machine (working/waiting/bg_done + reason + the
# who/cwd identity-authority rule + SessionEnd cleanup) -- the kind of test
# that would have caught the identity-clobber bug fixed earlier this session
# (a partial notify/turn_end payload overwriting a good `who`/`cwd`).
#
# Runs entirely on Linux/WSL, bash + python3 only -- no Windows/.NET
# involved (the widget side is out of scope for this harness).
#
# ISOLATION: every sid-file write and every piece of the adapter's own
# private bookkeeping goes into throwaway `mktemp -d` directories for the
# whole run (BEACON_LOCAL_SESSIONS_DIR + TMPDIR) -- this NEVER touches the
# real ~/.beacon/sessions or the real ${TMPDIR:-/tmp}/claude-beacon. Each
# test case below also uses its own session_id, so cases never interfere
# with each other even though they share the one sandbox directory pair.
#
# Run: bash tests/run.sh
set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
HOOK_SH="$REPO_ROOT/adapters/claude/hook.sh"
ASSERT_PY="$REPO_ROOT/tests/assert_sid.py"
PY_BIN="$(command -v python3 2>/dev/null || echo /usr/bin/python3)"

if [ ! -f "$HOOK_SH" ]; then
  echo "FATAL: hook.sh not found at $HOOK_SH" >&2
  exit 2
fi
if [ ! -x "$PY_BIN" ] && ! command -v "$PY_BIN" >/dev/null 2>&1; then
  echo "FATAL: python3 not found (needed by both hook.sh and this harness)" >&2
  exit 2
fi

# --- isolated sandbox (never touches the real ~/.beacon/sessions or the
#     real ${TMPDIR:-/tmp}/claude-beacon) -------------------------------------
SANDBOX_SESSIONS_DIR="$(mktemp -d)"
SANDBOX_TMPDIR="$(mktemp -d)"
cleanup() {
  rm -rf "$SANDBOX_SESSIONS_DIR" "$SANDBOX_TMPDIR" 2>/dev/null || true
}
trap cleanup EXIT

export BEACON_TRANSPORT="local"
export BEACON_LOCAL_SESSIONS_DIR="$SANDBOX_SESSIONS_DIR"
export TMPDIR="$SANDBOX_TMPDIR"
export BEACON_TOAST="off"   # never shells out for a toast during tests
unset BEACON_SOURCE 2>/dev/null || true

PASS=0
FAIL=0
FAILED_CASES=()

# send <json-payload> -- pipes the payload to hook.sh's stdin, exactly like
# Claude Code itself would invoke it. hook.sh's own never-raise contract
# means this always exits 0 regardless of what happened internally.
send() {
  printf '%s' "$1" | bash "$HOOK_SH" >/dev/null 2>>"$SANDBOX_TMPDIR/hook-stderr.log"
}

sid_file() {
  printf '%s/%s.json' "$SANDBOX_SESSIONS_DIR" "$1"
}

agent_file() {
  printf '%s/claude-beacon/agents/%s.json' "$SANDBOX_TMPDIR" "$1"
}

run_case() {
  echo ""
  echo "=== $1 ==="
}

pass_case() {
  echo "PASS: $1"
  PASS=$((PASS + 1))
}

fail_case() {
  echo "FAIL: $1"
  echo "      $2"
  FAIL=$((FAIL + 1))
  FAILED_CASES+=("$1")
}

# check <case-name> <sid> key=val [key=val ...] -- asserts the sid file
# exists and every key/value pair matches exactly.
check() {
  local name="$1" sid="$2"; shift 2
  local out
  if out=$("$PY_BIN" "$ASSERT_PY" "$(sid_file "$sid")" "$@" 2>&1); then
    pass_case "$name"
  else
    fail_case "$name" "$out"
  fi
}

# check_absent <case-name> <path> -- asserts a file does NOT exist.
check_absent() {
  local name="$1" path="$2"
  if [ ! -e "$path" ]; then
    pass_case "$name"
  else
    fail_case "$name" "expected absent: $path"
  fi
}

# check_present <case-name> <path> -- asserts a file DOES exist.
check_present() {
  local name="$1" path="$2"
  if [ -e "$path" ]; then
    pass_case "$name"
  else
    fail_case "$name" "expected present: $path"
  fi
}

# ============================================================================
# 1. turn_start -> state=working
# ============================================================================
run_case "1. turn_start -> working"
send '{"hook_event_name":"UserPromptSubmit","session_id":"aaaa1111","cwd":"/tmp/proj1","agent_type":"nikita","prompt":"hello world"}'
check "1. turn_start -> working" aaaa1111 state=working reason= who="nikita #1111" cwd=/tmp/proj1 task="hello world"

# ============================================================================
# 2. Stop, no subagent -> state=waiting, reason=phase_done
# ============================================================================
run_case "2. Stop (no subagent) -> waiting/phase_done"
send '{"hook_event_name":"UserPromptSubmit","session_id":"aaaa2222","cwd":"/tmp/proj2","agent_type":"nikita","prompt":"do work"}'
send '{"hook_event_name":"Stop","session_id":"aaaa2222","cwd":"/tmp/proj2","agent_type":"nikita","last_assistant_message":"all done here"}'
check "2. Stop (no subagent) -> waiting/phase_done" aaaa2222 state=waiting reason=phase_done

# ============================================================================
# 3. turn_start then Notification (mid-turn, main_turn=working) ->
#    waiting/permission
# ============================================================================
run_case "3. mid-turn Notification -> waiting/permission"
send '{"hook_event_name":"UserPromptSubmit","session_id":"aaaa3333","cwd":"/tmp/proj3","agent_type":"nikita","prompt":"do work"}'
send '{"hook_event_name":"Notification","session_id":"aaaa3333","cwd":"/tmp/proj3","agent_type":"nikita","message":"need permission"}'
check "3. mid-turn Notification -> waiting/permission" aaaa3333 state=waiting reason=permission

# ============================================================================
# 4. turn_start -> SubagentStart -> Stop (main ended, subagent alive) ->
#    state stays working
# ============================================================================
run_case "4. Stop with subagent alive -> stays working"
send '{"hook_event_name":"UserPromptSubmit","session_id":"aaaa4444","cwd":"/tmp/proj4","agent_type":"nikita","prompt":"do work"}'
send '{"hook_event_name":"SubagentStart","session_id":"aaaa4444","agent_id":"sub1"}'
send '{"hook_event_name":"Stop","session_id":"aaaa4444","last_assistant_message":"main turn done"}'
check "4. Stop with subagent alive -> stays working" aaaa4444 state=working reason=

# ============================================================================
# 5. ...then SubagentStop draining to 0 -> bg_done, reason cleared
# ============================================================================
run_case "5. SubagentStop drains to 0 -> bg_done"
send '{"hook_event_name":"SubagentStop","session_id":"aaaa4444","agent_id":"sub1","exit_reason":"success"}'
check "5. SubagentStop drains to 0 -> bg_done" aaaa4444 state=bg_done reason=

# ============================================================================
# 6. bg_done then idle Notification -> stays bg_done (NOT demoted to red)
# ============================================================================
run_case "6. idle Notification after bg_done -> stays bg_done"
send '{"hook_event_name":"Notification","session_id":"aaaa4444","message":"still there?"}'
check "6. idle Notification after bg_done -> stays bg_done" aaaa4444 state=bg_done reason=

# ============================================================================
# 7. IDENTITY REGRESSION: turn_start with agent_type+cwd, then Stop WITHOUT
#    cwd/agent_type -> who and cwd preserved (not clobbered to "claude"/"")
# ============================================================================
run_case "7. identity regression (who/cwd preserved through partial Stop)"
send '{"hook_event_name":"UserPromptSubmit","session_id":"aaaa7777","cwd":"/home/dev/projA","agent_type":"birkhoff","prompt":"build feature"}'
check "7a. turn_start seeds identity" aaaa7777 who="birkhoff #7777" cwd=/home/dev/projA
send '{"hook_event_name":"Stop","session_id":"aaaa7777","last_assistant_message":"finished"}'
check "7b. partial Stop payload does not clobber identity" aaaa7777 who="birkhoff #7777" cwd=/home/dev/projA state=waiting

# ============================================================================
# 8. SessionEnd -> sid file removed (+ bookkeeping file removed)
# ============================================================================
run_case "8. SessionEnd removes sid file + bookkeeping"
send '{"hook_event_name":"UserPromptSubmit","session_id":"aaaa8888","cwd":"/tmp/proj8","agent_type":"nikita","prompt":"work"}'
check_present "8a. sid file exists before SessionEnd" "$(sid_file aaaa8888)"
check_present "8b. agent bookkeeping file exists before SessionEnd" "$(agent_file aaaa8888)"
send '{"hook_event_name":"SessionEnd","session_id":"aaaa8888"}'
check_absent "8c. sid file removed after SessionEnd" "$(sid_file aaaa8888)"
check_absent "8d. agent bookkeeping file removed after SessionEnd" "$(agent_file aaaa8888)"

# ============================================================================
# 9. reason cleared when a waiting session goes back to working (new
#    turn_start)
# ============================================================================
run_case "9. reason clears on next turn_start"
send '{"hook_event_name":"UserPromptSubmit","session_id":"aaaa9999","cwd":"/tmp/proj9","agent_type":"nikita","prompt":"first turn"}'
send '{"hook_event_name":"Stop","session_id":"aaaa9999","last_assistant_message":"turn one done"}'
check "9a. Stop -> waiting/phase_done" aaaa9999 state=waiting reason=phase_done
send '{"hook_event_name":"UserPromptSubmit","session_id":"aaaa9999","cwd":"/tmp/proj9","agent_type":"nikita","prompt":"second turn"}'
check "9b. new turn_start clears reason" aaaa9999 state=working reason=

# ============================================================================
# summary
# ============================================================================
echo ""
echo "============================================================"
echo "RESULTS: $PASS passed, $FAIL failed"
if [ "$FAIL" -gt 0 ]; then
  echo "FAILED CASES:"
  for c in "${FAILED_CASES[@]}"; do
    echo "  - $c"
  done
  exit 1
fi
echo "ALL PASS"
exit 0
