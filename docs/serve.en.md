# beacon-serve

> 中文: [中文版](serve.md)

> **v2 Phase 1/Phase 2 both implemented (`v2-wrapup` branch, not yet
> merged/shipped).** This document describes `serve/beacon_serve.py`, the
> component that exposes a producer host's local sessions directory over
> read-only HTTP, for the widget's multi-`sources` consumer (see
> [`architecture-v2.en.md`](architecture-v2.en.md) "beacon-serve" for the
> design background, [`config.en.md`](config.en.md) "sources" for the
> widget-side config). This 2026-07 wrap-up round did not change
> `beacon_serve.py` itself — it changed the install side (see "Binding"
> below, [`install.en.md`](install.en.md) "Producer install").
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

A read-only, Python 3 stdlib-only (zero dependencies) HTTP server: it reads
a Beacon producer's local sessions directory (the per-session JSON files the
hook writes — see [`event-schema.en.md`](event-schema.en.md)) and exposes
the current records over one endpoint. Runs on WSL, native Linux, and a
headless NUC alike, with nothing to `pip install`.

## Endpoint

```
GET /sessions
```

Returns 200 + a JSON array, one entry per currently-parseable `*.json` file
in the sessions directory (passed through as-is — no field-filling; missing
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
token, compared in constant time, and (b) the data served is low-sensitivity
(per-session `working`/`waiting`/`bg_done` status, a task label, and a cwd —
no credentials, no code, no message content beyond a short last-assistant
snippet). Reachability itself — whether a remote widget can actually route
to this host's address at all — is your own network setup (Tailscale, VPN,
LAN), entirely out of scope for `beacon-serve` and its installer.

## Read-only

This process **never** writes to or deletes anything in the sessions
directory. Session-file cleanup (the `drop_minutes`-equivalent lifecycle
management) stays the producer's responsibility — today that responsibility
actually lives in the widget's `SessionStore.Load(..., deleteExpired: true)`
(the local-dir consumer path); `beacon-serve` plays no part in it.

## Usage

```bash
# run directly (manual verification -- see "Production vs. manual" below)
python3 serve/beacon_serve.py --sessions-dir ~/.beacon/sessions --host 127.0.0.1 --port 7691 --token <token>

# or the thin wrapper script (equivalent, just resolves python3 for you)
./serve/run-beacon-serve.sh --sessions-dir ~/.beacon/sessions --token <token>

# see every option
python3 serve/beacon_serve.py --help
```

### Production vs. manual

The commands above run **straight out of this git repo** — fine for manual
verification, but don't launch `beacon-serve` directly from the repo if you
intend to keep it running long-term: source == runtime means a
`git pull`/`checkout`/worktree switch changes files out from under a
running service. See [`install.md`](install.md) "Producer install" for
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
