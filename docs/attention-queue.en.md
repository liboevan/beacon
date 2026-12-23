# Attention queue and jump

> 中文: [中文版](attention-queue.md)

The lamps answer "does any session need me"; the queue answers "which one, and
what is it waiting for". Left-click the floating widget or the tray icon to open
it. Click again, press Esc or click elsewhere to close it.

## Groups and order

| Group | Sessions | Order within the group |
|---|---|---|
| `NEEDS YOU` | `waiting` with `reason` `permission` / `question` / `decision` | longest wait first |
| `FINISHED` | `waiting` / `phase_done`, and `bg_done` | most recently finished first |
| `RUNNING` | `working` | most recently started first |
| `SAFE TO CLOSE` | `idle` | most recently finished first |

How a session gets its state:
[`lamp-semantics.en.md`](lamp-semantics.en.md) "Per-session state machine".

Each row shows:

- **Name**: `name` (from `/rename`, the session title or `--name` at launch), else `who`.
- **Detail**: the question or permission text for a row that needs you, what it
  is waiting on for a `⏳` row, "Background task running" for a background row,
  else the last reply or the task.
- **Age**: time in the current state (`since`). Tool calls do not affect it.
  `hook.ps1` records have no `since`, so theirs counts from the last update.
- **`›`**: the row can jump.

A hollow dot marks `FINISHED`; the other groups are filled, `SAFE TO CLOSE` in grey.

The **Lamp guide** at the foot of the window unfolds to explain each lamp and the
border; the right-click menu opens it too.

When a session leaves the queue:
[`lamp-semantics.en.md`](lamp-semantics.en.md) "State-aware staleness".

## Jump

Clicking a row with `›` makes the widget:

1. Raise the Windows Terminal window whose title matches the zellij session. With
   no match it uses the only open window; with several it raises none.
2. Run `wsl.exe -d <distro> -e bash -lc "exec ~/.beacon/bin/adapters/_lib/focus-pane.sh <session> <pane>"`,
   which switches zellij to that tab and pane. It times out after 5 seconds and
   is retried once.

### What is supported

| Environment | Lamps and queue | Jump |
|---|---|---|
| WSL + zellij + Windows Terminal, on the widget's machine | yes | yes |
| WSL + zellij, another terminal program | yes | switches the pane; does not raise that terminal's window |
| tmux, or no multiplexer | yes | no |
| Native Windows (`hook.ps1`) | yes, with the earlier rules | no |
| Sessions on another machine | yes | no |

Jumping also requires:

- A producer installed with `install/install-adapter.sh`, which brings
  `focus-pane.sh`; a `--dev` binding does not install that file.
- A WSL hostname equal to the Windows computer name (the WSL default).
- At least one prompt sent since this version of the hook was installed; the pane
  is recorded then.

### Security

Records received over HTTP are untrusted. The command line is fixed; only the
distro, session and pane are filled in, each must match a strict character
allowlist, and the record's `host` must be this machine. `beacon-serve` stays
read-only and takes no part in a jump.

## Troubleshooting

```bash
# Test the pane switch directly, inside WSL
~/.beacon/bin/adapters/_lib/focus-pane.sh <session> <pane>; echo $?
```

| Exit code | Meaning |
|---|---|
| 0 | focused |
| 2 | bad arguments |
| 3 | pane not found (closed, no such session, or zellij could not run) |
| 4 | zellij failed while switching tab or pane |
| 5 | reached the tab, could not select the pane |

`beacon-widget.exe --focus-pane <distro> <session> <pane>` takes the same path
from the Windows side, without raising a window.

`zellij action focus-pane-id` is not used directly: called from outside the
session, zellij 0.46 returns 0 but leaves the attached client where it was.

## Where it lives

| File | Role |
|---|---|
| `windows/beacon-widget/AttentionQueue.cs` | grouping, order, row text (pure; `--selftest-queue` covers grouping and order) |
| `windows/beacon-widget/QueueWindow.cs` | the queue window |
| `windows/beacon-widget/PaneJumper.cs` | validation, raising the window, calling `wsl.exe` |
| `adapters/_lib/focus-pane.sh` | switching tab and pane in zellij |
