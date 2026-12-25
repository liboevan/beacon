#!/usr/bin/env python3
"""Beacon hook for Claude Code -- per-session status file + optional Windows
toast. One process per event: Claude Code runs this (through hook.sh) for
UserPromptSubmit / Notification / Stop / SubagentStart / SubagentStop /
PreToolUse / PostToolUse / SessionEnd, with the event's JSON on stdin.

It reads the payload, has translate.py turn it into the normalized envelope,
and applies the shared engine (adapters/_lib/beacon_adapter_engine.py) to the
session's record. The same two modules run inside beacon-serve's ingest
listener, which Claude Code's HTTP hooks post to without starting any process
(docs/serve.md "Ingest"); this file is the path for a host without
beacon-serve and for file mode.

Environment: BEACON_TRANSPORT, BEACON_LOCAL_SESSIONS_DIR, BEACON_SOURCE,
BEACON_TOAST, BEACON_DEBUG -- see docs/event-schema.md.

NEVER-RAISE CONTRACT: every step is best-effort and the process always exits
0. A failure means no status update or no toast for that event; it never
surfaces an error to Claude Code.
"""
import os
import sys


def main():
    os.umask(0o077)  # records and logs carry prompt text
    raw = sys.stdin.buffer.read().decode("utf-8", "replace")

    here = os.path.dirname(os.path.abspath(__file__))
    sys.path[:0] = [here, os.path.join(os.path.dirname(here), "_lib")]
    import beacon_host as host

    directory = host.state_dir()
    os.makedirs(directory, exist_ok=True)
    host.debug_log(directory, raw)
    error_log = os.path.join(directory, "error.log")
    host.cap_log(error_log, 1048576)
    try:
        sys.stderr = open(error_log, "a", encoding="utf-8", errors="replace")
    except Exception:
        pass

    import json
    try:
        payload = json.loads(raw.strip() or "{}")
    except Exception as e:
        print("beacon: bad payload json:", e, file=sys.stderr)
        return

    import translate
    envelope = translate.translate(payload, translate.HookFacts())
    if not envelope:
        return

    import socket
    import beacon_adapter_engine as engine
    ctx = engine.Context(
        sessions_dir=host.sessions_dir(directory),
        state_dir=directory,
        host=socket.gethostname() or "unknown",
        source=os.environ.get("BEACON_SOURCE") or "claude",
        toast_level=lambda: engine.resolve_toast_level(
            "" if os.environ.get("BEACON_TOAST") else host.config_path(directory), os.environ.get("BEACON_TOAST")),
    )
    toast = engine.process_event(envelope, ctx)
    if toast:
        host.fire_toast(toast[0], toast[1], directory)


if __name__ == "__main__":
    try:
        main()
    except BaseException:
        pass
    sys.exit(0)
