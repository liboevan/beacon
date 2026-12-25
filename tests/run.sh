#!/usr/bin/env bash
# Beacon adapter regression test harness -- drives the REAL producer with
# synthetic Claude Code hook payloads and asserts the resulting sid-file JSON.
# The same cases run twice, once per way an event can arrive:
#
#   command  piped to adapters/claude/hook.sh, as a Claude Code command hook
#   http     POSTed to beacon-serve's ingest listener, as a Claude Code HTTP hook
#   relay    piped to hook.sh with BEACON_INGEST_URL set: it hands the event to
#            the ingest listener, and applies it itself when that fails
#
# All must give the same records: they share one translation and one engine.
# BEACON_TEST_MODE=command|http|relay runs one of them only.
#
# This is the regression test for the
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

if [ -z "${BEACON_TEST_MODE:-}" ]; then
  rc=0
  for mode in command http relay; do
    echo "############################## mode: $mode ##############################"
    BEACON_TEST_MODE="$mode" bash "${BASH_SOURCE[0]}" || rc=1
    echo ""
  done
  [ "$rc" = 0 ] && echo "ALL MODES PASS" || echo "A MODE FAILED"
  exit "$rc"
fi
MODE="$BEACON_TEST_MODE"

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
SERVE_PID=""
cleanup() {
  [ -n "$SERVE_PID" ] && kill "$SERVE_PID" 2>/dev/null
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

# A throwaway Claude Code session registry (case 17, and the http mode's
# lookup of a session's process), so the real ~/.claude is never read.
REG="$SANDBOX_TMPDIR/cfg"; mkdir -p "$REG/sessions"

if [ "$MODE" != command ]; then
  read -r READ_PORT INGEST_PORT < <("$PY_BIN" -c "
import socket
s=[socket.socket() for _ in range(2)]
[x.bind(('127.0.0.1',0)) for x in s]
print(*[x.getsockname()[1] for x in s])")
  INGEST_URL="http://127.0.0.1:$INGEST_PORT/event/claude"
  CLAUDE_CONFIG_DIR="$REG" "$PY_BIN" "$REPO_ROOT/serve/beacon_serve.py" --sessions-dir "$SANDBOX_SESSIONS_DIR" \
    --port "$READ_PORT" --ingest-port "$INGEST_PORT" --token test-token 2>"$SANDBOX_TMPDIR/serve.log" &
  SERVE_PID=$!
  for _ in $(seq 50); do
    grep -q "ingest on" "$SANDBOX_TMPDIR/serve.log" 2>/dev/null && break
    sleep 0.1
  done
  if ! grep -q "ingest on" "$SANDBOX_TMPDIR/serve.log" 2>/dev/null; then
    echo "FATAL: beacon-serve's ingest listener did not start:" >&2
    cat "$SANDBOX_TMPDIR/serve.log" >&2
    exit 2
  fi
fi

# send <json-payload> -- delivers one payload the way Claude Code would:
# on hook.sh's stdin (command), or as the body of a POST (http). Neither ever
# reports a failure, whatever happened internally (never-raise contract).
send() {
  if [ "$MODE" = http ]; then
    printf '%s' "$1" | curl -s -o /dev/null --max-time 20 -H 'Content-Type: application/json' --data-binary @- "$INGEST_URL"
  elif [ "$MODE" = relay ]; then
    printf '%s' "$1" | BEACON_INGEST_URL="$INGEST_URL" sh "$HOOK_SH" >/dev/null 2>>"$SANDBOX_TMPDIR/hook-stderr.log"
  else
    printf '%s' "$1" | bash "$HOOK_SH" >/dev/null 2>>"$SANDBOX_TMPDIR/hook-stderr.log"
  fi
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
check "4. Stop with subagent alive -> stays working" aaaa4444 state=working reason=background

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
# 10. answering a permission prompt turns red back to green
# ============================================================================
run_case "10. permission lifts"
P='"session_id":"bbbb1010","cwd":"/tmp/p"'
send "{\"hook_event_name\":\"UserPromptSubmit\",$P,\"prompt\":\"x\",\"session_title\":\"my session\"}"
check "10a. session_title becomes name" bbbb1010 name="my session"
send "{\"hook_event_name\":\"PreToolUse\",$P,\"tool_name\":\"Read\",\"tool_use_id\":\"t0\",\"agent_id\":\"sub\"}"
send "{\"hook_event_name\":\"PreToolUse\",$P,\"tool_name\":\"Bash\",\"tool_use_id\":\"t1\"}"
send "{\"hook_event_name\":\"Notification\",$P,\"notification_type\":\"permission_prompt\",\"message\":\"use Bash\"}"
check "10b. blocked" bbbb1010 state=waiting reason=permission ask="use Bash"
send "{\"hook_event_name\":\"PostToolUse\",$P,\"tool_name\":\"Read\",\"tool_use_id\":\"t0\",\"agent_id\":\"sub\"}"
check "10c. another call finishing does not lift it" bbbb1010 state=waiting reason=permission
send "{\"hook_event_name\":\"PreToolUse\",$P,\"tool_name\":\"Read\",\"tool_use_id\":\"t2\",\"agent_id\":\"sub\"}"
check "10d. a subagent's new call does not lift it" bbbb1010 state=waiting reason=permission
send "{\"hook_event_name\":\"PostToolUse\",$P,\"tool_name\":\"Bash\",\"tool_use_id\":\"t1\"}"
check "10e. the approved call finishing lifts it" bbbb1010 state=working reason= ask=
send "{\"hook_event_name\":\"PreToolUse\",$P,\"tool_name\":\"Bash\",\"tool_use_id\":\"t3\"}"
send "{\"hook_event_name\":\"Notification\",$P,\"notification_type\":\"permission_prompt\",\"message\":\"m\"}"
send "{\"hook_event_name\":\"PreToolUse\",$P,\"tool_name\":\"Read\",\"tool_use_id\":\"t4\"}"
check "10f. denied: the main agent's next call lifts it" bbbb1010 state=working reason=

run_case "11. AskUserQuestion is a question until answered"
P='"session_id":"bbbb1111","cwd":"/tmp/p"'
send "{\"hook_event_name\":\"UserPromptSubmit\",$P,\"prompt\":\"x\"}"
send "{\"hook_event_name\":\"PreToolUse\",$P,\"tool_name\":\"AskUserQuestion\",\"tool_use_id\":\"q1\",\"tool_input\":{\"questions\":[{\"question\":\"A or B?\"}]}}"
check "11a. question" bbbb1111 state=waiting reason=question ask="A or B?"
send "{\"hook_event_name\":\"Notification\",$P,\"notification_type\":\"permission_prompt\",\"message\":\"m\"}"
check "11b. its own notification keeps the text" bbbb1111 reason=question ask="A or B?"
send "{\"hook_event_name\":\"PostToolUse\",$P,\"tool_name\":\"AskUserQuestion\",\"tool_use_id\":\"q1\"}"
check "11c. answered" bbbb1111 state=working reason=

run_case "12. a SubagentStop with no start decides nothing"
P='"session_id":"bbbb1212","cwd":"/tmp/p"'
send "{\"hook_event_name\":\"UserPromptSubmit\",$P,\"prompt\":\"x\"}"
send "{\"hook_event_name\":\"Stop\",$P,\"last_assistant_message\":\"hi\",\"background_tasks\":[]}"
send "{\"hook_event_name\":\"SubagentStop\",$P,\"agent_id\":\"ghost\",\"agent_type\":\"\"}"
check "12. stays red" bbbb1212 state=waiting reason=phase_done

run_case "13. closing marks and background tasks"
stop() { send "{\"hook_event_name\":\"UserPromptSubmit\",\"session_id\":\"$1\",\"prompt\":\"x\"}"; send "{\"hook_event_name\":\"Stop\",\"session_id\":\"$1\",\"last_assistant_message\":\"$2\",\"background_tasks\":[$3]}"; }
SH='{"id":"b1","type":"shell","status":"running"}'
stop c1 '## x\n⚖️ Needs your decision\n- say **go**' "$SH"
check "13a. decision outranks background work" c1 state=waiting reason=decision ask="say go"
stop c2 'x\n⏳ ela pending · the build · 5m' ''
check "13b. pending" c2 state=working reason=pending ask="the build"
stop c3 'x\n— ela out 🦀' ''
check "13c. out" c3 state=idle reason=out
send '{"hook_event_name":"Notification","session_id":"c3","notification_type":"idle_prompt"}'
check "13d. idle nudge does not reopen it" c3 state=idle reason=out
stop c4 'plain' "$SH"
check "13e. background shell" c4 state=working reason=background
stop c5 'plain' '{"id":"a1","type":"subagent","status":"running"}'
send '{"hook_event_name":"SubagentStop","session_id":"c5","agent_id":"a1","background_tasks":[{"id":"a1","type":"subagent","status":"running"}]}'
check "13f. last background agent done, start never seen" c5 state=bg_done

run_case "14. logs and garbage collection"
check_absent "14a. no payload log by default" "$SANDBOX_TMPDIR/claude-beacon/debug.log"
H="$(hostname)"
echo "{\"sid\":\"dead\",\"state\":\"working\",\"host\":\"$H\",\"pid\":4194999,\"pid_start\":\"1\"}" >"$(sid_file dead)"
echo "{\"sid\":\"far\",\"state\":\"working\",\"host\":\"other\",\"pid\":4194999}" >"$(sid_file far)"
S1="$(cut -d')' -f2- /proc/$$/stat | awk '{print $20}')"
echo "{\"sid\":\"live\",\"state\":\"waiting\",\"host\":\"$H\",\"pid\":$$,\"pid_start\":\"$S1\"}" >"$(sid_file live)"
touch -d '2 days ago' "$(sid_file dead)" "$(sid_file far)" "$(sid_file live)"
rm -f "$SANDBOX_TMPDIR/claude-beacon/gc.stamp"
SERVED="$("$PY_BIN" -c "import sys,json;sys.path.insert(0,'$REPO_ROOT/serve');sys.dont_write_bytecode=True;import beacon_serve as b;print(sorted((r['sid'],r.get('alive')) for r in b.load_sessions('$SANDBOX_SESSIONS_DIR') if r['sid'] in('dead','far','live')))")"
[ "$SERVED" = "[('far', None), ('live', True)]" ] && pass_case "14b. serve drops dead, marks alive" || fail_case "14b. serve" "$SERVED"
send '{"hook_event_name":"UserPromptSubmit","session_id":"c9","prompt":"x"}'
check_absent "14c. dead record collected" "$(sid_file dead)"
check_present "14d. other host's record kept" "$(sid_file far)"
check_present "14e. live record kept" "$(sid_file live)"

run_case "15. an idle nudge in a turn that never got its Stop (interrupted)"
send '{"hook_event_name":"UserPromptSubmit","session_id":"c6","prompt":"x"}'
send '{"hook_event_name":"SubagentStart","session_id":"c6","agent_id":"a1"}'
send '{"hook_event_name":"Notification","session_id":"c6","notification_type":"idle_prompt","message":"m"}'
check "15a. finished, not a permission request" c6 state=waiting reason=phase_done ask=
send '{"hook_event_name":"UserPromptSubmit","session_id":"c6","prompt":"y"}'
check "15b. the next prompt resumes it" c6 state=working reason=

run_case "16. a payload larger than one environment variable may be (128 KB)"
P='"session_id":"c7","cwd":"/tmp/p"'
BIG="$(printf 'x%.0s' {1..300000})"
send "{\"hook_event_name\":\"UserPromptSubmit\",$P,\"prompt\":\"$BIG\"}"
check "16a. huge prompt" c7 state=working
send "{\"hook_event_name\":\"PreToolUse\",$P,\"tool_name\":\"Bash\",\"tool_use_id\":\"t1\"}"
send "{\"hook_event_name\":\"Notification\",$P,\"notification_type\":\"permission_prompt\",\"message\":\"m\"}"
send "{\"hook_event_name\":\"PostToolUse\",$P,\"tool_name\":\"Bash\",\"tool_use_id\":\"t1\",\"tool_response\":\"$BIG\"}"
check "16b. huge tool output still lifts the prompt" c7 state=working reason=
send "{\"hook_event_name\":\"Stop\",$P,\"last_assistant_message\":\"$BIG\\n— ela out 🦀\"}"
check "16c. huge reply, mark still read" c7 state=idle reason=out

run_case "17. names and injected prompts"
send '{"hook_event_name":"UserPromptSubmit","session_id":"c8","prompt":"real task"}'
send '{"hook_event_name":"UserPromptSubmit","session_id":"c8","prompt":"<agent-message from=\"a1\">x</agent-message>"}'
check "17a. an agent's message is not the task" c8 task="real task"
served_name() { CLAUDE_CONFIG_DIR="$REG" "$PY_BIN" -c "import sys;sys.path.insert(0,'$REPO_ROOT/serve');sys.dont_write_bytecode=True;import beacon_serve as b;print(b.current_name({'sid':'live','source':'claude','host':'$H','pid':$$}))"; }
name_is() { local got; got="$(served_name)"; [ "$got" = "$2" ] && pass_case "$1" || fail_case "$1" "got '$got'"; }
echo '{"sessionId":"live","name":"renamed","nameSource":"user"}' >"$REG/sessions/$$.json"
name_is "17b. serve shows a /rename at once" renamed
echo '{"sessionId":"live","name":"tmp-1f","nameSource":"derived"}' >"$REG/sessions/$$.json"
name_is "17c. a placeholder name is not used" ""
echo '{"sessionId":"other","name":"x","nameSource":"user"}' >"$REG/sessions/$$.json"
name_is "17d. another session's name is not used" ""

run_case "18. the engine's script interface (adapters written in bash)"
(
  source "$REPO_ROOT/adapters/_lib/beacon-adapter.sh"
  beacon_lib_process_event '{"op":"turn_start","sid":"d1","cwd":"/tmp/p","label":"tool","raw_task":"from bash"}' \
    "$SANDBOX_TMPDIR/claude-beacon" "$SANDBOX_SESSIONS_DIR" "" "$H" "other-tool" >/dev/null
)
check "18. envelope in, record out" d1 state=working who="tool #d1" task="from bash" source=other-tool

run_case "19. a session id is a file name, nothing else"
send '{"hook_event_name":"UserPromptSubmit","session_id":"../escaped","prompt":"x"}'
check_absent "19a. no file outside the sessions directory" "$SANDBOX_SESSIONS_DIR/../escaped.json"
send '{"hook_event_name":"UserPromptSubmit","session_id":".hidden","prompt":"x"}'
check_absent "19b. no hidden file" "$(sid_file .hidden)"

if [ "$MODE" != command ]; then
  run_case "20. ingest: the session's process comes from the registry"
  echo "{\"sessionId\":\"e1\",\"name\":\"from registry\",\"nameSource\":\"user\"}" >"$REG/sessions/$$.json"
  send '{"hook_event_name":"UserPromptSubmit","session_id":"e1","prompt":"x","session_title":"from payload"}'
  check "20a. pid, start time and name" e1 pid="$$" pid_start="$S1" name="from registry"
  send '{"hook_event_name":"UserPromptSubmit","session_id":"e2","prompt":"x"}'
  got="$("$PY_BIN" -c "import json,sys;print('pid' in json.load(open(sys.argv[1])))" "$(sid_file e2)")"
  [ "$got" = False ] && pass_case "20b. an unregistered session has no pid" || fail_case "20b. an unregistered session has no pid" "$got"
fi

if [ "$MODE" = relay ]; then
  run_case "22. relay: with the service unreachable the hook applies the event itself"
  DEAD="http://127.0.0.1:1/event/claude"
  t0=$EPOCHREALTIME
  printf '%s' '{"hook_event_name":"UserPromptSubmit","session_id":"f1","cwd":"/tmp/p","prompt":"fallback"}' | BEACON_INGEST_URL="$DEAD" sh "$HOOK_SH"
  ms="$("$PY_BIN" -c "print(int(($EPOCHREALTIME-$t0)*1000))")"
  check "22a. the record is written" f1 state=working task=fallback
  [ "$ms" -lt 1000 ] && pass_case "22b. without waiting (${ms} ms)" || fail_case "22b. without waiting" "${ms} ms"
  printf '%s' '{"hook_event_name":"Stop","session_id":"f1","last_assistant_message":"ok"}' | BEACON_INGEST_URL="$INGEST_URL" sh "$HOOK_SH"
  check "22c. the service picks the same session up again" f1 state=waiting reason=phase_done
fi

if [ "$MODE" = http ]; then
  run_case "21. http: only this machine's own JSON events are taken"
  code() { curl -s -o /dev/null -w '%{http_code}' --max-time 5 "$@"; }
  body='{"hook_event_name":"UserPromptSubmit","session_id":"evil","prompt":"x"}'
  c="$(code -H 'Content-Type: text/plain' --data-binary "$body" "$INGEST_URL")"
  [ "$c" = 415 ] && pass_case "21a. a form-style post is refused" || fail_case "21a. a form-style post is refused" "$c"
  c="$(code -H 'Host: evil.example' -H 'Content-Type: application/json' --data-binary "$body" "$INGEST_URL")"
  [ "$c" = 403 ] && pass_case "21b. another Host name is refused" || fail_case "21b. another Host name is refused" "$c"
  c="$(code -X OPTIONS "$INGEST_URL")"
  [ "$c" = 501 ] && pass_case "21c. a browser's preflight gets no permission" || fail_case "21c. a browser's preflight gets no permission" "$c"
  check_absent "21d. none of them wrote a record" "$(sid_file evil)"
  c="$(code -H 'Authorization: Bearer test-token' -H 'Content-Type: application/json' --data-binary "$body" "http://127.0.0.1:$READ_PORT/event/claude")"
  [ "$c" = 501 ] && pass_case "21e. the read listener takes no events" || fail_case "21e. the read listener takes no events" "$c"
  c="$(code -H 'Authorization: Bearer test-token' "http://127.0.0.1:$READ_PORT/sessions")"
  [ "$c" = 200 ] && pass_case "21f. the read listener still serves" || fail_case "21f. the read listener still serves" "$c"
  c="$(code "http://127.0.0.1:$INGEST_PORT/sessions")"
  [ "$c" = 501 ] && pass_case "21g. the ingest listener serves nothing" || fail_case "21g. the ingest listener serves nothing" "$c"
  send '{not json'
  send '{"hook_event_name":"UserPromptSubmit","session_id":"e3","prompt":"x"}'
  check "21h. a broken payload does not stop the listener" e3 state=working
fi

# ============================================================================
# summary
# ============================================================================
echo "mode: $MODE"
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
