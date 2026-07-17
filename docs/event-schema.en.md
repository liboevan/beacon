# Event schema

> 中文: [中文版](event-schema.md)

The standard interface between Beacon's two halves: the per-session JSON
contract the hook writes and the widget polls, plus the Claude Code hook
events the hook consumes to decide what to write. See
[`lamp-semantics.en.md`](lamp-semantics.en.md) for how these states are
reduced into the 3 lamps, [`config.en.md`](config.en.md) for the `toast`
config key referenced below, and the repo root
[`README.en.md`](../README.en.md) for the wider project overview.

## Architecture: two halves, one contract

Beacon is independent pieces that share **one contract**: a JSON file per
session. Nothing calls anything else directly.

```
Claude Code (WSL)                          Windows
┌─────────────────────┐                    ┌──────────────────────────┐
│ hook/beacon-hook.sh  │  writes JSON file  │ windows/beacon-widget/   │
│ (UserPromptSubmit /  │ ─────────────────► │ beacon-widget.exe        │
│  Notification / Stop)│  one file per sid  │ (WPF, polls every 1-2s,  │
└─────────────────────┘                    │  reduces to 3 lamps)     │
                                            └──────────────────────────┘
Claude Code (native Windows)               Windows (same box)
┌─────────────────────┐                    ┌──────────────────────────┐
│ hook/beacon-hook.ps1 │  writes JSON file  │ windows/beacon-widget/   │
│ (same 5 events)      │ ─────────────────► │ beacon-widget.exe        │
│                      │  one file per sid  │ (same file, same         │
└─────────────────────┘                    │  directory)              │
        │                                   └──────────────────────────┘
        └─ also fires a Windows toast (gated by config "toast")
```

- **`hook/beacon-hook.sh`** — the WSL hook. Bound to Claude Code's
  `UserPromptSubmit`, `Notification`, `Stop`, `SubagentStart`, and
  `SubagentStop` hooks. On every event it read-merge-writes that session's
  status file, then optionally fires a Windows toast via `powershell.exe`
  interop.
- **`hook/beacon-hook.ps1`** — the native-Windows hook. Same five events,
  same read-merge-write logic, same toast gating — just running directly in
  PowerShell with no WSL/interop step, since Claude Code and the toast APIs
  are already on the same box. See "Hook variant parity" below for exactly
  how it mirrors `beacon-hook.sh`.
- **`windows/beacon-widget/`** — a compiled C# WPF app (`beacon-widget.exe`).
  Polls the session-status directory on a timer and reduces every session
  file to 3 lamps (red/amber/green) + a one-line context label — never a
  per-session list. See [`lamp-semantics.en.md`](lamp-semantics.en.md).
  Reused as-is regardless of which hook variant is feeding it.

Claude Code can run either in WSL or natively on Windows (the widget always
runs on Windows either way) — see [`install.en.md`](install.en.md) "Two host
topologies" for which hook variant and `settings.json` to bind for each case.

## Hook events consumed

The hook (`hook/beacon-hook.sh` for WSL, `hook/beacon-hook.ps1` for
native-Windows — see "Hook variant parity" below) is bound to five Claude
Code hook events:

| Event | Fields the hook reads | Used for |
|-------|------------------------|----------|
| `UserPromptSubmit` | `hook_event_name`, `session_id`, `cwd`, `agent_type`, `prompt` | Starts a turn: `main_turn = working`, `state = working`, `task` set from the first ~40 chars of `prompt` |
| `Notification` | `hook_event_name`, `session_id`, `cwd`, `agent_type`, `message` | `state = working` if a subagent is still active, else `waiting` (needs you) — mirrors `Stop`'s count check |
| `Stop` | `hook_event_name`, `session_id`, `cwd`, `agent_type`, `last_assistant_message` | Ends a turn: `main_turn = ended`; `state = working` if a subagent is still active, else `waiting`. `msg` set from a ~110-char snippet of `last_assistant_message` |
| `SubagentStart` | `hook_event_name`, `session_id`, `agent_id` | Adds `agent_id` to the active-subagent set for that main session; `state = working` |
| `SubagentStop` | `hook_event_name`, `session_id`, `agent_id`, `exit_reason` | Removes `agent_id` from the active-subagent set; `state = bg_done` if that drains the set to 0 while the main turn has ended, else `working` |

