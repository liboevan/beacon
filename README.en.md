# Beacon

> 中文: [中文版](README.md)

Beacon is an ambient status widget for Claude Code: a live, always-on-top
**3-lamp traffic light** on Windows that reduces every concurrent Claude
Code session (across repos, across agents) down to whether any needs your
input, any finished quietly in the background, or any is still running —
no per-session list to scan.

## The 3 lamps (quick reference)

| Lamp | State | Meaning |
|------|-------|---------|
| 🔴 Red | `waiting` | Needs you — turn ended with nothing running, or a permission/input prompt fired |
| 🟡 Amber | `bg_done` | A background subagent finished after you'd already stopped watching that turn |
| 🟢 Green | `working` | Busy — main turn in progress, or a subagent still running |

Full state machine and rendering rules: [`docs/lamp-semantics.en.md`](docs/lamp-semantics.en.md).

## Quick start

```bash
# 1. Build the widget (Windows exe, via Docker -- no local .NET needed)
cd /path/to/beacon
./build-widget.sh

# 2. Wire the hook into Claude Code's settings.json (WSL or native-Windows --
#    see docs/install.en.md for the exact block to paste in, or an optional installer)

# 3. Run the widget
& "C:\path\to\beacon\windows\beacon-widget\publish\beacon-widget.exe"
```

Beacon works whether Claude Code runs in WSL or natively on Windows; the
widget always runs on Windows either way. Full install steps for both
topologies, prerequisites, uninstall, and manual testing:
[`docs/install.en.md`](docs/install.en.md).

## Doc index

| Doc | Covers |
|-----|--------|
| [`docs/lamp-semantics.en.md`](docs/lamp-semantics.en.md) | Canonical spec — the 3-lamp model, the hook's per-session state machine, widget rendering (surfaces, tray style, opacity, border, off-lamp style, virtual-desktop pin), worked examples |
| [`docs/config.en.md`](docs/config.en.md) | Full `config.json` key reference (JSONC support, first-run template, window position) |
| [`docs/install.en.md`](docs/install.en.md) | Two host topologies, prerequisites, install/uninstall (manual + installer) for both, widget build, manual testing, repo layout |
| [`docs/event-schema.en.md`](docs/event-schema.en.md) | The per-session JSON contract, the 5 Claude Code hook events consumed, toasts, hook variant parity (bash vs. PowerShell) |

## Design decisions (summary)

- **Independent pieces, one contract.** The hook and the widget never call
  each other directly — they only agree on a per-session JSON file's shape.
  See [`docs/event-schema.en.md`](docs/event-schema.en.md).
- **Three states, not two** (`working`/`waiting`/`bg_done`), so a subagent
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
</content>
