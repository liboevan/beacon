# Beacon v2 architecture

> 中文: [中文版](architecture-v2.md)

> **Status: v2 Phase 1 and Phase 2 are both implemented (Phase 2 now
> includes this wrap-up round: the adapters/ layering + split installers +
> AI deploy runbook), on the `v2-wrapup` branch, not yet merged into `main`
> or shipped/deployed.** This document captures the target architecture for
> this version; the Phase 1 and Phase 2 lines under "Phase progress" below
> have been implemented and verified (see [`serve.en.md`](serve.en.md) "What
> Phase 1 verified", this repo's Phase 2 verification notes, and this wrap
> -up round's adapter-split/parity verification notes). Going forward there's
> no more "Phase N" numbering -- just an open-ended "future candidates" list
> at the end. The rest of this document (goal, core principle, protocol
> design, reachability, etc.) describes the full target shape, not a
> "what's done" checklist — implemented scope is tracked in
> [`serve.en.md`](serve.en.md), [`event-schema.en.md`](event-schema.en.md)
> "source/host", [`config.en.md`](config.en.md) "sources", and
> [`deploy-runbook.en.md`](deploy-runbook.en.md). The v1 behavior still
> running today (single-machine, Windows widget + Claude Code hook on WSL
> or native Windows, i.e. anything outside `BEACON_TRANSPORT`'s default) is
> described in [`lamp-semantics.en.md`](lamp-semantics.en.md) (the 3-lamp
> model + the per-session state machine), [`install.en.md`](install.en.md)
> (the two host topologies, install, repo layout), and the repo root
> [`README.en.md`](../README.en.md) (project overview).
>
> **Note on reachability:** actually making a remote producer's
> `beacon-serve` reachable from the widget's machine (Tailscale, VPN, LAN
> routing/firewall rules, etc.) is Evan's own network setup — out of scope
> for Beacon's own code/docs beyond this note. What Beacon itself does is:
> bind `0.0.0.0` with bearer-token auth (Phase 2) and let the widget poll
> whatever address(es) you configure in `sources`.

## Goal

Support multiple widgets observing sessions across multiple hosts (PC WSL,
a laptop, a headless NUC), and multiple agent tools — not just Claude Code —
while keeping `beacon-serve` and the widget itself tool-agnostic.

## Core principle: producer stack follows the agent

On every machine where an agent runs (WSL or plain Linux), the **producer
stack** runs locally and OS-agnostically:

- an **adapter** (`adapters/claude/` is the Claude Code adapter) that
  normalizes that tool's own lifecycle events into the common Beacon
  protocol, writing per-session JSON to a **local** directory on that host —
  no longer cross-writing to the Windows filesystem (in v1, the WSL hook
  writes to `/mnt/c/Users/<user>/.beacon/sessions/`; in v2 each machine
  writes to its own local directory, removing that cross-filesystem write);
- **`beacon-serve`**: a tiny local service that reads that directory and
  exposes the state over HTTP, read-only. On the same host it can also take
  the adapter's events directly, so that no process starts per event (see
  [`serve.en.md`](serve.en.md) "Ingest").

The widget is a pure consumer, tool- and host-agnostic — it only speaks the
protocol.

### The `adapters/` layering (2026-07 wrap-up)

**The adapter is the only component aware of a specific tool** —
`beacon-serve` and the widget are both tool-agnostic. That principle is now
expressed in the directory layout itself:

```
adapters/
├── _lib/                Shared, tool-agnostic core -- the sid-file atomic
│                         read-merge-write, the working/waiting/bg_done
│                         state machine (main_turn + active-subagent count +
│                         the Notification/bg_done rules), the never-raise
│                         wrapper. beacon-adapter.sh (bash) +
│                         beacon_adapter_engine.py (the state-machine
│                         engine) + beacon-adapter.ps1 (the PowerShell twin,
│                         function Invoke-BeaconAdapterEvent). Knows nothing
│                         about "Claude" or "hook_event_name" -- consumes
│                         only a tool-agnostic "normalized envelope" (see
│                         beacon-adapter.sh's header for the contract).
├── claude/               The Claude Code adapter -- hook.sh/hook.ps1
│                         (translate Claude Code's own 8 events into the
│                         envelope _lib expects; the ONLY place Claude
│                         -specific logic lives, e.g. the
│                         `<task-notification>` system-injected-prompt
│                         ignore rule), install.sh/uninstall.sh
│                         (settings.json binding), README.md (event mapping
│                         + quirks).
└── TEMPLATE.md           Guide + minimal skeleton for writing a new tool's
                          adapter (contract, state model, never-raise rule,
                          reusing _lib, checklist).
```

Adding a new tool (a future `reasonix`, `opencode`, ...) just means adding
`adapters/<tool>/`, reusing the state machine already in `adapters/_lib/` --
no change needed to `beacon-serve` or the widget. The install side splits
to match: `install/install-serve.sh` (installs `beacon-serve` only, once
per host) + `install/install-adapter.sh <tool>` (once per agent tool) --
see [`install.en.md`](install.en.md) "Producer install" and
[`deploy-runbook.en.md`](deploy-runbook.en.md) for the full deploy order.

