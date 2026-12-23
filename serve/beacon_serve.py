#!/usr/bin/env python3
"""beacon-serve -- a small, read-only HTTP server that exposes a Beacon
producer's local sessions directory to consumers (the widget's HTTP
`sources`).

Part of Beacon v2 Phase 1 -- see docs/architecture-v2.md and docs/serve.md.
Python 3 stdlib only: no dependencies, so it runs unmodified on WSL, native
Linux, and a headless NUC alike.

Contract
--------
- GET /sessions -> 200, JSON array of every currently-parseable per-session
  record found in --sessions-dir (same shape adapters/claude/hook.sh /
  adapters/claude/hook.ps1 write -- see docs/event-schema.md "The per-session
  sid file"). v2 records also carry "source"/"host" (see
  docs/architecture-v2.md); older v1-shaped records are passed through
  without filling fields -- the CONSUMER (widget) is responsible for defaulting
  missing "source"/"host", not this server.
- Auth: bearer token. Every request must carry
  "Authorization: Bearer <token>"; anything else (missing, wrong scheme,
  wrong token) gets 401. Compared with hmac.compare_digest to avoid a
  timing side-channel.
- Read-only: this process never writes or deletes anything in
  --sessions-dir. Cleanup of stale/expired session files is the PRODUCER's
  job (hook.sh's garbage collection; in local-dir mode the widget's
  drop_minutes) -- beacon-serve only ever reads.
- Never crashes on a bad/half-written file: each *.json file is parsed
  independently and a parse failure just skips that one file for this
  request (mirrors SessionStore.cs's per-file try/catch tolerance for the
  hook's atomic temp-file-then-rename writes).
- Pid-liveness reaper (v2 wrap-up -- see docs/serve.md "Pid-liveness
  reaper"): a record whose owning process has died, been
  suspended, or been reused by a different process is FILTERED OUT of the
  response -- never deleted. This keeps a suspended/killed session from
  pinning the widget's green lamp for up to `working_max_minutes`. Toggle:
  $BEACON_SERVE_REAP (default on; "0"/"false"/"off" disables it, or pass
  --no-reap). See `_pid_alive`/`reap_dead_sessions` below.
- Bind: host+port are configurable. This module's own --host default stays
  127.0.0.1 (loopback only) -- a safe default for a bare manual run. The
  INSTALLED service (install/install-producer.sh's systemd unit) binds
  0.0.0.0 by default instead (overridable via BEACON_SERVE_HOST at install
  time), so it's reachable over the LAN/Tailscale/whatever network Evan's
  own VPN setup provides -- see docs/architecture-v2.md "beacon-serve".
  Security note: binding 0.0.0.0 exposes this endpoint on every network
  interface, not just a chosen one -- the bearer token below is the sole
  access-control boundary at that point (there is no IP allowlist), which
  is an acceptable trade because every request still requires the token and
  the data served (per-session working/waiting/bg_done status) is
  low-sensitivity.

Usage:
    python3 serve/beacon_serve.py [--sessions-dir DIR] [--host HOST]
                                   [--port PORT] [--token TOKEN]

Every flag has an environment-variable fallback (BEACON_SERVE_SESSIONS_DIR,
BEACON_SERVE_HOST, BEACON_SERVE_PORT, BEACON_SERVE_TOKEN) so it can be
launched from a systemd unit / run script without a hardcoded command line.
If no token is supplied via either flag or env var, a random ephemeral one
is generated and printed once at startup -- there is deliberately no
"no-auth" mode and no hardcoded default token.
"""
from __future__ import annotations

import argparse
import hmac
import json
import os
import secrets
import socket
import sys
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


DEFAULT_HOST = "127.0.0.1"
DEFAULT_PORT = 7691
DEFAULT_SESSIONS_DIR = os.path.join(os.path.expanduser("~"), ".beacon", "sessions")
DEFAULT_TOKEN_FILE = os.path.join(os.path.expanduser("~"), ".beacon", "token")


