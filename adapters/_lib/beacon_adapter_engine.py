#!/usr/bin/env python3
"""Beacon shared adapter engine -- the tool-agnostic core of the producer
stack (bash side). See adapters/_lib/beacon-adapter.sh (the file that invokes
this one) for the normalized envelope contract this script reads, and
docs/lamp-semantics.md for the full working/waiting/bg_done state-machine
spec this implements.

This file has ZERO knowledge of any specific agent tool -- no "Claude", no
"hook_event_name", no "agent_type", no "<task-notification>" marker list.
All of that translation happens in the calling adapter (e.g.
adapters/claude/hook.sh), which builds the normalized envelope this script
reads from $CC_ENVELOPE and is the ONLY tool-aware component in the chain.

Ported (identical semantics, not identical literal code -- op names are
generic, field names come from the envelope instead of a raw Claude Code
hook payload) from the engine formerly embedded directly in the single-file
hook/beacon-hook.sh.

NEVER-RAISE CONTRACT: every step here is best-effort. On any failure this
script simply produces no output (no toast) and/or skips the write for that
event; it always exits 0. Its caller (beacon_lib_process_event in
beacon-adapter.sh) doesn't even inspect the exit code -- this is belt and
suspenders, not the only safety net.

Prints "TITLE<TAB>BODY" on stdout when a toast should fire; prints nothing
when it shouldn't.
"""
import sys, json, os, re, time, fcntl


def eprint(*a):
    try:
        print(*a, file=sys.stderr)
    except Exception:
        pass


try:
    env = json.loads(os.environ.get("CC_ENVELOPE", "") or "{}")
except Exception as e:
    eprint("beacon: bad envelope json:", e)
    sys.exit(0)

if not isinstance(env, dict):
    sys.exit(0)

op = env.get("op", "")
# Mirrors the original `sid = d.get("session_id", "default")`: only
# defaults to "default" when the KEY is absent, not when it's an empty
# string -- the adapter always sets this key, so this just reads it back.
sid = env.get("sid", "default")
cwd = env.get("cwd") or ""
label = env.get("label") or ""
sid_tag = sid[-4:] if sid and sid != "default" else ""
who = f"{label} #{sid_tag}" if sid_tag else label


def snip(s, n=110):
    s = " ".join(str(s or "").split())
    return (s[: n - 1] + "…") if len(s) > n else s


# --- toast config (default: red only) ---------------------------------------
# config.json ships (and the widget's first-run write produces) a fully
# commented JSONC template, so plain json.load would throw on the "//"
# comments and silently fall back to "red" via the except below, ignoring
# whatever toast level the user actually has set until something else (a
# drag, a Mode switch) strips the comments back out via the widget's own
# read-modify-write. _strip_jsonc keeps this read in sync with the widget's
# comment/trailing-comma tolerance so "toast" is honored immediately even on
# an untouched first-run file.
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


