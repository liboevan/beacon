# Event schema

> 中文: [中文版](event-schema.md)

The standard interface between Beacon's two halves: the per-session JSON
contract the hook writes and the widget polls, plus the Claude Code hook
events the hook consumes to decide what to write. See
[`lamp-semantics.en.md`](lamp-semantics.en.md) for how these states are
reduced into the 3 lamps, [`config.en.md`](config.en.md) for the `toast`
config key referenced below, and the repo root
[`README.en.md`](../README.en.md) for the wider project overview.

> **v2 Phase 1 (implemented on the `v2-phase1` branch, see
> [`serve.en.md`](serve.en.md)):** this contract now has a third consumer —
> `beacon-serve` (read-only HTTP, exposing one producer host's sessions
> directory to the widget's multi-`sources` consumer). The contract itself
> is unchanged, just two additive fields, `source`/`host` (see "The
> per-session sid file" below), and the hook's default sid-file write
> location moved from the cross-filesystem Windows mount to the producer
> host's own local directory — see "Where the sid file is written
> (`BEACON_TRANSPORT`)" below.

## Architecture: two halves, one contract

Beacon is independent pieces that share **one contract**: a JSON file per
session. Nothing calls anything else directly.

```
Claude Code (WSL)                              Windows
┌─────────────────────────┐                    ┌──────────────────────────┐
│ adapters/claude/hook.sh  │  writes JSON file  │ windows/beacon-widget/   │
│ (UserPromptSubmit /      │ ─────────────────► │ beacon-widget.exe        │
│  Notification / Stop /   │  one file per sid  │ (WPF, polls every 1-2s,  │
│  SubagentStart/Stop /    │                    │  reduces to 3 lamps)     │
│  PreToolUse/PostToolUse/ │                    │                          │
│  SessionEnd)             │                    │                          │
└─────────────────────────┘                    └──────────────────────────┘
Claude Code (native Windows)                   Windows (same box)
┌─────────────────────────┐                    ┌──────────────────────────┐
│ adapters/claude/hook.ps1 │  writes JSON file  │ windows/beacon-widget/   │
│ (same 8 events)          │ ─────────────────► │ beacon-widget.exe        │
│                          │  one file per sid  │ (same file, same         │
└─────────────────────────┘                    │  directory)              │
        │                                       └──────────────────────────┘
        └─ also fires a Windows toast (gated by config "toast")
```

- **`adapters/claude/hook.sh`** — the WSL hook. Bound to Claude Code's
  `UserPromptSubmit`, `Notification`, `Stop`, `SubagentStart`,
  `SubagentStop`, `PreToolUse`, `PostToolUse`, and `SessionEnd` hooks
  (`PreToolUse`/`PostToolUse` are the v2 wrap-up Pass B keep-alive -- see the
  `touch` row in "Hook events consumed" below; `SessionEnd` is the
  closed-session zombie fix -- see the `session_end` row). On every event it
  read-merge-writes that session's status file (or, for `SessionEnd`,
  deletes it), then optionally fires a Windows toast via `powershell.exe`
  interop.
- **`adapters/claude/hook.ps1`** — the native-Windows hook. Same eight
  events, same read-merge-write logic, same toast gating — just running
  directly in PowerShell with no WSL/interop step, since Claude Code and the
  toast APIs are already on the same box. See "Hook variant parity" below for
  exactly how it mirrors `hook.sh`.
- **`windows/beacon-widget/`** — a compiled C# WPF app (`beacon-widget.exe`).
  Polls the session-status directory on a timer and reduces every session
  file to 3 lamps (red/amber/green) + a one-line context label — never a
  per-session list. See [`lamp-semantics.en.md`](lamp-semantics.en.md).
  Reused as-is regardless of which hook variant is feeding it.

Claude Code can run either in WSL or natively on Windows (the widget always
runs on Windows either way) — see [`install.en.md`](install.en.md) "Two host
topologies" for which hook variant and `settings.json` to bind for each case.

## Hook events consumed

The hook (`adapters/claude/hook.sh` for WSL, `adapters/claude/hook.ps1` for
native-Windows — see "Hook variant parity" below) is bound to eight Claude
Code hook events:

| Event | Fields the hook reads | Used for |
|-------|------------------------|----------|
| `UserPromptSubmit` | `hook_event_name`, `session_id`, `cwd`, `agent_type`, `prompt` | Starts a turn: `main_turn = working`, `state = working`, `reason` cleared, `task` set from the first ~40 chars of `prompt` |
| `Notification` | `hook_event_name`, `session_id`, `cwd`, `agent_type`, `message` | `state = working` if a subagent is still active, else `waiting` (needs you) — mirrors `Stop`'s count check. When it writes `waiting`, also sets `reason` — `"permission"` if this is a genuine mid-turn ask (`main_turn == working`), else `"phase_done"` (an idle nudge after the turn already ended) |
| `Stop` | `hook_event_name`, `session_id`, `cwd`, `agent_type`, `last_assistant_message` | Ends a turn: `main_turn = ended`; `state = working` if a subagent is still active, else `waiting` with `reason = "phase_done"`. `msg` set from a ~110-char snippet of `last_assistant_message` |
| `SubagentStart` | `hook_event_name`, `session_id`, `agent_id` | Adds `agent_id` to the active-subagent set for that main session; `state = working`, `reason` cleared |
| `SubagentStop` | `hook_event_name`, `session_id`, `agent_id`, `exit_reason` | Removes `agent_id` from the active-subagent set; `state = bg_done` if that drains the set to 0 while the main turn has ended, else `working` — either way `reason` cleared |
| `PreToolUse` | `hook_event_name`, `session_id` | **Keep-alive (v2 wrap-up Pass B)**: the shared engine's `touch` op — re-stamps `ts` only, leaving `state`, `reason`, and every other field untouched. Silently skipped if this sid has no record file yet (shouldn't normally happen -- `turn_start` should already have written one) |
| `PostToolUse` | `hook_event_name`, `session_id` | Same `touch` op as `PreToolUse` — both are bound so `ts` refreshes both right before and right after each tool call |
| `SessionEnd` | `hook_event_name`, `session_id` | **Closed-session zombie fix**: the shared engine's `session_end` op — deletes that session's sid file (and its private bookkeeping file, see "Internal hook bookkeeping" below) so a closed session contributes to no lamp. Fires when a Claude Code session closes/exits (normal completion, the terminal closing, or the process being killed). Silent no-op if the sid file is already gone. Never toasts |

