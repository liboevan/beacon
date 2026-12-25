"""Claude Code hook payload -> Beacon's normalized envelope.

This is the ONLY place Claude Code's own field names (hook_event_name,
session_id, cwd, agent_type, prompt, message, last_assistant_message,
agent_id, exit_reason, session_title, notification_type, background_tasks,
tool_*) and quirks (the system-injected prompt markers, the session registry)
are read -- see adapters/claude/README.md. The envelope it returns is the
contract described in adapters/_lib/beacon-adapter.sh.

Two callers share it, so both follow the same rules:

- adapters/claude/hook.py, run by Claude Code as a command hook. It is a
  child of the `claude` process, so `HookFacts` reads that process from its
  own ancestry and environment.
- beacon-serve's ingest listener, which Claude Code's HTTP hooks post to. No
  process of the session is at hand there, so `RegistryFacts` finds the
  `claude` process through Claude Code's session registry and reads its
  environment from /proc.

Never raises: `translate` returns None for a payload it cannot use.
"""
import json
import os
import threading
import time

# Claude Code's 8 hook events -> the shared engine's ops. PreToolUse and
# PostToolUse both map to "touch": a long "working" turn is long because it is
# calling tools, so re-stamping `ts` on every tool call keeps an active session
# fresh without a background process. The same calls show when the user is
# asked something and when a prompt has been answered. SessionEnd maps to
# "session_end": a closed session lights no lamp.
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

# Claude Code delivers certain harness-internal wakeups (e.g. background
# task-completion notifications) as a UserPromptSubmit event whose `prompt`
# is NOT something the user typed. Let through as the task, the widget would
# show "<task-notification> <task_id>" instead of the last real prompt, so
# these set task_opaque and the engine keeps the task already on file.
SYSTEM_PROMPT_MARKERS = (
    "<task-notification",
    "<system-reminder",
    "[system notification",
    "<agent-message",
    "another claude session sent a message",
    "not user input",  # substring match, not a prefix -- see below
)

_SID_CHARS = frozenset("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-")


def _is_system_prompt(p):
    low = (p or "").lstrip().lower()
    for marker in SYSTEM_PROMPT_MARKERS:
        if marker == "not user input":
            if marker in low:
                return True
        elif low.startswith(marker):
            return True
    return False


def _valid_sid(sid):
    # The sid becomes a file name. Over the ingest listener it comes from
    # whoever can reach the port.
    return isinstance(sid, str) and len(sid) <= 128 and not sid.startswith(".") and all(c in _SID_CHARS for c in sid)


def _stat_fields(pid):
    """/proc/<pid>/stat after the comm field: index 0 = state, 1 = ppid,
    19 = starttime. comm can itself contain ')' and spaces, hence the split on
    the LAST ')'."""
    with open(f"/proc/{pid}/stat") as f:
        return f.read().rsplit(")", 1)[1].split()


def _registry_root():
    return os.environ.get("CLAUDE_CONFIG_DIR") or os.path.expanduser("~/.claude")


# --- facts about the session's own process ----------------------------------
# pid/pid_start let beacon-serve tell whether the `claude` process is still
# alive (docs/serve.md "Pid-liveness reaper"); the zellij session/pane and the
# distro are where the widget jumps to (docs/attention-queue.md). Linux/WSL
# only; every lookup is best-effort and only ever omits its keys.
class HookFacts:
    """For a command hook: this process is a descendant of `claude`."""

    def process(self, sid):
        if not os.path.isdir("/proc"):
            return None, None
        pid = os.getpid()
        for _ in range(64):  # generous bound against a pathological /proc chain
            if pid <= 1:
                return None, None
            try:
                with open(f"/proc/{pid}/comm") as f:
                    comm = f.read().strip()
                after = _stat_fields(pid)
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

    def environ(self, pid):
        return os.environ


class RegistryFacts:
    """For a long-lived service: find the session's `claude` process in Claude
    Code's session registry (<config dir>/sessions/<pid>.json, one file per
    running process, naming its sessionId). The registry is private to Claude
    Code; anything unexpected in it means "not found", and the record then
    simply carries no pid, name or jump target."""

    MISS_TTL = 5.0  # seconds before a session that was not found is looked up again

    def __init__(self):
        self._lock = threading.Lock()
        self._found = {}  # sid -> (pid, pid_start)
        self._missed = {}  # sid -> time of the last failed scan
        self._environ = {}  # (pid, pid_start) -> the few variables used

    def _alive(self, pid, start):
        try:
            return str(_stat_fields(pid)[19]) == start
        except Exception:
            return False

    def _scan(self):
        found = {}
        directory = os.path.join(_registry_root(), "sessions")
        try:
            names = os.listdir(directory)
        except Exception:
            return found
        for name in names:
            stem = name[:-5] if name.endswith(".json") else ""
            if not stem.isdigit() or not os.path.isdir(f"/proc/{stem}"):
                continue  # files of dead processes are left behind; skip them unread
            try:
                with open(os.path.join(directory, name), encoding="utf-8") as f:
                    reg = json.load(f)
                sid = reg.get("sessionId")
                if isinstance(sid, str) and sid:
                    found[sid] = (int(stem), str(_stat_fields(stem)[19]))
            except Exception:
                continue
        return found

    def process(self, sid):
        if not os.path.isdir("/proc"):
            return None, None
        with self._lock:
            hit = self._found.get(sid)
            if hit and self._alive(*hit):
                return hit
            now = time.monotonic()
            if now - self._missed.get(sid, -1e9) < self.MISS_TTL:
                return None, None
            self._found = self._scan()
            self._environ = {k: v for k, v in self._environ.items() if k in self._found.values()}
            hit = self._found.get(sid)
            if hit:
                self._missed.pop(sid, None)
                return hit
            if len(self._missed) > 4096:
                self._missed.clear()
            self._missed[sid] = now
            return None, None

    def environ(self, pid):
        if pid is None:
            return {}
        with self._lock:
            key = next((v for v in self._found.values() if v[0] == pid), None)
            if key in self._environ:
                return self._environ[key]
        env = {}
        try:
            with open(f"/proc/{pid}/environ", "rb") as f:
                for item in f.read().split(b"\0"):
                    k, _, v = item.partition(b"=")
                    if k in (b"ZELLIJ_SESSION_NAME", b"ZELLIJ_PANE_ID", b"WSL_DISTRO_NAME"):
                        env[k.decode()] = v.decode("utf-8", "replace")
        except Exception:
            pass
        if key:
            with self._lock:
                self._environ[key] = env
        return env