def write_sid(state, task=None, msg=None, identity=True, reason=None, ask=None):
    # identity=True is AUTHORITATIVE for who/cwd -- it (re)writes them from
    # this event. Only turn_start (a real user prompt, carrying the session's
    # agent_type + cwd) is authoritative; every other op passes identity=False.
    #
    # identity=False preserves the existing who/cwd (fill-if-absent via
    # setdefault) rather than overwriting them from this event. Two reasons it
    # must never clobber:
    #   - subagent_start/subagent_stop: their own label/cwd describe the
    #     SUBAGENT, not the parent session.
    #   - notify/turn_end/touch: these events may arrive without a reliable
    #     agent_type/cwd (a partial payload, or an adapter wired mid-session),
    #     in which case the adapter falls back to a basename/"claude" label and
    #     an empty cwd -- letting that overwrite turn_start's good identity
    #     would silently corrupt the widget's "who -- task" context label. If
    #     one of these is the FIRST event a session ever sees (no turn_start
    #     yet), setdefault still seeds who/cwd from it as a best-effort.
    #
    # `reason` qualifies the state; values in docs/lamp-semantics.en.md
    # "`reason`: qualifying a state". reason=None means "leave whatever's already on
    # file alone" (used by `touch`, which never changes state either) --
    # every op that actually decides a state passes reason explicitly (""
    # to clear it for a non-waiting state, same convention as task/msg).
    if not sessions_dir:
        return
    rec = load_existing()
    rec["sid"] = sid
    # source/host: invariant per adapter process, unrelated to session
    # "identity" (who/cwd), so always (re)written regardless of the
    # identity flag below.
    rec["source"] = os.environ.get("BEACON_SOURCE_NAME") or "claude"
    rec["host"] = os.environ.get("BEACON_HOST_NAME") or "unknown"
    # pid liveness (v2 wrap-up -- see docs/event-schema.md "pid"/"pid_start"
    # and serve/beacon_serve.py's reaper): same treatment as source/host
    # above -- invariant per adapter process, unrelated to the `identity`
    # flag -- but additive-only. The adapter (hook.sh) only puts these keys
    # on the envelope when it could resolve the owning `claude` process
    # (Linux/WSL only); when absent here, leave whatever pid/pid_start is
    # already on file untouched rather than clobbering a good value with
    # nothing (e.g. a later touch/notify event from an adapter that somehow
    # couldn't resolve the pid this time must not blank out a pid a prior
    # event already recorded).
    if "session_pid" in env:
        try:
            rec["pid"] = int(env["session_pid"])
        except Exception:
            pass
    if "session_pid_start" in env:
        rec["pid_start"] = str(env["session_pid_start"])
    # Attention-queue fields: how the widget names a row and jumps to its
    # terminal pane. Additive-only, same rule as pid above.
    for key in ("name", "zellij_session", "zellij_pane", "distro"):
        if env.get(key):
            rec[key] = str(env[key])[:80]
    # `since` marks when this state/reason was entered. `ts` cannot serve: it
    # moves on every keep-alive.
    new_reason = reason if reason is not None else rec.get("reason", "")
    if rec.get("state") != state or rec.get("reason", "") != new_reason or "since" not in rec:
        rec["since"] = int(time.time())
    if ask is not None:
        rec["ask"] = snip(ask, 200)
    else:
        rec.setdefault("ask", "")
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
    if reason is not None:
        rec["reason"] = reason
    elif "reason" not in rec:
        rec["reason"] = ""
    try:
        tmp = f"{sid_file}.{os.getpid()}.tmp"  # per process: hooks of parallel tool calls overlap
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
# Lives entirely on this host (state_dir), separate from the sid file --
# this is adapter-private bookkeeping, not part of the widget's contract.
# Guarded with an flock so a burst of concurrent subagent_start/subagent_stop
# invocations (plausible when several subagents start/finish close together)
# can't lose an increment/decrement to a race.
# ---------------------------------------------------------------------------
state_dir_env = os.environ.get("BEACON_STATE_DIR") or ""
agents_dir = os.path.join(state_dir_env, "agents") if state_dir_env else ""


def _agent_state_paths(s):
    safe = s or "default"
    return (os.path.join(agents_dir, f"{safe}.json"), os.path.join(agents_dir, f"{safe}.lock"))


def _load_agent_state(path):
    default = {"main_turn": "ended", "agents": [], "anon": 0, "tools": [], "blocked": []}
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
        for key in ("agents", "tools", "blocked"):
            if not isinstance(st.get(key), list):
                st[key] = []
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


def with_agent_state(s, mutate):
    """Load, lock, mutate(state)->state, save. mutate must be pure/best-effort;
    any exception inside is swallowed (never-raise contract) and the
    pre-mutation state is left in place."""
    if not agents_dir:
        return _load_agent_state(None)
    try:
        os.makedirs(agents_dir, exist_ok=True)
    except Exception:
        pass
    state_path, lock_path = _agent_state_paths(s)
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


# --- closing marks ------------------------------------------------------------
# An assistant may close a reply with a state mark, which says more than "the
# turn ended": a decision section, a "still waiting on something" line, or an
# "all done" line. Returns (kind, text), kind in decision|pending|out|"".
_DECISION = re.compile(r"^[\s#>*]*\u2696\ufe0f?")


def closing_mark(text):
    lines = [ln.strip() for ln in str(text or "").splitlines() if ln.strip()]
    if not lines:
        return "", ""
    last = lines[-1].strip("*_ ")
    if last.startswith("\u23f3"):
        parts = last.split("\u00b7")
        return "pending", parts[1].strip() if len(parts) > 1 else ""
    if last.endswith("\U0001f980"):
        return "out", ""
    for i in range(len(lines) - 1, -1, -1):
        if _DECISION.match(lines[i]):
            body = " ".join(re.sub(r"^([-*\u2022]|\d+[.)])\s+", "", ln) for ln in lines[i + 1:])
            return "decision", re.sub(r"\*\*|`", "", body)
    return "", ""