## The protocol (the one thing to standardize/version)

The core of the per-session record: v1's fields plus two identifiers. Later
additive fields (`reason`, `ask`, `since`, `name`, `pid`, ...) are listed in
[`event-schema.en.md`](event-schema.en.md), the full field reference:

```json
{
  "sid": "<session_id>",
  "source": "claude",
  "host": "pc-wsl",
  "who": "nikita #a1b2",
  "task": "traffic-light widget",
  "state": "working|waiting|bg_done|idle",
  "ts": 1737000000,
  "cwd": "/home/dev/projects/myrepo",
  "msg": "optional last-assistant snippet"
}
```

| Field | Meaning |
|-------|---------|
| `sid` | Session id (v1 field, unchanged — see [`event-schema.en.md`](event-schema.en.md)) |
| `source` | **New.** The agent tool that produced this record: `claude` \| `mimo` \| `opencode` \| … |
| `host` | **New.** The machine identifier that produced this record (e.g. `pc-wsl`, `laptop`, `nuc`) |
| `who` / `task` / `state` / `ts` / `cwd` / `msg` | From v1; `state` has since gained `idle` (see [`event-schema.en.md`](event-schema.en.md)) |

`beacon-serve` and the widget only handle/display data per this protocol —
adding a new tool just means adding an adapter that emits the same protocol;
adding a new platform relies on the `source`/`host` fields for the widget to
group/tag/extend by, with no changes to the widget's own code.

**v1 → v2 compatibility**: `source`/`host` are additive fields. Older
records that don't carry them are handled back-compat — missing values are
defaulted or derived in place (e.g. `source` defaults to `claude`, `host`
defaults to the local hostname or `localhost`); every later
field is optional in the same way.

## beacon-serve

- Reads the local sessions directory on that host; `GET /sessions` returns
  a JSON array of the current records.
- **Auth**: bearer **token**.
- **Binding**: the module's own bare/manual-run default is `127.0.0.1`
  (loopback only). The INSTALLED service (`install/install-producer.sh`'s
  systemd unit) binds `0.0.0.0` by default instead (v2 Phase 2) — every
  interface, not one chosen interface — so it's reachable over the LAN or
  whatever VPN you've set up; the bearer token is the sole access-control
  boundary at that point (no IP allowlist). Overridable at install time via
  `BEACON_SERVE_HOST` if you want a given install to stay loopback-only.
  See [`serve.en.md`](serve.en.md) "Binding" for the full security note.
- **Ingest, local only**. A second listener on `127.0.0.1` takes this host's
  own Claude Code events from `type: "http"` hooks and applies them with the
  adapter's own translation and the shared engine, in-process. It is the fast
  path for an agent and a `beacon-serve` on one machine; the command hook stays
  the path for a host without `beacon-serve`. Both write the same records.
- **Read-only toward consumers**. Nothing a consumer sends writes or deletes
  anything in the sessions directory. Leftover session files are collected on the
  producer side by the engine (see [`event-schema.en.md`](event-schema.en.md) "Internal hook
  bookkeeping"); in local-dir mode the widget's `SessionStore.Load` also applies
  `drop_minutes`. A headless host with no widget is cleaned up too, as long as
  events still arrive there.
- **Transport: HTTP polling first.** The widget does a `GET` against each
  source on a fixed interval. Rationale (with the numbers): payload is
  <1KB, request rate is a few req/s, latency of at most one poll interval
  is fine for an ambient light, and it's stateless — self-healing (either
  side restarting, the next poll just picks back up, no reconnect/handshake
  logic needed).
- **SSE is a documented future upgrade** (server→client push, one-way, same
  token auth, built-in auto-reconnect — chosen over WebSocket, whose
  bidirectional channel is unnecessary complexity for this use case). The
  protocol (the JSON above) is transport-independent, so adding SSE later
  won't require changing a single field of it.

## Widget: multi-source consumer

- Config `sources`: a list of `{ name, url, token, enabled }` entries
  (`localhost` for the same machine, a remote address for other hosts —
  reachability itself is your own VPN/LAN concern, not something this list
  configures). `name` is a short display label; `enabled` (default `true`)
  lets a source be paused from the settings menu without deleting it.
- **Concurrent polling with a short per-source timeout** (v2 Phase 2): every
  enabled source is fetched at once (not one after another), each against
  its own ~2-3s `HttpClient` timeout, so one slow/unreachable source can
  never delay any other source's result or hold up the poll tick beyond
  that one source's own timeout.
- The widget merges results by **`host` + `sid`**, reducing them to the same
  3 lamps across every source.
