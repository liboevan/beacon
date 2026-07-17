#!/usr/bin/env bash
# Beacon hook — Claude Code (WSL) -> per-session status file + optional Windows toast.
#
# Bound to UserPromptSubmit / Notification / Stop / SubagentStart / SubagentStop.
# Fires a WinRT toast (using the `who` discriminator below) and writes a
# per-session JSON status file that the Windows widget
# (windows/beacon-widget/) polls. That per-sid file is the ONLY contract
# between the hook and the widget — see docs/event-schema.md "The
# per-session sid file (the contract)".
#
# --- The 3-state lamp semantics ---------------------------------------------
# Per MAIN session (keyed by session_id), the hook tracks two bits of
# internal state (never exposed to the widget directly, just used to decide
# what to write to the sid file):
#   - main_turn: "working" after UserPromptSubmit, "ended" after Stop.
#   - active subagent count: SubagentStart adds (by agent_id), SubagentStop
#     removes. See "agents/<sid>.json" below.
#
# The sid file's "state" field is always exactly ONE of:
#   - "working"  (widget renders green) -- main_turn=="working", OR
#     active subagent count > 0.
#   - "waiting"  (widget renders red)   -- main_turn=="ended" AND count==0
#     (your turn to respond); also set on a Notification whenever
#     main_turn=="working" (a genuine mid-turn input/permission request --
#     see the Notification row below, this fires REGARDLESS of subagent
#     count), or when main_turn=="ended" AND count==0 (an idle "waiting for
#     input" nudge with nothing running).
#   - "bg_done"  (widget renders amber) -- the moment the LAST subagent
#     finishes (SubagentStop brings count to 0) while main_turn=="ended": a
#     background completion. Persists until the next UserPromptSubmit
#     (-> working) or staleness (widget-side cutoff) -- and, notably, is NOT
#     cleared by an idle Notification (see the Notification row below).
#
# Transition table:
#   UserPromptSubmit -> working (clears any waiting/bg_done)
#   Stop             -> working if count>0, else waiting
#   Notification     -> if the sid file's CURRENT state is already bg_done,
#                        left UNCHANGED (an idle "waiting for input"
#                        Notification firing after a background completion
#                        must not demote the more-informative amber signal
#                        back down to red -- see "bg_done persists through
#                        idle notifications" below). Otherwise: if
#                        main_turn=="working" (Claude is mid-turn and
#                        genuinely blocked on a choice/permission from the
#                        user) -> waiting, REGARDLESS of active-subagent
#                        count -- a genuine input request always shows red,
#                        even with a background subagent still running.
#                        Else (main_turn=="ended", i.e. this is an idle
#                        "waiting for input" nudge after the turn already
#                        ended, not a real mid-turn ask) -> waiting if
#                        count==0, else working (a subagent is still
#                        chugging away, so the work isn't actually done yet
#                        -- green, not a false red).
#   SubagentStart     -> count++; state stays working
#   SubagentStop      -> count--; bg_done if count==0 AND main ended, else
#                        working. exit_reason=="error" is, for now, treated
#                        the same as a normal completion (bg_done) -- a
#                        distinct error->red/waiting signal is a future
#                        enhancement, not implemented here.
#   (bg_done wins over waiting after a background completion -- this falls
#   out naturally from event ordering: Stop with count==0 writes waiting,
#   and a subsequent SubagentStop that drains the last active subagent
#   writes bg_done, overwriting it.)
#
#   bg_done persists through idle notifications: once a session reaches
#   bg_done, Claude Code's own ~60s idle "waiting for input" Notification
#   would otherwise fire and (via the count==0 -> waiting branch above)
#   silently demote amber back to red, discarding "a background task
#   completed" in favor of the less-informative "nothing is running" signal.
#   The Notification handler now checks the sid file's current state FIRST
#   and short-circuits (no write at all) when it's bg_done. bg_done still
#   clears normally on UserPromptSubmit/SubagentStart (-> working), Stop, or
#   staleness (widget-side cutoff) -- only the idle-Notification demotion
#   path is suppressed.
#
# NEVER-RAISE CONTRACT: every step here is best-effort. All external calls and
# file writes are error-suppressed; the script always `exit 0`. If anything
# below fails, the hook simply produces no status update / no toast for that
# event -- it never surfaces an error to Claude Code and never leaves the
# process hanging.