# --- garbage collection -------------------------------------------------------
# A session killed without a SessionEnd leaves its files behind. At most once
# an hour, from turn_start: delete this host's records whose process is gone
# and which nothing touched for a day (a week when no pid was ever recorded),
# plus bookkeeping with no record left.
def _pid_gone(rec):
    try:
        with open(f"/proc/{int(rec['pid'])}/stat") as f:
            after = f.read().rsplit(")", 1)[1].split()
    except FileNotFoundError:
        return True
    return bool(rec.get("pid_start")) and str(rec["pid_start"]) != after[19]


def collect_garbage():
    if not sessions_dir or not state_dir_env or not os.path.isdir("/proc/self"):
        return
    now = time.time()
    marker = os.path.join(state_dir_env, "gc.stamp")
    try:
        if os.path.exists(marker) and now - os.path.getmtime(marker) < 3600:
            return
        with open(marker, "w"):
            pass
        for name in os.listdir(sessions_dir):
            path = os.path.join(sessions_dir, name)
            try:
                age = now - os.path.getmtime(path)
                if name.endswith(".tmp"):
                    if age > 3600:
                        os.remove(path)
                    continue
                if not name.endswith(".json") or age < 86400:
                    continue
                with open(path) as f:
                    rec = json.load(f)
                if rec.get("host") != os.environ.get("BEACON_HOST_NAME"):
                    continue
                if _pid_gone(rec) if rec.get("pid") else age > 7 * 86400:
                    os.remove(path)
            except Exception:
                continue
        for name in os.listdir(agents_dir) if os.path.isdir(agents_dir) else []:
            path = os.path.join(agents_dir, name)
            sid_of = name.split(".", 1)[0]
            try:
                if now - os.path.getmtime(path) > 86400 and not os.path.exists(
                        os.path.join(sessions_dir, sid_of + ".json")):
                    os.remove(path)
            except Exception:
                continue
    except Exception as e:
        eprint("beacon: gc failed:", e)


# Parallel tool calls run hooks side by side, and each op is a read-modify-write
# of the record: without this lock a keep-alive could write "working" back over
# a permission prompt. Held until the process exits.
try:
    if agents_dir:
        os.makedirs(agents_dir, exist_ok=True)
        _record_lock = os.open(os.path.join(agents_dir, f"{sid or 'default'}.rec.lock"), os.O_CREAT | os.O_RDWR, 0o600)
        fcntl.flock(_record_lock, fcntl.LOCK_EX)
except Exception as e:
    eprint("beacon: record lock failed:", e)

# ---------------------------------------------------------------------------
# op dispatch -- the 7 generic lifecycle points every adapter maps its own
# tool's events onto. See adapters/TEMPLATE.md for the full contract.
# ---------------------------------------------------------------------------
if op == "turn_start":
    # Opens a turn: main_turn=working, state=working, clears any prior
    # waiting/bg_done. `task_opaque` (set by the adapter when it detects a
    # tool-internal/system-injected prompt, e.g. Claude Code's
    # <task-notification> wakeups) means "don't overwrite task" -- task=None
    # tells write_sid to preserve whatever's already on file.
    raw_task = env.get("raw_task") or ""
    task_opaque = bool(env.get("task_opaque"))
    task = None if task_opaque else " ".join(raw_task.split())[:40]

    def _mark_working(st):
        st["main_turn"] = "working"
        st["tools"], st["blocked"] = [], []
        return st
    with_agent_state(sid, _mark_working)

    write_sid("working", task=task, msg="", reason="", ask="")
    collect_garbage()
    # turn_start never toasts
    sys.exit(0)