def _env(name: str, default: str | None = None) -> str | None:
    val = os.environ.get(name)
    return val if val not in (None, "") else default


def parse_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        prog="beacon-serve",
        description=(
            "Read-only HTTP server: exposes a Beacon producer's local "
            "sessions directory (per-session JSON files written by "
            "adapters/claude/hook.sh or adapters/claude/hook.ps1) as GET "
            "/sessions, bearer-token authenticated. Never writes or deletes "
            "anything."
        ),
    )
    parser.add_argument(
        "--sessions-dir",
        default=_env("BEACON_SERVE_SESSIONS_DIR", DEFAULT_SESSIONS_DIR),
        help=f"directory of per-session *.json files to read (default: {DEFAULT_SESSIONS_DIR}, "
        "or $BEACON_SERVE_SESSIONS_DIR)",
    )
    parser.add_argument(
        "--host",
        default=_env("BEACON_SERVE_HOST", DEFAULT_HOST),
        help=f"bind address (default: {DEFAULT_HOST}, or $BEACON_SERVE_HOST). "
        "0.0.0.0 is supported (the installed systemd service uses it by "
        "default -- see install/install-producer.sh) to make this reachable "
        "over the LAN/Tailscale; the bearer token is required on every "
        "request regardless of which interface(s) this binds to, and is the "
        "only access control -- see docs/architecture-v2.md 'beacon-serve'.",
    )
    parser.add_argument(
        "--port",
        type=int,
        default=int(_env("BEACON_SERVE_PORT", str(DEFAULT_PORT))),
        help=f"bind port (default: {DEFAULT_PORT}, or $BEACON_SERVE_PORT)",
    )
    parser.add_argument(
        "--token",
        default=_env("BEACON_SERVE_TOKEN"),
        help="bearer token required on every request (or $BEACON_SERVE_TOKEN). "
        "Takes precedence over --token-file. If neither is given, a random "
        "ephemeral token is generated and printed once at startup -- there is "
        "no no-auth mode.",
    )
    parser.add_argument(
        "--token-file",
        default=_env("BEACON_SERVE_TOKEN_FILE", DEFAULT_TOKEN_FILE),
        help=f"file to read the bearer token from (default: {DEFAULT_TOKEN_FILE}, "
        "or $BEACON_SERVE_TOKEN_FILE). This is the single source of truth for the "
        "token; --token/$BEACON_SERVE_TOKEN override it if set.",
    )
    parser.add_argument(
        "--no-reap",
        action="store_true",
        help="disable the pid-liveness reaper for this run (equivalent to "
        "$BEACON_SERVE_REAP=off) -- serves every record as-is, including a "
        "`working` record whose owning process has died/been suspended. "
        "When omitted, the reaper follows $BEACON_SERVE_REAP (default on).",
    )
    return parser.parse_args(argv)


def _pid_alive(pid: int, pid_start: str | None) -> bool:
    """True if `pid` is currently a live, running (not zombie/stopped) Linux
    process, and -- when `pid_start` is given -- its /proc starttime still
    matches (guarding against the pid having been reused by an unrelated
    process since the record was written).

    Any exception here (other than the expected "no such pid" case) is left
    to propagate to the caller, which fails OPEN -- see reap_dead_sessions:
    a parse hiccup must never hide a genuinely live session."""
    try:
        with open(f"/proc/{pid}/stat", "r", encoding="utf-8") as f:
            raw = f.read()
    except FileNotFoundError:
        return False  # process is gone
    # comm (field 2) can itself contain ')'/spaces -- split on the LAST ')'
    # to reliably reach the fixed-format fields that follow it. After that
    # split: index0=state (field 3), index19=starttime (field 22).
    after = raw.rsplit(")", 1)[1].split()
    state = after[0]
    starttime = after[19]
    if state in ("Z", "T", "t"):
        return False  # zombie, or stopped/suspended (e.g. Ctrl-Z / SIGSTOP)
    if pid_start is not None and str(pid_start) != starttime:
        return False  # pid reused by a different process since the record was written
    return True