def _session_name(d, sid, pid):
    # Claude Code's session registry first: it has a /rename that
    # session_title does not carry. A "derived" name is only a placeholder.
    try:
        with open(os.path.join(_registry_root(), "sessions", f"{pid}.json"), encoding="utf-8") as f:
            reg = json.load(f)
        if reg.get("sessionId") == sid and reg.get("nameSource") != "derived" and reg.get("name"):
            return str(reg["name"]).strip()
    except Exception:
        pass
    title = (d.get("session_title") or "").strip()
    if title:
        return title
    try:
        with open(f"/proc/{pid}/cmdline") as f:
            argv = f.read().split("\0")
        return argv[argv.index("--name") + 1].strip()
    except Exception:
        return ""


def _running(d, exclude=""):
    """(subagent ids, count of other tasks) still running, or (None, 0) when
    this Claude Code version does not send background_tasks."""
    tasks = d.get("background_tasks")
    if not isinstance(tasks, list):
        return None, 0
    live = [t for t in tasks if isinstance(t, dict) and t.get("status") == "running" and t.get("id") != exclude]
    agents = [str(t.get("id")) for t in live if t.get("type") == "subagent"]
    return agents, len(live) - len(agents)


def translate(d, facts):
    """One Claude Code hook payload (already parsed) -> envelope, or None."""
    try:
        return _translate(d, facts)
    except Exception:
        return None


def _translate(d, facts):
    if not isinstance(d, dict):
        return None
    event = d.get("hook_event_name", "")
    op = OP_MAP.get(event)
    if not op:
        return None  # any other event is ignored

    # Only "default" when the key is absent, not when it is present but empty.
    sid = d.get("session_id", "default")
    if not _valid_sid(sid):
        return None
    cwd = (d.get("cwd", "") or "").rstrip("/")
    proj = os.path.basename(cwd) or "claude"

    # `who`-label discriminator (the engine appends " #<sid tail>").
    agent = (d.get("agent_type") or "").strip()
    envelope = {"op": op, "sid": sid, "cwd": cwd, "label": agent or proj}

    pid = None
    try:
        pid, pid_start = facts.process(sid)
        if pid is not None:
            envelope["session_pid"] = pid
            if pid_start is not None:
                envelope["session_pid_start"] = pid_start
    except Exception:
        pid = None

    # Attention-queue fields: the row's name and where its pane is.
    if op in ("turn_start", "turn_end"):
        name = _session_name(d, sid, pid)
        if name:
            envelope["name"] = name
        try:
            env = facts.environ(pid)
        except Exception:
            env = {}
        envelope["zellij_session"] = env.get("ZELLIJ_SESSION_NAME", "")
        envelope["zellij_pane"] = env.get("ZELLIJ_PANE_ID", "")
        envelope["distro"] = env.get("WSL_DISTRO_NAME", "")

    if op == "turn_start":
        prompt = (d.get("prompt") or "").strip()
        envelope["raw_task"] = prompt[:2000]  # only the first ~40 chars are kept
        envelope["task_opaque"] = _is_system_prompt(prompt)
    elif op == "notify":
        # Claude Code's own default message text when the payload carries none.
        envelope["notify_msg"] = d.get("message") or "Claude needs your input"
        envelope["notify_kind"] = {"permission_prompt": "permission", "idle_prompt": "idle"}.get(
            d.get("notification_type"), "")
    elif op == "turn_end":
        last_msg = d.get("last_assistant_message") or ""
        # Keep the start (msg) and the end (closing mark); the script interface
        # of the engine carries the envelope in one environment variable.
        envelope["raw_last_msg"] = last_msg if len(last_msg) <= 20000 else last_msg[:2000] + "\n" + last_msg[-18000:]
        agents, other = _running(d)
        if agents is not None:
            envelope["running_agents"], envelope["running_other"] = agents, other
    elif op == "touch":
        envelope["tool_phase"] = "pre" if event == "PreToolUse" else "post"
        envelope["tool_id"] = str(d.get("tool_use_id") or "")
        envelope["in_subagent"] = bool(d.get("agent_id"))
        if d.get("tool_name") == "AskUserQuestion":
            try:
                envelope["ask_user"] = d["tool_input"]["questions"][0]["question"]
            except Exception:
                envelope["ask_user"] = "Claude has a question"
        elif d.get("tool_name") == "ExitPlanMode":
            envelope["ask_user"] = "Plan ready for approval"
    elif op == "subagent_start":
        envelope["agent_id"] = str(d.get("agent_id") or "").strip()
    elif op == "subagent_stop":
        envelope["agent_id"] = str(d.get("agent_id") or "").strip()
        envelope["exit_reason"] = str(d.get("exit_reason") or "").strip().lower()
        envelope["running_other"] = _running(d, envelope["agent_id"])[1]
    return envelope