`session_id` is always the **main** session's id, even on `SubagentStart`/
`SubagentStop` — that's how the hook keys its internal per-session
bookkeeping (see [`lamp-semantics.en.md`](lamp-semantics.en.md)'s state
machine). `agent_type`/`cwd` on a `SubagentStart`/`SubagentStop` payload
describe the *subagent*, not the parent session, so the hook deliberately
does not use them to overwrite the sid file's `who`/`cwd` fields for those
two events (see `identity=False` in `hook.sh`'s `write_sid()`).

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

`UserPromptSubmit`, `SubagentStart`, `SubagentStop`, `PreToolUse`,
`PostToolUse`, and `SessionEnd` never toast, at any level — a
background-completion toast is a plausible future addition, not implemented
here.

An env var `BEACON_TOAST` (`red`/`all`/`off`) overrides the config file, for
quick manual testing (see [`install.en.md`](install.en.md) "Manual testing").

The hook tolerates the same `//` comments / trailing commas in `config.json`
that the widget's loader does (see [`config.en.md`](config.en.md)), so a
fresh, untouched, fully-commented first-run file is honored immediately —
not just after the widget's own read-modify-write has stripped the comments
back out.

## The per-session sid file (the contract)

One JSON file per session, named after the Claude Code `session_id`.

### Where the sid file is written (`BEACON_TRANSPORT`)

**v2 Phase 1 default (implemented, `v2-phase1` branch)**:
`adapters/claude/hook.sh` (WSL) writes to a **local** directory on that same
host — `$BEACON_LOCAL_SESSIONS_DIR`, defaulting to `$HOME/.beacon/sessions`
— instead of crossing the filesystem boundary to the Windows mount, so
[`beacon-serve`](serve.en.md) (running on that same host) can read it
directly.

Setting `BEACON_TRANSPORT=windows-mount` restores the exact v1 behavior
below — a still-supported fallback path that doesn't depend on
`beacon-serve`/the widget's HTTP `sources`:

```
Windows path: C:\Users\<user>\.beacon\sessions\<sid>.json
From WSL:     /mnt/c/Users/<user>/.beacon/sessions/<sid>.json
```

The Windows username is resolved dynamically at hook runtime (via
`cmd.exe /c "echo %USERPROFILE%"`, falling back to
`powershell.exe -Command '$env:USERPROFILE'`, then `wslpath -u`) — nothing is
hardcoded, and the result is cached per-run in
`${TMPDIR:-/tmp}/claude-beacon/winprofile.cache` to avoid spawning a Windows
process on every hook invocation (this cached Windows profile path is used
regardless of `BEACON_TRANSPORT` for one thing: locating the widget's
`config.json`, i.e. the `toast` level read about below — that lookup is
independent of `BEACON_TRANSPORT`).

The native-Windows hook (`hook.ps1`) has always written to its own
local directory (it's already on the same box as the widget, so it never
crossed a filesystem boundary) — there's no transport toggle for it.

### The contract itself

```json
{
  "sid": "<session_id>",
  "source": "claude",
  "host": "pc-wsl",
  "who": "nikita #a1b2",
  "task": "traffic-light widget",
  "state": "working|waiting|bg_done",
  "reason": "permission|phase_done|",
  "ts": 1737000000,
  "cwd": "/home/dev/projects/myrepo",
  "msg": "optional last-assistant snippet",
  "pid": 12345,
  "pid_start": "11311697"
}
```

`pid`/`pid_start` are optional and Linux/WSL-producer-only (see the field
reference below) -- omitted entirely on Windows records or when `hook.sh`
couldn't resolve the owning `claude` process.

| Field | Meaning |
|-------|---------|
| `sid` | Claude Code `session_id` — also the filename (minus `.json`) |
| `source` | **v2 addition (implemented).** The agent tool that produced this record, defaulting to `"claude"`, overridable via the `BEACON_SOURCE` env var. Written on every `write_sid()`/`Write-BeaconSidFile` call regardless of the `identity` parameter (it's a host-level invariant, not session "identity"). Defaults to `"claude"` on the widget side if absent (see [`architecture-v2.en.md`](architecture-v2.en.md) "v1 → v2 compatibility") |
| `host` | **v2 addition (implemented).** The machine name that produced this record (`hostname`/`$env:COMPUTERNAME`, falling back to `"unknown"`). Also written on every write. Defaults, on the widget side, to the local machine name (local-dir consumer) or `"localhost"` (HTTP consumer, see [`serve.en.md`](serve.en.md)) if absent |
| `who` | `agent_type` if the hook payload has one, else the repo basename (`cwd`'s last path segment); a `#<last-4-of-sid>` tiebreaker is appended so two same-agent sessions still read as distinct. **`UserPromptSubmit` is authoritative** — it always (re)writes `who`. `Notification`/`Stop` only *fill it if absent* (never overwrite), so a partial `Notification`/`Stop` payload (missing `agent_type`/`cwd`) can never clobber the identity `UserPromptSubmit` established with a basename/`claude` fallback — but if the first event a session ever sees is a `Notification`/`Stop` (adapter wired mid-session), it still seeds `who` as best-effort. `SubagentStart`/`SubagentStop`/`PreToolUse`/`PostToolUse` never touch it at all |
| `task` | First ~40 chars of the most recent user prompt (only `UserPromptSubmit` carries `prompt`; every other event preserves whatever `task` was already on file) |
| `state` | One of `working` / `waiting` / `bg_done` — see [`lamp-semantics.en.md`](lamp-semantics.en.md) for the full transition table. `PreToolUse`/`PostToolUse` (`touch`) only re-stamp `ts`; they never change this field |
| `reason` | **Adapter-side addition.** Qualifies a `waiting` record only — `"permission"` when the red came from a genuine mid-turn `Notification` (`main_turn == working`, blocked on the user right now regardless of subagent count); `"phase_done"` when it came from `Stop` with nothing left running, or an idle `Notification` firing after the turn already ended. Any non-`waiting` write (`working`/`bg_done`) clears this to `""` — it never carries over from a prior `waiting` record. `touch` leaves it untouched, same as every other field it doesn't own. Written by both hook variants identically. Not yet consumed by the widget (`LampReducer` still only reads `state`) — a documented follow-up is to surface this as a hover-label/effect distinction; out of scope for the adapter-side change that introduced the field |
| `ts` | Unix seconds of the last write — the widget uses this for age/staleness: `working_max_minutes` for a `working` session, `stale_minutes`/`drop_minutes` for `waiting`/`bg_done` (see [`config.en.md`](config.en.md), [`lamp-semantics.en.md`](lamp-semantics.en.md) "State-aware staleness"). `PreToolUse`/`PostToolUse` re-stamp this before/after every tool call without touching any other field |
| `cwd` | Main session's working directory, as reported by the hook payload. Same authoritative-vs-fill rule as `who`: `UserPromptSubmit` always (re)writes it; `Notification`/`Stop` only fill it if absent; subagent/tool events never touch it |
| `msg` | Optional. Populated on `Stop` with a ~110-char snippet of `last_assistant_message`. Untouched by every other event, so it always reflects the last completed turn |
| `pid` | **v2 wrap-up addition, Linux/WSL producer only.** The pid of the `claude` process that owns this session, resolved by `hook.sh` walking `/proc` ancestry from itself up to the nearest ancestor whose `/proc/<pid>/comm` is `claude` (see "pid liveness" in `hook.sh`). Written to the record on every `write_sid()` call that carries it on the envelope, same invariant-per-process treatment as `source`/`host` -- but additive-only: when an event's envelope doesn't carry a pid (couldn't resolve one that time), the engine leaves whatever `pid` is already on file untouched rather than blanking it. Omitted entirely (not written as `null`) on Windows/`hook.ps1` records, or any Linux record where the ancestor walk failed -- see `hook.ps1`'s own parity-note comment. Consumed by `serve/beacon_serve.py`'s pid-liveness reaper (see [`serve.en.md`](serve.en.md)) to drop a `working` record whose owning process has died/been suspended; the widget itself does not read this field |
| `pid_start` | **v2 wrap-up addition, Linux/WSL producer only.** The `pid`'s starttime (field 22, clock ticks, from `/proc/<pid>/stat` at the moment `hook.sh` resolved it), as a string -- a pid-reuse guard: if a later liveness check finds a live process at that pid but with a *different* starttime, it's a different process that happens to have been assigned the same pid, and the reaper treats the original session as dead. Same write/omit rules as `pid` above (present when the adapter could resolve it, left untouched when absent from a given event's envelope, never written when the adapter couldn't resolve a pid at all) |

The hook writes each file via a temp-file-then-`rename` (atomic on the same
filesystem), so the widget's poll never sees a half-written file — a
malformed read there is treated as "skip this tick, try again next tick,"
never a crash. The widget never writes these files, only reads them
(`SessionRecord.cs`/`SessionStore.cs`).

### `SessionEnd` — deleting the sid file (session-close semantics)

Unlike every other event above, `SessionEnd` never writes the sid file — it
**deletes** it (and this session's private bookkeeping file under
`${TMPDIR:-/tmp}/claude-beacon/agents/<sid>.json`, plus its `.lock` file on
the bash side — see "Internal hook bookkeeping" below). This is the fix for
the "closed session stays lit" zombie: previously, closing/exiting a Claude
Code session fired no beacon hook at all, so a session killed mid-turn
stayed `working` (green) until `working_max_minutes` (default 12h), and a
closed `waiting`/`bg_done` session lingered until it went stale/was dropped
by the widget's own cutoffs. `SessionEnd` closes that gap at the source: the
moment a session closes, its sid file is gone, so it contributes to no lamp
on the widget's very next poll. Best-effort and silent: a missing sid
file/bookkeeping file (already gone, or never written in the first place) is
a no-op, not an error — same never-raise contract as every other event.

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
`SessionEnd` deletes both this file and its `.lock` file (best-effort, silent
no-op if either is already gone) — see "`SessionEnd` — deleting the sid file"
above.

Both hooks also append raw per-event debug lines to a shared log:
`${TMPDIR:-/tmp}/claude-beacon/debug.log` (WSL) /
`%TEMP%\claude-beacon\debug.log` (native-Windows) — one line per payload
received, regardless of whether the sid-file write or toast succeeded.

## Hook variant parity

`adapters/claude/hook.sh` (WSL) and `adapters/claude/hook.ps1` (native-Windows) both
implement the full event set and state machine above — same 8 events, same
`working`/`waiting`/`bg_done` states plus the `reason` qualifier, same
transition table, same `main_turn` + active-subagent-count bookkeeping, same
`SessionEnd`-deletes-the-sid-file semantics, same never-raise guarantee.
A few implementation notes where the Windows-native path necessarily
differs in mechanism (not behavior):

| Concern | `hook.sh` (bash) | `hook.ps1` (PowerShell) |
|---------|-------------------------|----------------------------------|
| Reads the hook payload | From stdin | `[Console]::In.ReadToEnd()` |
| Resolves `C:\Users\<user>\...` | Via `cmd.exe`/`powershell.exe`/`wslpath`, cached in `${TMPDIR}/claude-beacon/winprofile.cache` | Uses `$env:USERPROFILE` directly — no cross-OS resolution needed, already on Windows |
| Writes sid file to | `/mnt/c/Users/<user>/.beacon/sessions/<sid>.json` | `%USERPROFILE%\.beacon\sessions\<sid>.json` — same file, same directory the widget polls |
| `who` discriminator | `agent_type` or repo basename + `#<last-4-of-sid>` | Identical logic, byte-for-byte same values for the same payload |
| `SessionEnd` deletes | `os.remove()` (Python engine) on the sid file + `agents/<sid>.json` + `agents/<sid>.lock` | `Remove-Item -Force -ErrorAction SilentlyContinue` on the sid file + `agents/<sid>.json` (no separate lock file — the PowerShell side uses a named `Mutex`, not a lock file, so there's nothing extra to delete) |
| Per-session bookkeeping (`main_turn` + active-subagent set) | JSON file under `${TMPDIR}/claude-beacon/agents/<sid>.json` | Same shape, same location under `$env:TEMP\claude-beacon\agents\<sid>.json` |
| Cross-process lock on that bookkeeping file | `flock` on `agents/<sid>.lock` | A named, cross-process `System.Threading.Mutex` (`Global\BeaconAgentState_<sid>`) — the native-Windows equivalent of the same exclusive-lock guarantee |
| Atomic sid-file write | Temp file + `os.replace` | Temp file + `Move-Item -Force` — same same-filesystem-rename guarantee |
| Toast | Shells out to `powershell.exe` for the WinRT toast block | Same WinRT toast XML, invoked in-process (no shell-out needed) — same `toast` config gating, same `BEACON_TOAST` env override |
| Debug log | `${TMPDIR:-/tmp}/claude-beacon/debug.log` | `$env:TEMP\claude-beacon\debug.log` — same raw-payload-per-line format |

`adapters/claude/hook.ps1` is bound via `windows/install-hook.ps1` (see
[`install.en.md`](install.en.md)), not `adapters/claude/install.sh` — that
installer targets WSL's `settings.json`, this one targets Windows' own.
</content>
