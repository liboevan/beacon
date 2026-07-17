#!/usr/bin/env bash
# Beacon hook -- Reasonix adapter.
#
# Part of Beacon's multi-tool architecture (see adapters/TEMPLATE.md):
# translates Reasonix lifecycle events into the tool-agnostic normalized
# envelope that adapters/_lib/beacon-adapter.sh consumes.
#
# Unlike Claude Code (which has a native hook system in settings.json),
# Reasonix is a conversational CLI agent framework with NO built-in
# lifecycle hooks. This adapter is designed for TWO invocation modes:
#
#   Mode 1 - Stdin (event-driven, like all other Beacon adapters):
#     echo '{"op":"turn_start","sid":"my-session","cwd":"/home/user/proj","label":"birkhoff"}' \
#       | ./adapters/reasonix/hook.sh
#
#   Mode 2 - Direct arg (called from a Reasonix skill or wrapper):
#     ./adapters/reasonix/hook.sh turn_start "my-session" "/home/user/proj" "birkhoff" \
#       --task "implement beacon adapter"
#
# NEVER-RAISE CONTRACT: every step is best-effort. All external calls and
# file writes are error-suppressed; the script always `exit 0`. If anything
# below fails, the hook simply produces no status update for that event --
# it never surfaces an error and never leaves anything hanging.

set -euo pipefail

# ---- resolve paths ----------------------------------------------------------
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LIB_DIR="$(cd "$SCRIPT_DIR/../_lib" && pwd)"
STATE_DIR="${TMPDIR:-/tmp}/reasonix-beacon"
mkdir -p "$STATE_DIR" 2>/dev/null || true

source "$LIB_DIR/beacon-adapter.sh"

# ---- debug (best-effort) ----------------------------------------------------
INPUT="${1:-}"
if [ -p /dev/stdin ]; then
  INPUT="$(cat 2>/dev/null)"
fi
beacon_lib_debug_log "$STATE_DIR" "${INPUT:-no-input}"

# ---- resolve sessions dir ---------------------------------------------------
SESSIONS_DIR="${BEACON_LOCAL_SESSIONS_DIR:-$HOME/.beacon/sessions}"
mkdir -p "$SESSIONS_DIR" 2>/dev/null || true
CONFIG_PATH=""

# ---- source/host (v2 protocol) ----------------------------------------------
BEACON_HOST="$(hostname 2>/dev/null || echo unknown)"
BEACON_SOURCE="${BEACON_SOURCE:-reasonix}"

PY_BIN="$(command -v python3 2>/dev/null || echo /usr/bin/python3)"

# ---- Build envelope from either stdin JSON or direct args --------------------
ENVELOPE=""
if [ -p /dev/stdin ] && [ -z "${1:-}" ]; then
  ENVELOPE="$INPUT"
else
  if [ -n "${1:-}" ]; then
    OP="${1:-turn_start}"
    SID="${2:-default}"
    CWD="${3:-$HOME}"
    LABEL="${4:-reasonix}"

    ENVELOPE_JSON="{\"op\":\"$OP\",\"sid\":\"$SID\",\"cwd\":\"$CWD\",\"label\":\"$LABEL\""

    shift 4 2>/dev/null || true
    for ARG in "$@"; do
      case "$ARG" in
        --task=*)
          TASK_VAL="${ARG#*=}"
          ENVELOPE_JSON="$ENVELOPE_JSON,\"raw_task\":$(echo "$TASK_VAL" | "$PY_BIN" -c 'import json,sys; print(json.dumps(sys.stdin.read().strip()))' 2>/dev/null || echo '""')"
          ;;
        --msg=*)
          MSG_VAL="${ARG#*=}"
          ENVELOPE_JSON="$ENVELOPE_JSON,\"raw_last_msg\":$(echo "$MSG_VAL" | "$PY_BIN" -c 'import json,sys; print(json.dumps(sys.stdin.read().strip()))' 2>/dev/null || echo '""')"
          ;;
        --notify-msg=*)
          NOTIFY_VAL="${ARG#*=}"
          ENVELOPE_JSON="$ENVELOPE_JSON,\"notify_msg\":$(echo "$NOTIFY_VAL" | "$PY_BIN" -c 'import json,sys; print(json.dumps(sys.stdin.read().strip()))' 2>/dev/null || echo '""')"
          ;;
        --agent-id=*)
          ENVELOPE_JSON="$ENVELOPE_JSON,\"agent_id\":\"${ARG#*=}\""
          ;;
        --exit-reason=*)
          ENVELOPE_JSON="$ENVELOPE_JSON,\"exit_reason\":\"${ARG#*=}\""
          ;;
        --opaque)
          ENVELOPE_JSON="$ENVELOPE_JSON,\"task_opaque\":true"
          ;;
      esac
    done
    ENVELOPE_JSON="$ENVELOPE_JSON}"
    ENVELOPE="$ENVELOPE_JSON"
  fi
fi

# ---- dispatch to shared lib -------------------------------------------------
if [ -n "$ENVELOPE" ]; then
  OUT=$(beacon_lib_process_event "$ENVELOPE" "$STATE_DIR" "$SESSIONS_DIR" "$CONFIG_PATH" "$BEACON_HOST" "$BEACON_SOURCE")
  if [ -n "$OUT" ]; then
    TITLE="${OUT%%$'\t'*}"
    BODY="${OUT#*$'\t'}"
    echo "beacon: $TITLE - $BODY" >&2
  fi
fi

exit 0
