#!/usr/bin/env bash
# Beacon hook -- Claude Code (WSL) adapter.
#
# Bound to UserPromptSubmit / Notification / Stop / SubagentStart /
# SubagentStop / PreToolUse / PostToolUse / SessionEnd (the middle two of
# those are the v2 wrap-up Pass B keep-alive -- see "touch" in the OP_MAP
# below; SessionEnd is the session-close zombie fix -- see "session_end" in
# the shared engine). This is the ONLY
# tool-aware file in this chain (together
# with hook.ps1, its native-Windows counterpart, and _lib/beacon-adapter.sh's
# `task_opaque`/system-injected-prompt awareness of Claude's own quirk --
# see adapters/claude/README.md for exactly what's Claude-specific here).
# Its whole job: read Claude Code's hook payload, translate it into the
# tool-agnostic normalized envelope adapters/_lib/beacon-adapter.sh expects,
# and hand it off. All of the actual working/waiting/bg_done state machine,
# the sid-file read-merge-write, and the toast mechanism live in
# adapters/_lib/ -- see that directory for the shared spec and
# docs/lamp-semantics.md for the full state-machine documentation.
#
# NEVER-RAISE CONTRACT: every step here is best-effort. All external calls
# and file writes are error-suppressed; the script always `exit 0`. If
# anything below fails, the hook simply produces no status update / no toast
# for that event -- it never surfaces an error to Claude Code and never
# leaves the process hanging.
#
# --- v2 Phase 1: sid-file write location (BEACON_TRANSPORT) -----------------
# Default ("local"): write to a directory on THIS (WSL) host --
# $BEACON_LOCAL_SESSIONS_DIR, defaulting to $HOME/.beacon/sessions -- so that
# beacon-serve (running on the same host) can read it without ever crossing
# filesystems. BEACON_TRANSPORT=windows-mount restores the v1 behavior
# (write to the Windows-mounted sessions dir instead) as a still-supported
# fallback. See adapters/_lib/beacon-adapter.sh's beacon_lib_setup_transport
# and docs/event-schema.md "sid-file write location" for the full story.

input=$(cat 2>/dev/null)
state_dir="${TMPDIR:-/tmp}/claude-beacon"
mkdir -p "$state_dir" 2>/dev/null

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LIB_DIR="$(cd "$SCRIPT_DIR/../_lib" && pwd)"
# shellcheck source=../_lib/beacon-adapter.sh
source "$LIB_DIR/beacon-adapter.sh"

# --- debug log (best-effort, never fatal) -----------------------------------
beacon_lib_debug_log "$state_dir" "$input"

# --- resolve sessions_dir / config_path for this invocation ------------------
beacon_lib_setup_transport "$state_dir"
sessions_dir="$BEACON_SESSIONS_DIR_RESOLVED"
config_path="$BEACON_CONFIG_PATH_RESOLVED"

# --- source/host (v2 protocol additions -- see docs/architecture-v2.md) -----
beacon_host="$(hostname 2>/dev/null || echo unknown)"
beacon_source="${BEACON_SOURCE:-claude}"

PY_BIN="$(command -v python3 2>/dev/null || echo /usr/bin/python3)"

