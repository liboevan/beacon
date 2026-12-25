# beacon-serve

> 中文: [中文版](serve.md)

> **v2 Phase 1/Phase 2 both implemented (`v2-wrapup` branch, not yet
> merged/shipped).** This document describes `serve/beacon_serve.py`, the
> component that exposes a producer host's local sessions directory over
> read-only HTTP, for the widget's multi-`sources` consumer (see
> [`architecture-v2.en.md`](architecture-v2.en.md) "beacon-serve" for the
> design background, [`config.en.md`](config.en.md) "sources" for the
> widget-side config). For the install side, see "Binding"
> below and [`install.en.md`](install.en.md) "Producer install".
>
> See "Binding" below — the INSTALLED service (`install/install-serve.sh`'s
> systemd unit) binds `0.0.0.0` by default (not loopback-only), so it's
> reachable over the LAN/whatever VPN you set up (e.g. Tailscale) —
> reachability itself is your own network setup, out of scope here (more
> concrete, per-topology guidance is in
> [`deploy-runbook.en.md`](deploy-runbook.en.md) "Reachability: prompt the
> human"). The bearer token is the sole access-control boundary at that
> point.

## What it is

A Python 3 stdlib-only (zero dependencies) HTTP server. On a second,
local-only listener it can also take this host's own hook events (see
"Ingest"). Toward consumers it is read-only: it reads
a Beacon producer's local sessions directory (the per-session JSON files the
hook writes — see [`event-schema.en.md`](event-schema.en.md)) and exposes
the current records over one endpoint. Runs on WSL, native Linux, and a
headless NUC alike, with nothing to `pip install`.

## Endpoint

```
GET /sessions
```

Returns 200 + a JSON array, one entry per currently-parseable `*.json` file
in the sessions directory (records of dead processes are left out and verified ones gain `alive`, see
"Pid-liveness reaper"; otherwise passed through as-is — no field-filling; missing
`source`/`host` etc. are the CONSUMER's job to default/derive, see
[`architecture-v2.en.md`](architecture-v2.en.md) "v1 → v2 compatibility").
Any file that fails to parse (half-written, corrupt) is silently skipped for
that request — never crashes the server or fails the whole response.

Any other path returns 404.

## Auth

Bearer token — every request must carry `Authorization: Bearer <token>`,
compared with `hmac.compare_digest` for constant-time comparison (avoids a
timing side-channel). Missing header, wrong scheme, or wrong token all get
401, with no detail leaked.

**There is no no-auth mode, and no hardcoded default token.** If neither
`--token` nor `$BEACON_SERVE_TOKEN` is supplied, a random ephemeral token is
generated at startup and printed once to stderr — never persisted to disk,
different on every run.

## Binding

`beacon_serve.py`'s own bare/manual-run default (no `--host` flag at all) is
`127.0.0.1:7691` (loopback only) — a safe default when you just run the
script by hand.

The INSTALLED service (the systemd unit `install/install-serve.sh`
generates) binds `0.0.0.0:7691` by default instead — every network
interface, not just loopback — so it's reachable over the LAN or whatever
VPN you've set up (e.g. Tailscale). This is overridable at install time via
`BEACON_SERVE_HOST` (e.g. `BEACON_SERVE_HOST=127.0.0.1` to keep one
particular install loopback-only). See "Producer install" in
[`install.en.md`](install.en.md).

**Security note:** binding `0.0.0.0` exposes `/sessions` on every network
interface this host has, not one you've chosen — there is no IP allowlist.
The bearer token (below) is the sole access-control boundary at that point.
This is an acceptable trade because (a) every request still requires the
token, compared in constant time, and (b) the data served is limited: state, a task
label, a cwd, the session name, the pane, and two short texts, a snippet of the
last reply (~110 chars) and what the session waits for (`ask`, ~200 chars). Those
two may quote a command or the conversation. Reachability itself — whether a remote widget can actually route
to this host's address at all — is your own network setup (Tailscale, VPN,
LAN), entirely out of scope for `beacon-serve` and its installer.

## Read-only

Nothing a consumer sends can write to or delete anything in the sessions
directory: the listener described above only reads. Cleanup happens elsewhere:
the engine's garbage collection (see [`event-schema.en.md`](event-schema.en.md)
"Internal hook bookkeeping") and, in local-dir mode, the widget's
`SessionStore.Load(..., deleteExpired: true)`.

The one writer in this service is the ingest listener below, which is a
separate listener that only this machine can reach.

## Ingest

A second listener takes this host's own Claude Code events, so that no process
has to be started per event:

```
POST http://127.0.0.1:7692/event/claude      body: the hook's JSON input
```

Claude Code sends it from a `type: "http"` hook
(`install/install-adapter.sh claude --http` writes the 8 bindings). The service
applies the event with the same code the command hook runs,
`adapters/claude/translate.py` and `adapters/_lib/beacon_adapter_engine.py`,
loaded from the `adapters/` directory beside it, and writes the same sid file.
The two paths share the bookkeeping directory too, so a session can move from
one to the other.