input=$(cat 2>/dev/null)
state_dir="${TMPDIR:-/tmp}/claude-beacon"
mkdir -p "$state_dir" 2>/dev/null

# --- debug log (best-effort, never fatal) -----------------------------------
{
  printf '%s | ' "$(date '+%H:%M:%S' 2>/dev/null)"
  printf '%s\n' "$input"
} >>"$state_dir/debug.log" 2>/dev/null

# ---------------------------------------------------------------------------
# Resolve the Windows profile dir (once, then cache) so we know where to write
# C:\Users\<user>\.beacon\sessions\<sid>.json from WSL. Never hardcode a user.
# ---------------------------------------------------------------------------
cache_file="$state_dir/winprofile.cache"
win_profile_wsl=""
if [ -s "$cache_file" ]; then
  win_profile_wsl="$(cat "$cache_file" 2>/dev/null)"
fi
if [ -z "$win_profile_wsl" ] || [ ! -d "$win_profile_wsl" ]; then
  win_profile_raw="$(cmd.exe /c "echo %USERPROFILE%" 2>/dev/null | tr -d '\r\n')"
  if [ -z "$win_profile_raw" ]; then
    win_profile_raw="$(powershell.exe -NoProfile -Command '$env:USERPROFILE' 2>/dev/null | tr -d '\r\n')"
  fi
  if [ -n "$win_profile_raw" ]; then
    win_profile_wsl="$(wslpath -u "$win_profile_raw" 2>/dev/null)"
  fi
  # cache whatever we resolved (even empty is fine -- we just re-resolve next time)
  if [ -n "$win_profile_wsl" ]; then
    printf '%s' "$win_profile_wsl" >"$cache_file" 2>/dev/null
  fi
fi

# If we truly can't resolve a Windows profile (e.g. not actually under WSL,
# or interop disabled), fail soft: skip the sid-file write, still allow the
# toast path to attempt (it will itself no-op harmlessly if powershell.exe
# isn't reachable).
sessions_dir=""
config_path=""
if [ -n "$win_profile_wsl" ]; then
  sessions_dir="$win_profile_wsl/.beacon/sessions"
  config_path="$win_profile_wsl/.beacon/config.json"
  mkdir -p "$sessions_dir" 2>/dev/null
fi