if op == "notify":
    # A tool-side "needs your input" signal -- mid-turn (genuine ask) or
    # idle (nudge after the turn already ended). See
    # docs/lamp-semantics.md for the full bg_done-persists-through-idle-
    # notifications rule this implements.
    msg = env.get("notify_msg") or ""
    existing = load_existing()
    # notify_kind (optional): "permission" is a real block whoever raised it
    # (a background subagent included); "idle" is only a nudge, so it never
    # overrides what the turn's own ending already established.
    kind = env.get("notify_kind") or ""
    if kind == "permission":
        def _block(st):
            st["blocked"] = list(st["tools"])
            return st
        with_agent_state(sid, _block)
        if existing.get("reason") != "question":  # keep the question's own text
            write_sid("waiting", identity=False, reason="permission", ask=msg)
        if toast_level in ("red", "all"):
            emit(f"⏳ {who} — input needed", msg)
        sys.exit(0)
    if existing.get("state") == "idle" or existing.get("reason") in ("pending", "background"):
        sys.exit(0)
    if existing.get("state") == "waiting" and existing.get("reason"):
        if toast_level in ("red", "all"):
            emit(f"⏳ {who} — input needed", existing.get("ask") or msg)
        sys.exit(0)
    if existing.get("state") == "bg_done":
        if toast_level in ("red", "all"):
            emit(f"⏳ {who} — input needed", msg)
        sys.exit(0)
    # Read-only (no lock, no mutation) -- notify doesn't touch main_turn or
    # the subagent set, only observes them.
    state_path, _ = _agent_state_paths(sid)
    st = _load_agent_state(state_path)
    count = _count(st)
    main_turn = st.get("main_turn", "ended")
    if kind == "idle" and main_turn == "working":
        # Idle inside an open turn: it was interrupted, so no turn_end came.
        # It is the user's move, but nothing specific is being asked.
        new_state, new_reason = "waiting", "phase_done"
    elif main_turn == "working":
        # Genuine mid-turn ask -- always red, regardless of subagent count.
        new_state = "waiting"
        new_reason = "permission"
    else:
        new_state = "waiting" if count == 0 else "working"
        # Idle "waiting for input" nudge firing after the turn already
        # ended: red only when nothing's running (phase_done), else stays
        # working (no reason -- not a waiting state).
        new_reason = "phase_done" if new_state == "waiting" else ""
    write_sid(new_state, identity=False, reason=new_reason)  # keep existing task/msg + who/cwd; don't touch internal main_turn/count
    if toast_level in ("red", "all"):
        emit(f"⏳ {who} — input needed", msg)
    sys.exit(0)

if op == "turn_end":
    raw_last_msg = env.get("raw_last_msg") or ""
    last = snip(raw_last_msg)

    # running_agents/running_other (optional): the tool's own list of what is
    # still running. It replaces the start/stop bookkeeping, which drifts when
    # an event is missed.
    running = env.get("running_agents")

    def _mark_ended(st):
        st["main_turn"] = "ended"
        st["tools"], st["blocked"] = [], []
        if isinstance(running, list):
            st["agents"], st["anon"] = [str(a) for a in running], 0
        return st
    st = with_agent_state(sid, _mark_ended)
    count = _count(st) + int(env.get("running_other") or 0)

    mark, ask = closing_mark(raw_last_msg)
    if mark == "decision":
        new_state, new_reason = "waiting", "decision"
    elif mark == "pending":
        new_state, new_reason = "working", "pending"
    elif count > 0:
        new_state, new_reason = "working", "background"
    elif mark == "out":
        new_state, new_reason = "idle", "out"
    else:
        # The turn just ended with nothing running and no mark.
        new_state, new_reason = "waiting", "phase_done"
    write_sid(new_state, msg=last, identity=False, reason=new_reason, ask=ask)  # keep existing task + who/cwd
    if toast_level == "all":
        emit(f"✅ {who} — done", last or "Task finished")
    sys.exit(0)

if op == "subagent_start":
    agent_id = str(env.get("agent_id") or "").strip()

    def _add(st):
        if agent_id:
            if agent_id not in st["agents"]:
                st["agents"].append(agent_id)
        else:
            st["anon"] = int(st.get("anon", 0) or 0) + 1
        return st
    with_agent_state(sid, _add)

    # count is now >=1 by construction -- state stays/becomes working, unless
    # the session is blocked on the user, which outranks background work.
    if load_existing().get("state") != "waiting":
        write_sid("working", identity=False)
    sys.exit(0)