| | Command hook (`hook.sh`) | HTTP hook (ingest) |
|---|---|---|
| Per event | one `sh` and one `python3` process | one request to a running process |
| Measured, idle machine | about 18 ms | under 1 ms |
| Needs `beacon-serve` on this host | no | yes |
| While `beacon-serve` is down | unaffected | no lamp updates, and Claude Code waits out the hook's timeout on every event (2 s as installed) |
| The session's pid, name, pane | from the hook's own process ancestry and environment | from Claude Code's session registry (`~/.claude/sessions/<pid>.json`) and `/proc/<pid>/environ` |

- **Local only.** The listener binds `127.0.0.1`, and that address is not an
  option. `--ingest-port 0` (or `BEACON_SERVE_INGEST_PORT=0`) turns it off; it
  is also off when no `adapters/` directory is found.
- **No token.** Any process of this user could write the sid files directly.
  A web page open in a browser on this machine is kept out by three checks:
  the `Host` header must be `127.0.0.1` or `localhost`, the `Content-Type` must
  be `application/json` (a page cannot send that cross-origin without a
  preflight, and `OPTIONS` is not answered), and the session id must be a plain
  file name.
- **Never an error for a real event.** A well-formed request gets an empty
  `200` whatever happens while it is applied; failures go to the service's log.
- **The registry is Claude Code's own format.** If a session is not found
  there, its record has no `pid`, `name` or jump target; the lamps still work.
- **Toasts** are fired by the service (it starts `powershell.exe`), on a thread
  of their own. The level is re-read from the widget's config at most every
  30 seconds.

## Pid-liveness reaper

**The bug this fixes**: a `working` session is governed by the widget's own
generous `working_max_minutes` safety cap (default 720 min / 12h — see
[`lamp-semantics.en.md`](lamp-semantics.en.md) "State-aware staleness"), not
the short `stale_minutes`/`drop_minutes`. If the Claude Code process owning a
session is suspended (e.g. `kill -STOP`/Ctrl-Z, proc state `T`) or killed
outright (`kill -9`), it never gets the chance to fire `SessionEnd`, so its
sid file is never deleted and the record just sits at `state: "working"` —
pinning the widget's green lamp for up to 12h even though nothing is
actually running.

**The fix**: `load_sessions()` applies a liveness filter before returning
records to the handler. A record, whatever its state, is **omitted from the `/sessions`
response** (never deleted from disk — the read-only contract above is
unchanged) when ALL of:

- the record carries an integer `pid`
- this host has `/proc` (Linux/WSL — pids are meaningless without it)
- the record's `host` matches this server's own `socket.gethostname()` (pids
  are only meaningful on the host that produced them — a record from another
  host is never reaped, regardless of its pid)

...and `pid` is judged NOT alive: no `/proc/<pid>` (process is gone), or its
`/proc/<pid>/stat` state is `Z`/`T`/`t` (zombie, or stopped/suspended), or a
`pid_start` on the record doesn't match the pid's current starttime (the pid
was reused by an unrelated process since the record was written).

A record that passes gets `"alive": true` (in the response only, never on disk).
The widget then keeps the session in its queue, and keeps a red lamp that waits
for a specific answer from expiring.

For a Claude Code session on this host, `name` is also replaced with the current one
in `~/.claude/sessions/<pid>.json` (again only in the response; kept as is when that
cannot be read), see `name` in [`event-schema.en.md`](event-schema.en.md). It is the
one place where this service knows a tool.

Every other record — pid-less, from another host, or served
on a non-Linux host — passes through completely unchanged. Any error while
checking one record **fails open**: the record is kept rather than hidden,
so a parse hiccup can never make a genuinely live/red/waiting session
disappear from the widget's view.

Producer side: `pid`/`pid_start` are written by `adapters/claude/hook.sh`
(Linux/WSL only, via a `/proc` ancestry walk to the owning `claude` process —
see [`event-schema.en.md`](event-schema.en.md) "pid"/"pid_start") and
persisted by the shared engine's `write_sid()`. `hook.ps1` (native Windows)
does not implement this yet, so Windows-produced records simply lack `pid`
and are never reaped — safe, unchanged behavior.

**Toggle**: `$BEACON_SERVE_REAP` (default on; `0`/`false`/`off` disables the
reaper, serving every record exactly as read off disk) or the `--no-reap`
CLI flag (equivalent to setting the env var to `off` for the whole run).
Implemented in `serve/beacon_serve.py`'s `_pid_alive`/`reap_dead_sessions`.

## Usage

```bash
# run directly (manual verification -- see "Production vs. manual" below)
python3 serve/beacon_serve.py --sessions-dir ~/.beacon/sessions --host 127.0.0.1 --port 7691 --token <token>

# or the thin wrapper script (equivalent, just resolves python3 for you)
./serve/run-beacon-serve.sh --sessions-dir ~/.beacon/sessions --token <token>

# see every option (--ingest-port, --adapters-dir, --state-dir among them)
python3 serve/beacon_serve.py --help
```