# ---------------------------------------------------------------------------
# python3 does the JSON work: parse the hook payload, read-merge-write the
# sid's status file, track per-session main_turn/subagent-count state (see
# "The 3-state lamp semantics" above), and decide whether/what to toast. Prints
# "TITLE<TAB>BODY" on stdout when a toast should fire (empty => no toast).
# ---------------------------------------------------------------------------
PY_BIN="$(command -v python3 2>/dev/null || echo /usr/bin/python3)"
export CC_INPUT="$input"
export BEACON_SESSIONS_DIR="$sessions_dir"
export BEACON_CONFIG_PATH="$config_path"
export BEACON_STATE_DIR="$state_dir"
out=$("$PY_BIN" - <<'PY' 2>>"$state_dir/debug.log"
import sys, json, os, time, fcntl

def eprint(*a):
    try:
        print(*a, file=sys.stderr)
    except Exception:
        pass

try:
    d = json.loads(os.environ.get("CC_INPUT", "") or "{}")
except Exception as e:
    eprint("beacon: bad payload json:", e)
    sys.exit(0)

event = d.get("hook_event_name", "")
sid   = d.get("session_id", "default")
cwd   = (d.get("cwd", "") or "").rstrip("/")
proj  = os.path.basename(cwd) or "claude"

# --- `who` discriminator -----------------------------------------------------
agent = (d.get("agent_type") or "").strip()
label = agent or proj
sid_tag = sid[-4:] if sid and sid != "default" else ""
who = f"{label} #{sid_tag}" if sid_tag else label

def snip(s, n=110):
    s = " ".join(str(s or "").split())
    return (s[: n - 1] + "…") if len(s) > n else s

# --- toast config (default: red only) ---------------------------------------
# config.json ships (and the widget's first-run write produces) a fully
# commented JSONC template -- see beacon.config.example.json /
# BeaconConfig.ConfigTemplateJson -- so plain json.load would throw on the
# "//" comments and silently fall back to "red" via the except below,
# ignoring whatever toast level the user actually has set until something
# else (a drag, a Mode switch) strips the comments back out via the widget's
# own read-modify-write. _strip_jsonc keeps this read in sync with the
# widget's comment/trailing-comma tolerance so "toast" is honored immediately
# even on an untouched first-run file.
def _strip_jsonc(text):
    lines = []
    for line in text.splitlines():
        idx = line.find("//")
        lines.append(line[:idx] if idx != -1 else line)
    import re as _re
    return _re.sub(r",(\s*[}\]])", r"\1", "\n".join(lines))

toast_level = "red"
cfg_path = os.environ.get("BEACON_CONFIG_PATH") or ""
if cfg_path and os.path.exists(cfg_path):
    try:
        with open(cfg_path) as f:
            cfg = json.loads(_strip_jsonc(f.read()))
        lvl = str(cfg.get("toast", toast_level)).strip().lower()
        if lvl in ("red", "all", "off"):
            toast_level = lvl
    except Exception:
        pass
# env var override always wins (handy for one-off testing)
env_toast = os.environ.get("BEACON_TOAST")
if env_toast and env_toast.strip().lower() in ("red", "all", "off"):
    toast_level = env_toast.strip().lower()

# --- sid status file (the contract) -----------------------------------------
sessions_dir = os.environ.get("BEACON_SESSIONS_DIR") or ""
sid_file = os.path.join(sessions_dir, f"{sid}.json") if sessions_dir else ""

def load_existing():
    if not sid_file or not os.path.exists(sid_file):
        return {}
    try:
        with open(sid_file) as f:
            return json.load(f)
    except Exception:
        return {}

def write_sid(state, task=None, msg=None, identity=True):
    # identity=False (used by SubagentStart/SubagentStop) preserves the
    # existing who/cwd rather than overwriting them from this event's
    # payload -- a subagent event's own agent_type/cwd describe the
    # SUBAGENT, not the parent session, so they must never clobber the
    # parent session's identity in the sid file.
    if not sessions_dir:
        return
    rec = load_existing()
    rec["sid"] = sid
    if identity:
        rec["who"] = who
        rec["cwd"] = cwd
    else:
        rec.setdefault("who", who)
        rec.setdefault("cwd", cwd)
    rec["state"] = state
    rec["ts"] = int(time.time())
    if task is not None:
        rec["task"] = task
    elif "task" not in rec:
        rec["task"] = ""
    if msg is not None:
        rec["msg"] = msg
    elif "msg" not in rec:
        rec["msg"] = ""
    try:
        tmp = sid_file + ".tmp"
        with open(tmp, "w") as f:
            json.dump(rec, f)
        os.replace(tmp, sid_file)  # atomic on same filesystem -- safe against the widget's poll
    except Exception as e:
        eprint("beacon: sid write failed:", e)

def emit(title, body):
    body = " ".join(str(body).split())
    print(f"{title}\t{body}")

# ---------------------------------------------------------------------------
# Internal per-main-session tracking (main_turn + active subagent count).
# Lives entirely on the WSL/Linux side (state_dir), separate from the sid
# file written to Windows -- this is hook-private bookkeeping, not part of
# the widget's contract. Guarded with an flock so a burst of concurrent
# SubagentStart/SubagentStop invocations (plausible when several subagents
# start/finish close together) can't lose an increment/decrement to a race.
# ---------------------------------------------------------------------------
state_dir_env = os.environ.get("BEACON_STATE_DIR") or ""
agents_dir = os.path.join(state_dir_env, "agents") if state_dir_env else ""

def _agent_state_paths(sid):
    safe = sid or "default"
    return (os.path.join(agents_dir, f"{safe}.json"), os.path.join(agents_dir, f"{safe}.lock"))

def _load_agent_state(path):
    default = {"main_turn": "ended", "agents": [], "anon": 0}
    if not path or not os.path.exists(path):
        return default
    try:
        with open(path) as f:
            st = json.load(f)
        if not isinstance(st, dict):
            return default
        st.setdefault("main_turn", "ended")
        st.setdefault("agents", [])
        st.setdefault("anon", 0)
        if not isinstance(st["agents"], list):
            st["agents"] = []
        if not isinstance(st["anon"], int) or st["anon"] < 0:
            st["anon"] = 0
        return st
    except Exception:
        return default

def _save_agent_state(path, st):
    try:
        tmp = path + ".tmp"
        with open(tmp, "w") as f:
            json.dump(st, f)
        os.replace(tmp, path)
    except Exception as e:
        eprint("beacon: agent-state write failed:", e)

def with_agent_state(sid, mutate):
    """Load, lock, mutate(state)->state, save. mutate must be pure/best-effort;
    any exception inside is swallowed (never-raise contract) and the
    pre-mutation state is left in place."""
    if not agents_dir:
        return _load_agent_state(None)
    try:
        os.makedirs(agents_dir, exist_ok=True)
    except Exception:
        pass
    state_path, lock_path = _agent_state_paths(sid)
    fd = None
    try:
        fd = os.open(lock_path, os.O_CREAT | os.O_RDWR, 0o644)
        fcntl.flock(fd, fcntl.LOCK_EX)
        st = _load_agent_state(state_path)
        st = mutate(st)
        _save_agent_state(state_path, st)
        return st
    except Exception as e:
        eprint("beacon: agent-state lock/mutate failed:", e)
        return _load_agent_state(state_path)
    finally:
        if fd is not None:
            try:
                fcntl.flock(fd, fcntl.LOCK_UN)
            except Exception:
                pass
            try:
                os.close(fd)
            except Exception:
                pass

def _count(st):
    return len(st.get("agents", [])) + max(0, int(st.get("anon", 0) or 0))

# --- system-injected / non-user prompt detection ----------------------------
# Claude Code delivers certain harness-internal wakeups (e.g. background
# task-completion notifications) as a UserPromptSubmit event whose `prompt`
# is NOT something the user typed -- it's harness/system text (confirmed
# example: it literally starts with "<task-notification>\n<task-id>..."). If
# that's allowed to overwrite `task`, the widget's tooltip shows noise like
# "<task-notification> <task_id>" instead of the last real prompt. Detect
# these and, if matched, leave `task` alone (write_sid(task=None) preserves
# whatever was already on file) -- state still becomes "working" (the
# session genuinely is processing the wake), just the label isn't polluted.
#
# Small, clearly-commented list so it's easy to extend as new
# system-injected prompt shapes turn up.
SYSTEM_PROMPT_MARKERS = (
    "<task-notification",
    "<system-reminder",
    "[system notification",
    "not user input",  # substring match, not a prefix -- see _is_system_prompt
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

if event == "UserPromptSubmit":
    prompt = (d.get("prompt") or "").strip()
    system_injected = _is_system_prompt(prompt)
    task = None if system_injected else " ".join(prompt.split())[:40]

    def _mark_working(st):
        st["main_turn"] = "working"
        return st
    with_agent_state(sid, _mark_working)

    write_sid("working", task=task, msg="")
    # UserPromptSubmit never toasts
    sys.exit(0)

if event == "Notification":
    msg = d.get("message") or "Claude needs your input"
    # bg_done must never be demoted by an idle Notification: if the sid
    # file's CURRENT state is already bg_done (amber -- "come look, a
    # background task finished"), leave it completely unchanged. Without
    # this check, Claude Code's own ~60s idle "waiting for input"
    # Notification would fall through to the count==0 -> waiting branch
    # below and silently flip amber back to red, discarding the
    # more-informative "background completion" signal.
    existing = load_existing()
    if existing.get("state") == "bg_done":
        if toast_level in ("red", "all"):
            emit(f"⏳ {who} — input needed", msg)
        sys.exit(0)
    # Read-only (no lock, no mutation) -- Notification doesn't touch
    # main_turn or the subagent set, only observes them.
    state_path, _ = _agent_state_paths(sid)
    st = _load_agent_state(state_path)
    count = _count(st)
    main_turn = st.get("main_turn", "ended")
    if main_turn == "working":
        # A genuine mid-turn input/permission request -- Claude is still
        # inside the main turn and is blocked on the user right now. This is
        # always red, regardless of whether a background subagent happens
        # to be running at the same time: the subagent isn't what the user
        # needs to look at, THIS is.
        new_state = "waiting"
    else:
        # main_turn == "ended": this is an idle "waiting for input" nudge
        # firing after the turn already ended, not a genuine mid-turn ask --
        # mirrors Stop's own count check. A subagent still running means the
        # work is still in progress (green, not a false red); nothing
        # running means it's genuinely your turn (red).
        new_state = "waiting" if count == 0 else "working"
    write_sid(new_state)  # keep existing task/msg, don't touch internal main_turn/count
    if toast_level in ("red", "all"):
        emit(f"⏳ {who} — input needed", msg)
    sys.exit(0)

if event == "Stop":
    last = snip(d.get("last_assistant_message"))

    def _mark_ended(st):
        st["main_turn"] = "ended"
        return st
    st = with_agent_state(sid, _mark_ended)
    count = _count(st)

    new_state = "working" if count > 0 else "waiting"
    write_sid(new_state, msg=last)  # keep existing task
    if toast_level == "all":
        emit(f"✅ {who} — done", last or "Task finished")
    sys.exit(0)

if event == "SubagentStart":
    agent_id = str(d.get("agent_id") or "").strip()

    def _add(st):
        if agent_id:
            if agent_id not in st["agents"]:
                st["agents"].append(agent_id)
        else:
            st["anon"] = int(st.get("anon", 0) or 0) + 1
        return st
    with_agent_state(sid, _add)

    # count is now >=1 by construction -- state stays/becomes working.
    write_sid("working", identity=False)
    sys.exit(0)

if event == "SubagentStop":
    agent_id = str(d.get("agent_id") or "").strip()
    exit_reason = str(d.get("exit_reason") or "").strip().lower()

    def _remove(st):
        if agent_id and agent_id in st["agents"]:
            st["agents"].remove(agent_id)
        elif st.get("anon", 0) and int(st["anon"]) > 0:
            # No agent_id on this event, or an unrecognized/already-removed
            # id (e.g. hook was only just wired mid-session) -- best-effort:
            # consume one anonymous slot rather than go negative.
            st["anon"] = int(st["anon"]) - 1
        return st
    st = with_agent_state(sid, _remove)
    count = _count(st)
    main_turn = st.get("main_turn", "ended")

    # exit_reason == "error": for now treated identically to a normal
    # completion (bg_done). A distinct error -> red/waiting signal is a
    # future enhancement, intentionally not implemented here.
    if count == 0 and main_turn == "ended":
        write_sid("bg_done", identity=False)
    else:
        write_sid("working", identity=False)
    sys.exit(0)
PY
)
rc=$?

if [ -n "$out" ]; then
  TITLE="${out%%$'\t'*}"
  BODY="${out#*$'\t'}"
  export CC_TITLE="$TITLE" CC_BODY="$BODY" WSLENV="CC_TITLE:CC_BODY"
  # Native Windows 10/11 toast via WinRT. Run foreground (not backgrounded):
  # Claude Code reaps a hook's detached children the instant the hook
  # returns, so a backgrounded toast can get killed before Show() runs.
  powershell.exe -NoProfile -WindowStyle Hidden -Command '
  [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime] | Out-Null;
  [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom, ContentType=WindowsRuntime] | Out-Null;
  $appId = "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe";
  $template = @"
<toast>
  <visual><binding template="ToastGeneric">
    <text>$env:CC_TITLE</text>
    <text>$env:CC_BODY</text>
  </binding></visual>
</toast>
"@;
  $xml = New-Object Windows.Data.Xml.Dom.XmlDocument;
  $xml.LoadXml($template);
  $toast = New-Object Windows.UI.Notifications.ToastNotification $xml;
  [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show($toast);
  ' >>"$state_dir/ps.log" 2>&1
fi

exit 0
