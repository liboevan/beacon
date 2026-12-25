# Beacon

> 中文: [中文版](README.md)

Beacon is an ambient status widget for Claude Code: a live, always-on-top
**3-lamp traffic light** on Windows that reduces every concurrent Claude
Code session (across repos, across agents) down to whether any needs your
input, any finished quietly in the background, or any is still running.
Click it for the [attention queue](docs/attention-queue.en.md): which session,
what it waits for, and one more click to jump to its terminal.

## The 3 lamps (quick reference)

| Lamp | State | Meaning |
|------|-------|---------|
| 🔴 Red | `waiting` | Needs you — a permission, answer or decision (blinks), or the turn just ended with nothing running (solid) |
| 🟡 Amber | `bg_done` | A background subagent finished after you'd already stopped watching that turn |
| 🟢 Green | `working` | Busy — main turn in progress, a background task still running, or the reply said it is waiting on something |

Jumping currently needs WSL + zellij + Windows Terminal on the widget's own
machine; the lamps and the queue work with any terminal.

Full state machine and rendering rules: [`docs/lamp-semantics.en.md`](docs/lamp-semantics.en.md).

## Quick start (file mode — the default, single box)

The simplest setup, and the one most people want: Claude Code and the widget
on the SAME Windows box, no remote viewing, and **no `beacon-serve` at all**.
Three steps:

```bash
# 1. Build the widget (Windows exe, via Docker -- no local .NET needed)
cd /path/to/beacon
./build-widget.sh

# 2. Wire the hook into Claude Code's settings.json (WSL or native-Windows --
#    see docs/install.en.md for the exact block to paste in, or an optional installer)

# 3. Run the widget (leave sources at its default [] in config.json -- that IS
#    file mode: the widget reads the local sessions dir, no HTTP / token / beacon-serve)
& "C:\path\to\beacon\windows\beacon-widget\publish\beacon-widget.exe"

# 3b. (optional) install it properly instead -- copies the exe to a stable
#     per-user location, creates Start Menu + startup shortcuts:
& "C:\path\to\beacon\windows\beacon-widget\publish\beacon-widget.exe" --install
```

Beacon works whether Claude Code runs in WSL or natively on Windows; the
widget always runs on Windows either way. Full install steps for both
topologies, prerequisites, uninstall, and manual testing:
[`docs/install.en.md`](docs/install.en.md).

### Advanced: multi-host / remote viewing (serve mode)

If you want to view sessions from **another machine** (the widget on a
different host than Claude Code), that's **serve mode**: run a `beacon-serve`
on each producer host and put `{url, token}` entries in the widget's
`sources`. This is an optional advanced path most single-box users don't need
— see [`docs/install.en.md`](docs/install.en.md) "Producer install" and
[`docs/deploy-runbook.en.md`](docs/deploy-runbook.en.md) (the from-scratch
deploy + self-verify runbook for both modes, starting at its "Mode decision
tree").

## Doc index

| Doc | Covers |
|-----|--------|
| [`docs/lamp-semantics.en.md`](docs/lamp-semantics.en.md) | Canonical spec — the 3-lamp model, the hook's per-session state machine, widget rendering (surfaces, tray style, opacity, border, off-lamp style, virtual-desktop pin), lamp effects (green-pulse / entry-pulse / red-escalation / idle-heartbeat), widget border health (source reachability, degraded/blackout, idle-heartbeat coupling), worked examples |
| [`docs/attention-queue.en.md`](docs/attention-queue.en.md) | Attention queue and jump — groups and order, supported terminal setups, troubleshooting |
| [`docs/config.en.md`](docs/config.en.md) | Full `config.json` key reference (JSONC support, first-run template, window position) |
| [`docs/install.en.md`](docs/install.en.md) | Two host topologies, prerequisites, install/uninstall (manual + installer) for both, widget build, manual testing, repo layout |
| [`docs/event-schema.en.md`](docs/event-schema.en.md) | The per-session JSON contract, the 8 Claude Code hook events consumed, toasts, hook variant parity (bash vs. PowerShell) |
| [`docs/architecture-v2.en.md`](docs/architecture-v2.en.md) | **v2 — the next-version architecture for multiple hosts and agent tools. Phase 1 (`beacon-serve` + adapter local writes + widget multi-`sources`) and Phase 2 (`beacon-serve` binds `0.0.0.0` + widget concurrent polling/timeout degrade/per-source enable-disable, including the 2026-07 wrap-up's `adapters/` layering + split installers) are both implemented, on the `v2-wrapup` branch, not yet merged/shipped; no more "Phase N" numbering going forward — just an open-ended future-candidates list.** adapter + `beacon-serve` + multi-source widget, protocol extension (`source`/`host`), reachability, phase progress |
| [`docs/serve.en.md`](docs/serve.en.md) | **v2 Phase 1/2 (implemented, `v2-wrapup` branch).** `beacon-serve` — HTTP service reference: read-only endpoint, local-only ingest of this host's own hook events, auth, binding (the installed service defaults to `0.0.0.0`), CLI/env vars, wiring into the widget's `sources` |
| [`docs/deploy-runbook.en.md`](docs/deploy-runbook.en.md) | **2026-07 wrap-up.** Deploy runbook for a zero-prior-context AI agent — decision tree, exact deploy command sequence, self-verify checklist, per-topology reachability prompts |

## Design decisions (summary)

- **Independent pieces, one contract.** The hook and the widget never call
  each other directly — they only agree on a per-session JSON file's shape.
  See [`docs/event-schema.en.md`](docs/event-schema.en.md).
- **Background completion is its own state** (`bg_done`), so a subagent
  finishing while you're away lights amber instead of a false red. See
  [`docs/lamp-semantics.en.md`](docs/lamp-semantics.en.md).
- **Never-raise hook.** Every write/subprocess call is wrapped so failure is
  silent — the hook always exits 0 and never blocks a Claude Code turn.
- **Compiled C# WPF widget, built in Docker.** No local .NET dependency to
  build or run; single-instance guard; Per-Monitor-V2 DPI aware. See
  [`docs/install.en.md`](docs/install.en.md).
- **Manual-first install.** Paste-in `settings.json` blocks are the primary
  path; merge-installer scripts are an optional convenience, never silent.
  See [`docs/install.en.md`](docs/install.en.md).
- **Widget self-install (`--install`/`--uninstall`).** One-shot copy to a
  stable per-user location, config template written, Start Menu + startup
  shortcuts created — never requires elevation, never touches the
  firewall/network. See [`docs/install.en.md`](docs/install.en.md) "Widget
  self-install".