def _should_consider_reap(rec: dict) -> bool:
    """True when a pid check on this record means something: it carries a pid,
    this host has /proc, and the record was produced on this host."""
    pid = rec.get("pid")
    if not isinstance(pid, int) or isinstance(pid, bool):
        return False
    if not os.path.isdir("/proc"):
        return False
    return rec.get("host") == socket.gethostname()


def _reap_enabled() -> bool:
    val = os.environ.get("BEACON_SERVE_REAP")
    if val is None:
        return True
    return val.strip().lower() not in ("0", "false", "off")


def reap_dead_sessions(records: list[dict]) -> list[dict]:
    """Drop every record, whatever its state, whose owning process is gone,
    a zombie, suspended, or replaced by another process (`pid_start`), and
    mark each verified one `"alive": true`. The widget keeps an alive session
    in its queue however long it has been waiting; without the mark it falls
    back to the age cutoffs.

    Changes only the response, never the disk. A record that cannot be checked
    (no pid, another host, no /proc) or whose check fails passes through
    unmarked. Toggle: $BEACON_SERVE_REAP."""
    if not _reap_enabled():
        return records
    kept: list[dict] = []
    for rec in records:
        try:
            if _should_consider_reap(rec):
                if not _pid_alive(rec["pid"], rec.get("pid_start")):
                    continue
                rec["alive"] = True
        except Exception:
            pass  # fail open: a parse hiccup never hides a live session
        kept.append(rec)
    return kept


def current_name(rec: dict) -> str:
    """The session's name in Claude Code's own registry, or "" when it has
    none. /rename fires no hook, so the record keeps the old name until the
    next turn; reading the registry per request shows the new one at once.
    The one place this service knows a tool: the file is private to Claude
    Code, so anything unexpected in it just means "no name"."""
    if rec.get("source") != "claude" or not _should_consider_reap(rec):
        return ""
    root = os.environ.get("CLAUDE_CONFIG_DIR") or os.path.expanduser("~/.claude")
    try:
        with open(os.path.join(root, "sessions", f"{rec['pid']}.json"), encoding="utf-8") as f:
            reg = json.load(f)
        if reg.get("sessionId") != rec.get("sid") or reg.get("nameSource") == "derived":
            return ""
        return str(reg.get("name") or "").strip()[:80]
    except Exception:
        return ""


def load_sessions(sessions_dir: str) -> list[dict]:
    """Best-effort read of every *.json in sessions_dir. A missing
    directory, an unreadable file, or a malformed/half-written JSON file is
    silently skipped -- this must never raise, matching the same
    never-crash contract the hook and the widget's SessionStore share.

    Also applies the pid-liveness reaper (reap_dead_sessions) before
    returning -- filter-only, read-only contract preserved (see module
    docstring "Read-only")."""
    records: list[dict] = []
    try:
        if not os.path.isdir(sessions_dir):
            return records
        names = sorted(os.listdir(sessions_dir))
    except OSError:
        return records

    for name in names:
        if not name.endswith(".json"):
            continue
        path = os.path.join(sessions_dir, name)
        try:
            with open(path, "r", encoding="utf-8") as f:
                raw = f.read()
            if not raw.strip():
                continue
            rec = json.loads(raw)
        except Exception:
            # Partial write mid-poll, or plain garbage -- skip this file for
            # this request; the next request will simply re-read it once the
            # producer's atomic rename has landed.
            continue
        if isinstance(rec, dict):
            name = current_name(rec)
            if name:
                rec["name"] = name
            records.append(rec)
    return reap_dead_sessions(records)