### Production vs. manual

The commands above run **straight out of this git repo** — fine for manual
verification, but don't launch `beacon-serve` directly from the repo if you
intend to keep it running long-term: source == runtime means a
`git pull`/`checkout`/worktree switch changes files out from under a
running service. See [`install.en.md`](install.en.md) "Producer install" for
`install/install-serve.sh`, which copies `beacon_serve.py` into a stable
`$BEACON_HOME/bin/` install directory, generates a token
(`$BEACON_HOME/token`), and writes a systemd user unit (`ExecStart` runs the
installed copy directly with `--sessions-dir`/`--token-file` — the token is
read by `beacon_serve.py` itself from `$BEACON_HOME/token` at startup, no
derived `EnvironmentFile` involved). Actually enabling that systemd service
(`systemctl --user enable --now beacon-serve`) is a separate "go live" step,
outside the installer, gated on Evan's explicit approval.

| Flag | Env var | Default | Meaning |
|------|---------|---------|---------|
| `--sessions-dir` | `BEACON_SERVE_SESSIONS_DIR` | `~/.beacon/sessions` | local sessions directory to read — deliberately matches the hook's `BEACON_LOCAL_SESSIONS_DIR` default, see [`event-schema.en.md`](event-schema.en.md) |
| `--host` | `BEACON_SERVE_HOST` | `127.0.0.1` | bind address for this flag/module's own default (a bare manual run). The INSTALLED systemd service overrides this to `0.0.0.0` by default at install time (see "Binding" above and "Producer install" in [`install.en.md`](install.en.md)) — that override lives in the generated unit's `ExecStart`, not in this module's own default |
| `--port` | `BEACON_SERVE_PORT` | `7691` | bind port |
| `--token` | `BEACON_SERVE_TOKEN` | *(unset)* | bearer token, highest precedence |
| `--token-file` | `BEACON_SERVE_TOKEN_FILE` | `~/.beacon/token` | read the bearer token from a file — the **single source of truth**; overridden by `--token`/`$BEACON_SERVE_TOKEN` if set. If neither is available, a random ephemeral token is generated and printed once at startup |
| `--no-reap` | `BEACON_SERVE_REAP` (`0`/`false`/`off`) | reaper on | disables the pid-liveness reaper for this run — serves every record exactly as read off disk, including one whose owning process has died/been suspended, and adds no `alive`. See "Pid-liveness reaper" above |

CLI flags win over environment variables; `--token`/`$BEACON_SERVE_TOKEN` wins over `--token-file`.

## Wiring it into the widget

Take the token `beacon-serve` printed at startup (or the one you supplied
via `--token`/`$BEACON_SERVE_TOKEN`) and drop it into the widget's
`config.json` `sources` array (see [`config.en.md`](config.en.md)):

```json
"sources": [
  { "url": "http://127.0.0.1:7691", "token": "<paste the token beacon-serve printed>" }
]
```

## What Phase 1 verified

- A dry-run of the hook's event sequence (`UserPromptSubmit` →
  `Notification` → `Stop` → `SubagentStart` → `SubagentStop`) writing to a
  **scratch** local directory, producing a record with `source`/`host`.
- `beacon-serve` pointed at that scratch directory: a correctly-tokened
  `GET /sessions` returns the record; a missing/wrong token is rejected
  (401); a half-written/corrupt file is silently skipped without crashing
  the server.
- Hitting `http://127.0.0.1:7691/sessions` from the **Windows side** (via
  `powershell.exe`'s `Invoke-WebRequest`) — confirming WSL2's localhost port
  forwarding exposes a `beacon-serve` running inside WSL to the Windows host
  itself (the crux of this phase).
- The widget's `--selftest-http` mode (see
  [`architecture-v2.en.md`](architecture-v2.en.md) "Widget: multi-source
  consumer") run against that same `beacon-serve` instance: verifying the
  fetch → merge → reduce pipeline, and that an unreachable/unauthorized
  source degrades gracefully (its sessions count as zero, other sources
  unaffected) rather than being shown as stale-but-live.

All of the above happened in **scratch directories** (the real
`~/.beacon/sessions` was never touched), and only on the `v2-phase1` branch.
Actually repointing the live hook's write directory and the widget's real
`sources` config is a separate, coordinated go-live step gated on Evan's
explicit approval — out of scope for this document.

## Logging

`beacon-serve` writes to **stderr**; run as a systemd user service, those go to
**journald** — view with `journalctl --user -u beacon-serve`. It does **not** write
to `/var/log` (a system path a user service shouldn't touch). To avoid flooding,
**successful polls (2xx) are not logged** (the widget polls every 1–2s); only
startup, bind failures, auth failures (401), and 5xx are logged.
