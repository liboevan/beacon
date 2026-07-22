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
import sys, json, os, time, fcntl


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


def write_sid(state, task=None, msg=None, identity=True, reason=None):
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
    # `reason` qualifies a `waiting` record only (see docs/event-schema.md
    # "reason"): "permission" (mid-turn ask) or "phase_done" (turn/idle
    # nudge, nothing running). reason=None means "leave whatever's already on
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
        return st
    with_agent_state(sid, _mark_working)

    write_sid("working", task=task, msg="", reason="")
    # turn_start never toasts
    sys.exit(0)

if op == "notify":
    # A tool-side "needs your input" signal -- mid-turn (genuine ask) or
    # idle (nudge after the turn already ended). See
    # docs/lamp-semantics.md for the full bg_done-persists-through-idle-
    # notifications rule this implements.
    msg = env.get("notify_msg") or ""
    existing = load_existing()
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
    if main_turn == "working":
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

    def _mark_ended(st):
        st["main_turn"] = "ended"
        return st
    st = with_agent_state(sid, _mark_ended)
    count = _count(st)

    new_state = "working" if count > 0 else "waiting"
    # Stop with nothing left running is the "phase_done" red -- the turn
    # itself just ended, not a mid-turn permission ask.
    new_reason = "phase_done" if new_state == "waiting" else ""
    write_sid(new_state, msg=last, identity=False, reason=new_reason)  # keep existing task + who/cwd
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

    # count is now >=1 by construction -- state stays/becomes working.
    write_sid("working", identity=False, reason="")
    sys.exit(0)

if op == "subagent_stop":
    agent_id = str(env.get("agent_id") or "").strip()
    # exit_reason is accepted for parity/future use -- like the legacy
    # engine, it is not currently used to distinguish an error exit from a
    # normal completion. A distinct error->red/waiting signal is a future
    # enhancement, intentionally not implemented here.
    exit_reason = str(env.get("exit_reason") or "").strip().lower()  # noqa: F841

    def _remove(st):
        if agent_id and agent_id in st["agents"]:
            st["agents"].remove(agent_id)
        elif st.get("anon", 0) and int(st["anon"]) > 0:
            # No agent_id on this event, or an unrecognized/already-removed
            # id (e.g. adapter was only just wired mid-session) --
            # best-effort: consume one anonymous slot rather than go
            # negative.
            st["anon"] = int(st["anon"]) - 1
        return st
    st = with_agent_state(sid, _remove)
    count = _count(st)
    main_turn = st.get("main_turn", "ended")

    if count == 0 and main_turn == "ended":
        write_sid("bg_done", identity=False, reason="")
    else:
        write_sid("working", identity=False, reason="")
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
    existing = load_existing()
    existing_state = existing.get("state")
    if not existing_state:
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
        try:
            os.remove(lock_path)
        except Exception:
            pass
    sys.exit(0)

# Unknown/unmapped op -- silently ignored (never-raise contract).
sys.exit(0)