class Handler(BaseHTTPRequestHandler):
    # Set by main() before serve_forever(); class-level so every request
    # handler instance (one per request under ThreadingHTTPServer) sees the
    # same values without needing a custom __init__.
    sessions_dir: str = DEFAULT_SESSIONS_DIR
    token: str = ""

    server_version = "beacon-serve/1"

    def _authorized(self) -> bool:
        auth = self.headers.get("Authorization", "")
        prefix = "Bearer "
        if not auth.startswith(prefix):
            return False
        supplied = auth[len(prefix) :].strip()
        if not supplied or not self.token:
            return False
        return hmac.compare_digest(supplied, self.token)

    def _send_json(self, status: int, payload) -> None:
        body = json.dumps(payload).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        try:
            self.wfile.write(body)
        except (BrokenPipeError, ConnectionResetError):
            pass  # client went away -- never let that raise into the server loop

    def do_GET(self) -> None:  # noqa: N802 -- BaseHTTPRequestHandler's naming
        try:
            if self.path != "/sessions":
                self._send_json(404, {"error": "not found"})
                return
            if not self._authorized():
                self._send_json(401, {"error": "unauthorized"})
                return
            records = load_sessions(self.sessions_dir)
            self._send_json(200, records)
        except Exception as exc:  # never let a bug here kill the server
            try:
                self._send_json(500, {"error": "internal error"})
            except Exception:
                pass
            self.log_error("beacon-serve: unhandled error in do_GET: %s", exc)

    # Successful polls (2xx) are not logged -- the widget polls every 1-2s,
    # which would otherwise flood the journal. Startup, bind errors, auth
    # failures (401), and 5xx still log.
    def log_request(self, code="-", size="-") -> None:  # noqa: A003
        try:
            num = int(getattr(code, "value", code))
        except Exception:
            num = 0
        if 200 <= num < 300:
            return
        self.log_message('"%s" %s %s', self.requestline, str(code), str(size))

    # Single-line access log without header contents (so a token can never
    # end up in a log line -- BaseHTTPRequestHandler's default log_message
    # only ever includes the request line, method, and status, never
    # headers, but this override keeps that guarantee explicit and stable).
    def log_message(self, fmt: str, *args) -> None:  # noqa: A003
        sys.stderr.write("beacon-serve: %s - %s\n" % (self.address_string(), fmt % args))


def main(argv: list[str] | None = None) -> int:
    args = parse_args(sys.argv[1:] if argv is None else argv)

    if args.no_reap:
        # Equivalent to $BEACON_SERVE_REAP=off -- reap_dead_sessions() reads
        # this env var fresh on every request, so setting it once here
        # before serve_forever() is sufficient for the whole run.
        os.environ["BEACON_SERVE_REAP"] = "off"

    token = args.token
    if not token and args.token_file:
        try:
            with open(os.path.expanduser(args.token_file)) as f:
                token = f.read().strip()
        except Exception:
            token = ""
    if not token:
        token = secrets.token_urlsafe(24)
        print(
            f"beacon-serve: no --token/$BEACON_SERVE_TOKEN and no readable --token-file "
            f"({args.token_file}) -- generated an ephemeral token for this run:\n"
            f"  {token}\n"
            f"Pass it to consumers (widget `sources` config) as this session's bearer token; it is not persisted "
            f"anywhere and will be different next run.",
            file=sys.stderr,
        )

    Handler.sessions_dir = os.path.expanduser(args.sessions_dir)
    Handler.token = token

    try:
        httpd = ThreadingHTTPServer((args.host, args.port), Handler)
    except OSError as exc:
        print(f"beacon-serve: failed to bind {args.host}:{args.port}: {exc}", file=sys.stderr)
        return 1

    hostname = socket.gethostname()
    print(
        f"beacon-serve: listening on http://{args.host}:{args.port}/sessions "
        f"(host={hostname}, sessions_dir={Handler.sessions_dir})",
        file=sys.stderr,
    )
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        httpd.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