`session_id` is always the **main** session's id, even on `SubagentStart`/
`SubagentStop` — that's how the hook keys its internal per-session
bookkeeping (see [`lamp-semantics.en.md`](lamp-semantics.en.md)'s state
machine). `agent_type`/`cwd` on a `SubagentStart`/`SubagentStop` payload
describe the *subagent*, not the parent session, so the hook deliberately
does not use them to overwrite the sid file's `who`/`cwd` fields for those
two events (see `identity=False` in `beacon-hook.sh`'s `write_sid()`).

Any other `hook_event_name` is silently ignored (never-raise contract: the
hook always exits 0 regardless).

## Toasts (hook side effect)

Beyond writing the sid file, the hook can also fire a Windows toast (WinRT),
gated by the `toast` config key (read out of the same `config.json` the
widget uses — see [`config.en.md`](config.en.md)):

| `toast` value | Behavior |
|----------------|----------|
| `red` (default)| Toast only on `Notification` (this is exactly the event whose sid-file write logic is described in the "Hook events consumed" table above — the toast fires whenever that event fires, regardless of which `state` it ends up writing) |
| `all`          | Toast on both `Notification` and `Stop` |
| `off`          | Never toast |

`UserPromptSubmit`, `SubagentStart`, and `SubagentStop` never toast, at any
level — a background-completion toast is a plausible future addition, not
implemented here.

An env var `BEACON_TOAST` (`red`/`all`/`off`) overrides the config file, for
quick manual testing (see [`install.en.md`](install.en.md) "Manual testing").

The hook tolerates the same `//` comments / trailing commas in `config.json`
that the widget's loader does (see [`config.en.md`](config.en.md)), so a
fresh, untouched, fully-commented first-run file is honored immediately —
not just after the widget's own read-modify-write has stripped the comments
back out.

## The per-session sid file (the contract)

One JSON file per session, named after the Claude Code `session_id`:

```
Windows path: C:\Users\<user>\.beacon\sessions\<sid>.json
From WSL:     /mnt/c/Users/<user>/.beacon/sessions/<sid>.json
```

The Windows username is resolved dynamically at hook runtime (via
`cmd.exe /c "echo %USERPROFILE%"`, falling back to
`powershell.exe -Command '$env:USERPROFILE'`, then `wslpath -u`) — nothing is
hardcoded, and the result is cached per-run in
`${TMPDIR:-/tmp}/claude-beacon/winprofile.cache` to avoid spawning a Windows
process on every hook invocation. The native-Windows hook needs none of this
— see "Hook variant parity" below.

```json
{
  "sid": "<session_id>",
  "who": "nikita #a1b2",
  "task": "traffic-light widget",
  "state": "working|waiting|bg_done",
  "ts": 1737000000,
  "cwd": "/home/dev/projects/myrepo",
  "msg": "optional last-assistant snippet"
}
```

| Field | Meaning |
|-------|---------|
| `sid` | Claude Code `session_id` — also the filename (minus `.json`) |
| `who` | `agent_type` if the hook payload has one, else the repo basename (`cwd`'s last path segment); a `#<last-4-of-sid>` tiebreaker is appended so two same-agent sessions still read as distinct. Only ever set from a main-session event (`UserPromptSubmit`/`Notification`/`Stop`) — a `SubagentStart`/`SubagentStop` never overwrites it |
| `task` | First ~40 chars of the most recent user prompt (only `UserPromptSubmit` carries `prompt`; every other event preserves whatever `task` was already on file) |
| `state` | One of `working` / `waiting` / `bg_done` — see [`lamp-semantics.en.md`](lamp-semantics.en.md) for the full transition table |
| `ts` | Unix seconds of the last write — the widget uses this for age/staleness (`stale_minutes`, `drop_minutes`, `done_blink_seconds`) |
| `cwd` | Main session's working directory, as reported by the hook payload. Same "only main-session events set this" rule as `who` |
| `msg` | Optional. Populated on `Stop` with a ~110-char snippet of `last_assistant_message`. Untouched by every other event, so it always reflects the last completed turn |

The hook writes each file via a temp-file-then-`rename` (atomic on the same
filesystem), so the widget's poll never sees a half-written file — a
malformed read there is treated as "skip this tick, try again next tick,"
never a crash. The widget never writes these files, only reads them
(`SessionRecord.cs`/`SessionStore.cs`).

**Never-raise contract**: every filesystem write, every subprocess call, and
the whole JSON parse/merge/write path is wrapped so failure is silent. The
script always exits `0`. If Windows interop isn't reachable (e.g.
`cmd.exe`/`powershell.exe` not on `PATH`, or the profile can't be resolved),
the hook simply skips the sid-file write and/or the toast for that event —
it never blocks or breaks a Claude Code turn.

## Internal hook bookkeeping (not part of the widget contract)

Separate from the sid file above, the hook keeps its own small per-session
tracking file purely for itself — the widget never reads it:

```
${TMPDIR:-/tmp}/claude-beacon/agents/<sid>.json
```

```json
{"main_turn": "working|ended", "agents": ["agentId1", "agentId2"], "anon": 0}
```

- `main_turn` — set by `UserPromptSubmit`/`Stop` (see
  [`lamp-semantics.en.md`](lamp-semantics.en.md)).
- `agents` — the active-subagent id set, from `SubagentStart`/`SubagentStop`.
- `anon` — a fallback counter for `SubagentStart`/`SubagentStop` events that
  arrive without an `agent_id` (best-effort; never lets the count go
  negative).

Reads/writes to this file are guarded with an `flock`-based exclusive lock
(`agents/<sid>.lock`) so a burst of near-simultaneous `SubagentStart`/
`SubagentStop` invocations can't lose an increment/decrement to a race.

Both hooks also append raw per-event debug lines to a shared log:
`${TMPDIR:-/tmp}/claude-beacon/debug.log` (WSL) /
`%TEMP%\claude-beacon\debug.log` (native-Windows) — one line per payload
received, regardless of whether the sid-file write or toast succeeded.

## Hook variant parity

`hook/beacon-hook.sh` (WSL) and `hook/beacon-hook.ps1` (native-Windows) both
implement the full event set and state machine above — same 5 events, same
`working`/`waiting`/`bg_done` states, same transition table, same
`main_turn` + active-subagent-count bookkeeping, same never-raise guarantee.
A few implementation notes where the Windows-native path necessarily
differs in mechanism (not behavior):

| Concern | `beacon-hook.sh` (bash) | `beacon-hook.ps1` (PowerShell) |
|---------|-------------------------|----------------------------------|
| Reads the hook payload | From stdin | `[Console]::In.ReadToEnd()` |
| Resolves `C:\Users\<user>\...` | Via `cmd.exe`/`powershell.exe`/`wslpath`, cached in `${TMPDIR}/claude-beacon/winprofile.cache` | Uses `$env:USERPROFILE` directly — no cross-OS resolution needed, already on Windows |
| Writes sid file to | `/mnt/c/Users/<user>/.beacon/sessions/<sid>.json` | `%USERPROFILE%\.beacon\sessions\<sid>.json` — same file, same directory the widget polls |
| `who` discriminator | `agent_type` or repo basename + `#<last-4-of-sid>` | Identical logic, byte-for-byte same values for the same payload |
| Per-session bookkeeping (`main_turn` + active-subagent set) | JSON file under `${TMPDIR}/claude-beacon/agents/<sid>.json` | Same shape, same location under `$env:TEMP\claude-beacon\agents\<sid>.json` |
| Cross-process lock on that bookkeeping file | `flock` on `agents/<sid>.lock` | A named, cross-process `System.Threading.Mutex` (`Global\BeaconAgentState_<sid>`) — the native-Windows equivalent of the same exclusive-lock guarantee |
| Atomic sid-file write | Temp file + `os.replace` | Temp file + `Move-Item -Force` — same same-filesystem-rename guarantee |
| Toast | Shells out to `powershell.exe` for the WinRT toast block | Same WinRT toast XML, invoked in-process (no shell-out needed) — same `toast` config gating, same `BEACON_TOAST` env override |
| Debug log | `${TMPDIR:-/tmp}/claude-beacon/debug.log` | `$env:TEMP\claude-beacon\debug.log` — same raw-payload-per-line format |

`hook/beacon-hook.ps1` is bound via `windows/install-hook.ps1` (see
[`install.en.md`](install.en.md)), not `hook/install.sh` — that installer
targets WSL's `settings.json`, this one targets Windows' own.
</content>