- The context line tags entries by host/source, e.g. `🔴 [NUC/claude] …`.
- **Per-source degrade**: a source that fails or times out THIS tick
  contributes zero sessions this tick (dropped from the reduction, never
  shown as stale-but-live), without affecting any other source's sessions —
  this is timeout-driven and per-source, not a shared/global failure state.
- **Per-source enable/disable** (v2 Phase 2): a source with `enabled: false`
  is filtered out before any request is made — zero HTTP requests for that
  source, not a fast no-op — via a checkable "Sources" submenu item (one per
  configured source, labeled by `name`) in the settings menu; toggling
  persists to `config.json` and takes effect the very next poll tick. Lets
  you quickly pause a remote source (e.g. the office PC when away) without
  deleting its config entry.
- The widget remains read-only — it never prunes any source's data; cleanup
  stays the producer's job.

## Reachability

Reachability — whether a widget on one machine can actually route to a
`beacon-serve` on another (Tailscale, other VPN, plain LAN, firewall/NAT
traversal, etc.) — is Evan's own network setup, not something Beacon's code
or installers configure. Beacon's own job stops at: `beacon-serve` binds
`0.0.0.0` with bearer-token auth (see "beacon-serve" above), and the widget
polls whatever address you put in its `sources` config. Nothing further is
documented here by design — see the top-of-document note.

## GUI config (settings menu) + config layout

- Move a set of common toggles into the right-click settings menu: Mode,
  Tray Style (already there), plus `off_style` (neutral/tinted),
  `working_effect` (solid/pulse), `pin_all_desktops` (on/off), and a
  `background_opacity` preset submenu (100/75/50/25/0%). Low-frequency
  numeric keys (colors, timings, thresholds) stay JSON-only, not in the
  menu.
- Config file: move the `_options` annotation block to the **end** of the
  file — it's reference material and shouldn't sit at the top.

## Phase progress

No more "Phase N" numbering — the target architecture for multiple hosts
and multiple agent tools is now fully in place (the two lines below); what
follows is an open-ended "future candidates" list, not a sequenced set of
phases.

- **Phase 1 ✓** (local): `beacon-serve` (polling) + adapter writing to a
  local directory + widget `sources` (HTTP) — verified PC-WSL → PC-Host
  (localhost) first. Implementation detail in [`serve.en.md`](serve.en.md),
  [`event-schema.en.md`](event-schema.en.md)'s "source"/"host" section, and
  [`config.en.md`](config.en.md)'s "sources" section.
- **Phase 2 ✓** (multi-host, **including this wrap-up round**):
  remote-observation readiness — the installed `beacon-serve` binds
  `0.0.0.0` (bearer token as the sole security boundary, see "beacon-serve"
  above) instead of loopback-only, and the widget's multi-source consumer
  gained concurrent polling with a short per-source timeout, timeout-driven
  per-source degrade, and a per-source enable/disable toggle (settings
  menu's "Sources" submenu) — see "beacon-serve" and "Widget: multi-source
  consumer" above. **This wrap-up round fills in the other half of what
  makes "multi-host" actually operable**: the `adapters/` layering by tool
  (see "The `adapters/` layering" above), the split installers
  (`install-serve.sh` + `install-adapter.sh <tool>`, see
  [`install.en.md`](install.en.md)), and an AI-executable deploy runbook
  ([`deploy-runbook.en.md`](deploy-runbook.en.md)) — any new Linux host
  (WSL, a laptop, a headless NUC, ...) now follows the same generic deploy
  path, with no need to plan a dedicated phase for a specific host type
  like "the NUC". Actually setting up cross-host reachability (Tailscale or
  any other VPN/LAN) remains Evan's own separate step, out of scope here —
  see "Reachability" above, and `deploy-runbook.en.md`'s "Reachability:
  prompt the human" section for more concrete, per-topology guidance.
- **Future candidates** (no particular order — whichever is actually
  needed first):
  - **Mixed local + HTTP sources in one widget** (a per-source `type:
    file|http`, so one widget could read a local sessions directory AND poll
    remote `beacon-serve` sources at the same time). **Not supported today** —
    it is strictly either/or: `sources: []` is file mode (local dir only) and
    a non-empty `sources` is HTTP mode (poll only), decided by whether the
    list is empty, and `SourceConfig` is only `{Name, Url, Token, Enabled}`
    with no per-source type field (see `windows/beacon-widget/MainWindow.cs`'s
    `PollAsync` and [`config.en.md`](config.en.md) "`sources` is the mode
    switch"). **Recorded as a future candidate only, not planned work.**
  - **SSE transport** instead of polling (see the design note under
    "beacon-serve" above — the protocol itself doesn't change).
  - Adapters for more agent tools (`reasonix`, `mimo`, `opencode`, ...) —
    follow [`adapters/TEMPLATE.md`](../adapters/TEMPLATE.md).
  - A Feishu consumer (another consumer of `beacon-serve`, parallel to the
    widget, no protocol change needed).
  - A hardware signal light (mapping the 3-state status to a physical
    indicator instead of only a Windows software widget).