if op == "subagent_stop":
    agent_id = str(env.get("agent_id") or "").strip()
    # exit_reason is accepted for parity/future use -- like the legacy
    # engine, it is not currently used to distinguish an error exit from a
    # normal completion. A distinct error->red/waiting signal is a future
    # enhancement, intentionally not implemented here.
    exit_reason = str(env.get("exit_reason") or "").strip().lower()  # noqa: F841

    known = []

    def _remove(st):
        if agent_id and agent_id in st["agents"]:
            st["agents"].remove(agent_id)
            known.append(True)
        elif int(st.get("anon", 0) or 0) > 0:
            # Matches a start that carried no id: consume one anonymous slot.
            st["anon"] = int(st["anon"]) - 1
            known.append(True)
        return st
    st = with_agent_state(sid, _remove)
    if not known:
        # A stop whose start was never seen (tool-internal helper agents emit
        # these). It is not the user's background work, so it decides nothing.
        sys.exit(0)
    if load_existing().get("state") in ("waiting", "idle"):
        sys.exit(0)  # blocked on the user, or closed: a finished helper changes neither
    count = _count(st) + int(env.get("running_other") or 0)
    if count == 0 and st.get("main_turn", "ended") == "ended":
        write_sid("bg_done", identity=False, reason="")
    else:
        write_sid("working", identity=False)
    sys.exit(0)

if op == "touch":
    # Keep-alive (v2 wrap-up Pass B -- see docs/lamp-semantics.md
    # "State-aware staleness" / adapters/claude/README.md "Keep-alive"):
    # re-stamp `ts` on the EXISTING session record without changing its
    # state or any other field. Bound to PreToolUse/PostToolUse -- a long
    # "working" turn is long because it's calling tools, so this keeps `ts`
    # fresh across those tool calls without any background process.
    #
    # Never creates a new record and never fabricates/changes state: if no
    # session file exists yet (e.g. this event somehow arrives before
    # turn_start ever wrote one), there is nothing to keep alive, so this is
    # a silent no-op rather than inventing a state turn_start never set.
    #
    # One exception to "never changes state": answering a permission prompt or
    # a question fires no event of its own, so the tool calls around it are the
    # only evidence. tool_phase/tool_id/ask_user (optional) carry them. The
    # block lifts when every call that was open at the prompt has finished, or
    # when the main agent goes on to a new call (it cannot while blocked).
    existing = load_existing()
    existing_state = existing.get("state")
    if not existing_state:
        sys.exit(0)
    phase, tool_id = env.get("tool_phase") or "", str(env.get("tool_id") or "")
    blocked = existing_state == "waiting" and existing.get("reason") in ("permission", "question")
    lifted = []

    def _track(st):
        if phase == "pre":
            if blocked and not env.get("in_subagent") and tool_id not in st["blocked"]:
                lifted.append(True)
                st["blocked"] = []
            if tool_id not in st["tools"]:
                st["tools"] = (st["tools"] + [tool_id])[-64:]
            if env.get("ask_user"):
                st["blocked"] = [tool_id]
        elif phase == "post":
            if tool_id in st["tools"]:
                st["tools"].remove(tool_id)
            if tool_id in st["blocked"]:
                st["blocked"].remove(tool_id)
                if blocked and not st["blocked"]:
                    lifted.append(True)
        return st
    if phase and tool_id:
        with_agent_state(sid, _track)
    if phase == "pre" and env.get("ask_user"):
        write_sid("waiting", identity=False, reason="question", ask=env["ask_user"])
        sys.exit(0)
    if lifted:
        write_sid("working", identity=False, reason="", ask="")
        sys.exit(0)
    write_sid(existing_state, identity=False)  # task=None/msg=None (default) -> preserve both; only ts moves
    # touch never toasts
    sys.exit(0)

if op == "session_end":
    # Closed-session zombie fix: a session that no longer exists should
    # contribute to NO lamp at all -- not stay "working" until
    # working_max_minutes, not linger red/amber until stale/drop. Delete the
    # sid file (the widget's contract) AND this adapter's own private
    # per-session bookkeeping (main_turn + active-subagent set + its flock
    # file), so a later session_id reuse (unlikely, but not impossible)
    # starts from a clean slate rather than inheriting a dead session's
    # state.
    #
    # Best-effort, never-raise: SessionEnd can fire on a perfectly normal
    # exit, and the sid file/bookkeeping may already be gone (e.g. dropped by
    # the widget's own stale/drop cutoff, or a session that never wrote one
    # in the first place) -- a missing file is a silent no-op, not an error.
    # Never toasts.
    if sid_file:
        try:
            os.remove(sid_file)
        except Exception:
            pass
    if agents_dir:
        state_path, lock_path = _agent_state_paths(sid)
        try:
            os.remove(state_path)
        except Exception:
            pass
        for path in (lock_path, os.path.join(agents_dir, f"{sid or 'default'}.rec.lock")):
            try:
                os.remove(path)
            except Exception:
                pass
    sys.exit(0)

# Unknown/unmapped op -- silently ignored (never-raise contract).
sys.exit(0)