# ---------------------------------------------------------------------------
# Translate Claude Code's own hook payload into the shared normalized
# envelope (see adapters/_lib/beacon-adapter.sh "The normalized envelope").
# This is the ONLY place Claude Code's own field names (hook_event_name,
# session_id, cwd, agent_type, prompt, message, last_assistant_message,
# agent_id, exit_reason) and quirks (the <task-notification> system-injected
# prompt marker list) are read -- see adapters/claude/README.md.
# ---------------------------------------------------------------------------
export CC_INPUT="$input"
envelope=$("$PY_BIN" - <<'PY' 2>>"$state_dir/debug.log"
import json, os, sys

try:
    d = json.loads(os.environ.get("CC_INPUT", "") or "{}")
except Exception as e:
    print("beacon: bad payload json:", e, file=sys.stderr)
    sys.exit(0)

if not isinstance(d, dict):
    sys.exit(0)

event = d.get("hook_event_name", "")

# Claude Code's 8 hook events -> the shared lib's ops. PreToolUse/PostToolUse
# both map to the generic "touch" keep-alive op (v2 wrap-up Pass B -- see
# adapters/_lib/beacon_adapter_engine.py's own "touch" handler and
# adapters/claude/README.md "Keep-alive"): a long "working" turn is long
# because it's calling tools, so re-stamping `ts` on every tool call keeps a
# genuinely-active session fresh without any background process, without
# ever fabricating a state transition (touch only ever re-stamps `ts` on
# whatever state already on file). SessionEnd maps to "session_end" -- the
# closed-session zombie fix: a session that's gone should contribute to no
# lamp at all, see adapters/_lib/beacon_adapter_engine.py's own
# "session_end" handler.
OP_MAP = {
    "UserPromptSubmit": "turn_start",
    "Notification": "notify",
    "Stop": "turn_end",
    "SubagentStart": "subagent_start",
    "SubagentStop": "subagent_stop",
    "PreToolUse": "touch",
    "PostToolUse": "touch",
    "SessionEnd": "session_end",
}
op = OP_MAP.get(event)
if not op:
    # Any other event -- silently ignored (never-raise contract; matches
    # the legacy hook, which only ever branched on these five).
    sys.exit(0)

# `session_id` mirrors the legacy hook's own default rule EXACTLY: only
# "default" when the key is absent, not when it's present-but-empty.
sid = d.get("session_id", "default")
cwd = (d.get("cwd", "") or "").rstrip("/")
proj = os.path.basename(cwd) or "claude"

# --- `who`-label discriminator (before the shared lib appends #<sid tail>) --
agent = (d.get("agent_type") or "").strip()
label = agent or proj

# --- system-injected / non-user prompt detection (Claude-only quirk) -------
# Claude Code delivers certain harness-internal wakeups (e.g. background
# task-completion notifications) as a UserPromptSubmit event whose `prompt`
# is NOT something the user typed -- it's harness/system text (confirmed
# example: it literally starts with "<task-notification>\n<task-id>...").
# If that's allowed through as `raw_task`, the widget's tooltip shows noise
# like "<task-notification> <task_id>" instead of the last real prompt.
# Setting task_opaque=True tells the shared lib to preserve whatever `task`
# is already on file instead. See adapters/claude/README.md.
SYSTEM_PROMPT_MARKERS = (
    "<task-notification",
    "<system-reminder",
    "[system notification",
    "not user input",  # substring match, not a prefix -- see below
)


def _is_system_prompt(p):
    stripped = (p or "").lstrip()
    low = stripped.lower()
    for marker in SYSTEM_PROMPT_MARKERS:
        if marker == "not user input":
            if marker in low:
                return True
        elif low.startswith(marker):
            return True
    return False


envelope = {"op": op, "sid": sid, "cwd": cwd, "label": label}

# --- pid liveness (v2 wrap-up -- see docs/event-schema.md "pid"/"pid_start"
# and serve/beacon_serve.py's reaper). Walks /proc ancestry from THIS
# process (the python interpreter running this heredoc) up through
# beacon-adapter.sh -> hook.sh -> the owning `claude` process, so
# beacon-serve can later tell whether that `claude` process is still alive
# and drop a `working` record whose owner has died/been suspended instead of
# pinning the green lamp for up to working_max_minutes. Linux/WSL-only (reads
# /proc); best-effort and silent on any failure -- never-raise contract, this
# only ever omits the two keys below, it never raises out of this block.
def _find_claude_ancestor():
    if not os.path.isdir("/proc"):
        return None, None
    pid = os.getpid()
    for _ in range(64):  # generous bound against a pathological /proc chain
        if pid <= 1:
            return None, None
        try:
            with open(f"/proc/{pid}/comm") as f:
                comm = f.read().strip()
        except Exception:
            return None, None
        try:
            with open(f"/proc/{pid}/stat") as f:
                stat_raw = f.read()
            # comm can itself contain ')'/spaces -- split on the LAST ')' to
            # reliably reach the fixed-format fields after it (state, ppid,
            # ..., starttime). state=index0/field3, ppid=index1/field4,
            # starttime=index19/field22 (fields are 1-based; state is field 3).
            after = stat_raw.rsplit(")", 1)[1].split()
        except Exception:
            return None, None
        if comm == "claude":
            try:
                return pid, str(after[19])
            except Exception:
                return pid, None
        try:
            pid = int(after[1])
        except Exception:
            return None, None
    return None, None


try:
    _claude_pid, _claude_pid_start = _find_claude_ancestor()
    if _claude_pid is not None:
        envelope["session_pid"] = _claude_pid
        if _claude_pid_start is not None:
            envelope["session_pid_start"] = _claude_pid_start
except Exception:
    pass

if op == "turn_start":
    prompt = (d.get("prompt") or "").strip()
    envelope["raw_task"] = prompt
    envelope["task_opaque"] = _is_system_prompt(prompt)
elif op == "notify":
    # Claude Code's own default message text when the payload doesn't
    # carry one -- a Claude-specific default, so it's applied here rather
    # than in the tool-agnostic shared engine.
    envelope["notify_msg"] = d.get("message") or "Claude needs your input"
elif op == "turn_end":
    envelope["raw_last_msg"] = d.get("last_assistant_message") or ""
elif op == "subagent_start":
    envelope["agent_id"] = str(d.get("agent_id") or "").strip()
elif op == "subagent_stop":
    envelope["agent_id"] = str(d.get("agent_id") or "").strip()
    envelope["exit_reason"] = str(d.get("exit_reason") or "").strip().lower()

print(json.dumps(envelope))
PY
)

if [ -n "$envelope" ]; then
  out=$(beacon_lib_process_event "$envelope" "$state_dir" "$sessions_dir" "$config_path" "$beacon_host" "$beacon_source")
  if [ -n "$out" ]; then
    TITLE="${out%%$'\t'*}"
    BODY="${out#*$'\t'}"
    beacon_lib_fire_toast "$TITLE" "$BODY" "$state_dir"
  fi
fi

exit 0
