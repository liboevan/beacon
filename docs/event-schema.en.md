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
  how it differs from `hook.sh`.
- **`windows/beacon-widget/`** — a compiled C# WPF app (`beacon-widget.exe`).
  Polls the session-status directory on a timer and reduces every session
  file to 3 lamps (red/amber/green) + a one-line context label; a click
  opens the per-session [attention queue](attention-queue.en.md). See [`lamp-semantics.en.md`](lamp-semantics.en.md).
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
| `UserPromptSubmit` | `hook_event_name`, `session_id`, `cwd`, `agent_type`, `prompt`, `session_title` | Starts a turn: `main_turn = working`, `state = working`, `reason` cleared, `task` set from the first ~40 chars of `prompt` |
| `Notification` | `hook_event_name`, `session_id`, `cwd`, `agent_type`, `message`, `notification_type` | `permission_prompt`: `state = waiting`, `reason = permission`, `ask` from `message`. `idle_prompt`: a nudge that never overrides a conclusion already reached; if the turn never got its `Stop` (it was interrupted), it writes `waiting` / `phase_done` |
| `Stop` | `hook_event_name`, `session_id`, `cwd`, `agent_type`, `last_assistant_message`, `background_tasks`, `session_title` | Ends a turn: `main_turn = ended`; `state` / `reason` follow from the closing mark and the background tasks still running (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "How the end of a turn is judged"). `msg` set from a ~110-char snippet of `last_assistant_message` |
| `SubagentStart` | `hook_event_name`, `session_id`, `agent_id` | Adds `agent_id` to the active-subagent set for that main session; `state = working`, unless the session is `waiting` |
| `SubagentStop` | `hook_event_name`, `session_id`, `agent_id`, `exit_reason`, `background_tasks` | Removes `agent_id` from the set. The record is unchanged when its start was never seen or the session is `waiting` / `idle`; otherwise `bg_done` when nothing runs and the main turn has ended, else `working` |
| `PreToolUse` | `hook_event_name`, `session_id`, `tool_use_id`, `tool_name`, `tool_input`, `agent_id` | The shared engine's `touch` op: refreshes `ts`. Writes `waiting` / `question` when the tool is `AskUserQuestion` / `ExitPlanMode`; returns to `working` when the main agent starts a new call after a prompt. Skipped when there is no record |
| `PostToolUse` | same as `PreToolUse` | The same `touch` op: refreshes `ts`; returns to `working` once every call open at the prompt has finished |
| `SessionEnd` | `hook_event_name`, `session_id` | **Closed-session zombie fix**: the shared engine's `session_end` op — deletes that session's sid file (and its private bookkeeping file, see "Internal hook bookkeeping" below) so a closed session contributes to no lamp. Fires when a Claude Code session closes/exits (a normal exit or the terminal closing; a killed process never fires it, see garbage collection below). Silent no-op if the sid file is already gone. Never toasts |

The table describes `hook.sh`. For `hook.ps1`, see "Hook variant parity" below.

On WSL / Linux an event reaches these rules in one of two ways, with the same
result: as a command hook (`hook.sh` starts `hook.py`, one process per event),
or as a `type: "http"` hook posted to `beacon-serve`'s local ingest listener
(no process per event; see [`serve.en.md`](serve.en.md) "Ingest"). Both run
`adapters/claude/translate.py` and the shared engine.

`session_id` is always the **main** session's id, even on `SubagentStart`/
`SubagentStop` — that's how the hook keys its internal per-session
bookkeeping (see [`lamp-semantics.en.md`](lamp-semantics.en.md)'s state
machine). `agent_type`/`cwd` on a `SubagentStart`/`SubagentStop` payload
describe the *subagent*, not the parent session, so the hook deliberately
does not use them to overwrite the sid file's `who`/`cwd` fields for those
two events (see `identity=False` in the shared engine's `write_sid()`).

Any other `hook_event_name` is silently ignored (never-raise contract: the
hook always exits 0 regardless).

## Toasts (hook side effect)

Beyond writing the sid file, the hook can also fire a Windows toast (WinRT),
gated by the `toast` config key (read out of the same `config.json` the
widget uses — see [`config.en.md`](config.en.md)):

| `toast` value | Behavior |
|----------------|----------|
| `red` (default) | Toast on `Notification` only. An idle nudge does not toast for a session that is waiting on something else, has a background task, or is done (`pending`, `background`, `idle`) |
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
  "state": "working|waiting|bg_done|idle",
  "reason": "permission|question|decision|phase_done|pending|background|out|",
  "ask": "Which branch should this target?",
  "ts": 1737000000,
  "since": 1736999400,
  "name": "widget polish",
  "cwd": "/home/dev/projects/myrepo",
  "msg": "optional last-assistant snippet",
  "pid": 12345,
  "pid_start": "11311697",
  "zellij_session": "main",
  "zellij_pane": "3",
  "distro": "Ubuntu"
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
| `state` | One of `working` / `waiting` / `bg_done` / `idle` — see [`lamp-semantics.en.md`](lamp-semantics.en.md) for the full transition table |
| `reason` | Qualifies `state`; values in [`lamp-semantics.en.md`](lamp-semantics.en.md) "`reason`: qualifying a state". The widget uses it to blink or hold red, to escalate, and to group the session in the queue |
| `ask` | What the session waits for: the question, decision or permission text, or the subject of a `⏳` line. At most ~200 chars, empty when there is none |
| `since` | Unix seconds when the current `state` / `reason` was entered. Keep-alives never move it; the queue shows the wait from it |
| `name` | The session's name, from the first of: Claude Code's session registry (which has a `/rename`), `session_title`, the `claude` process's `--name` argument; omitted when there is none. `/rename` fires no hook, so `beacon-serve` replaces it with the registry's name on every response; in file mode it updates at the next turn. At most 80 chars |
| `zellij_session`, `zellij_pane`, `distro` | The zellij session and pane and the WSL distro the session runs in, used to [jump](attention-queue.en.md). Written by `hook.sh` only; the first two are omitted outside zellij |
| `alive` | **Not on disk.** `true`, added to the response by `beacon-serve` once it has verified the process; see [`serve.en.md`](serve.en.md) "Pid-liveness reaper" |
| `ts` | Unix seconds of the last write — the widget uses this for age/staleness: `working_max_minutes` for a `working` session, `stale_minutes`/`drop_minutes` for `waiting`/`bg_done` (see [`config.en.md`](config.en.md), [`lamp-semantics.en.md`](lamp-semantics.en.md) "State-aware staleness"). `PreToolUse`/`PostToolUse` re-stamp this before/after every tool call, normally without touching any other field (exceptions: the event table above) |
| `cwd` | Main session's working directory, as reported by the hook payload. Same authoritative-vs-fill rule as `who`: `UserPromptSubmit` always (re)writes it; `Notification`/`Stop` only fill it if absent; subagent/tool events never touch it |
| `msg` | Optional. Populated on `Stop` with a ~110-char snippet of `last_assistant_message`. Cleared by `UserPromptSubmit`, untouched by every other event |
| `pid` | **v2 wrap-up addition, Linux/WSL producer only.** The pid of the `claude` process that owns this session, resolved by `hook.sh` walking `/proc` ancestry from itself up to the nearest ancestor whose `/proc/<pid>/comm` is `claude` (see "pid liveness" in `hook.sh`). Written to the record on every `write_sid()` call that carries it on the envelope, same invariant-per-process treatment as `source`/`host` -- but additive-only: when an event's envelope doesn't carry a pid (couldn't resolve one that time), the engine leaves whatever `pid` is already on file untouched rather than blanking it. Omitted entirely (not written as `null`) on Windows/`hook.ps1` records, or any Linux record where the ancestor walk failed -- see `hook.ps1`'s own parity-note comment. Consumed by `serve/beacon_serve.py`'s pid-liveness reaper (see [`serve.en.md`](serve.en.md)) to drop a record whose owning process has died/been suspended; the widget itself does not read this field |
| `pid_start` | **v2 wrap-up addition, Linux/WSL producer only.** The `pid`'s starttime (field 22, clock ticks, from `/proc/<pid>/stat` at the moment `hook.sh` resolved it), as a string -- a pid-reuse guard: if a later liveness check finds a live process at that pid but with a *different* starttime, it's a different process that happens to have been assigned the same pid, and the reaper treats the original session as dead. Same write/omit rules as `pid` above (present when the adapter could resolve it, left untouched when absent from a given event's envelope, never written when the adapter couldn't resolve a pid at all) |

The hook writes each file via a temp-file-then-`rename` (atomic on the same
filesystem), so the widget's poll never sees a half-written file — a
malformed read there is treated as "skip this tick, try again next tick,"
never a crash. The widget never writes these files, only reads them
(`SessionRecord.cs`/`SessionStore.cs`).

### `SessionEnd` — deleting the sid file (session-close semantics)

Unlike every other event above, `SessionEnd` never writes the sid file — it
**deletes** it (and this session's private bookkeeping file under
`${TMPDIR:-/tmp}/claude-beacon/agents/<sid>.json`, plus its `.lock` and
`.rec.lock` files on the bash side — see "Internal hook bookkeeping" below). A closed session
therefore lights no lamp from the widget's next poll on. A killed process fires no
`SessionEnd`: `beacon-serve` filters its record out at once (see
[`serve.en.md`](serve.en.md) "Pid-liveness reaper") and garbage collection deletes
the file later. Best-effort and silent: a missing sid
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
{"main_turn": "working|ended", "agents": ["agentId1", "agentId2"], "anon": 0, "tools": [], "blocked": []}
```

- `main_turn` — set by `UserPromptSubmit`/`Stop` (see
  [`lamp-semantics.en.md`](lamp-semantics.en.md)).
- `agents` — the active-subagent id set, from `SubagentStart`/`SubagentStop`.
- `anon` — a fallback counter for `SubagentStart`/`SubagentStop` events that
  arrive without an `agent_id` (best-effort; never lets the count go
  negative).

- `tools`, `blocked` — ids of open tool calls, and those that were open when a
  permission prompt or question appeared; used to tell when it was answered.

Reads/writes to this file are guarded with an `flock`-based exclusive lock
(`agents/<sid>.lock`) so a burst of near-simultaneous `SubagentStart`/
`SubagentStop` invocations can't lose an increment/decrement to a race.
`SessionEnd` deletes this file and both lock files (best-effort, silent no-op if
any is already gone) — see "`SessionEnd` — deleting the sid file"
above.

The sid file has its own lock (`agents/<sid>.rec.lock`), held for the whole
operation: parallel tool calls run several hooks at once, and without it a
keep-alive could write a permission prompt back to `working`.

**Garbage collection**: a session that vanishes without a `SessionEnd` leaves
files behind. `hook.sh` cleans up during `UserPromptSubmit`, at most once an
hour and only for records of this host:

| File | Deleted when |
|---|---|
| a record with a `pid` | the process is gone and nothing wrote it for 24 hours |
| a record without a `pid` | nothing wrote it for 7 days |
| a leftover `.tmp` | older than 1 hour |
| bookkeeping with no matching record | untouched for 24 hours |

**Logs** (on WSL, in `${TMPDIR:-/tmp}/claude-beacon/`):

- `debug.log`: the raw payload of every event. It holds whole prompts and tool
  inputs, so it is **off by default**; turn it on with `BEACON_DEBUG=1` or by
  creating `~/.beacon/debug`. It rotates at 5 MB, keeping one old file.
- `error.log`: the hook's own errors, always on, rotating at 1 MB.

The native-Windows side still always writes `%TEMP%\claude-beacon\debug.log`,
without rotation.

## Hook variant parity

Both handle the same 8 events and keep the same never-raise guarantee, but they
**no longer follow the same rules**: `hook.ps1` stays on an earlier version.

| Behaviour | `hook.sh` | `hook.ps1` |
|---|---|---|
| States | four, including `idle` | three, no `idle` |
| `reason` | every value | `permission` / `phase_done` only |
| Closing marks, `background_tasks` | used | ignored; the end of a turn looks at the subagent count only |
| Idle nudge | never overrides a conclusion; an interrupted turn counts as finished | writes `waiting` / `phase_done` when the turn has ended and no subagent runs, `waiting` / `permission` when it has not ended; never over `bg_done` |
| After an approval | back to `working` when the tool call ends | red until the next event that changes state |
| `SubagentStop` without a start | ignored | processed as usual, may write `bg_done` |
| Subagent events while red | red stays | overwritten with `working` or `bg_done` |
| `ask`, `since`, `name`, `pid`, jump fields | written | not written |
| Record lock, garbage collection | yes | no |

Differences in mechanism:

| Concern | `hook.sh` (bash) | `hook.ps1` (PowerShell) |
|---------|-------------------------|----------------------------------|
| Reads the hook payload | From stdin | `[Console]::In.ReadToEnd()` |
| Resolves `C:\Users\<user>\...` | Via `cmd.exe`/`powershell.exe`/`wslpath`, cached in `${TMPDIR}/claude-beacon/winprofile.cache` | Uses `$env:USERPROFILE` directly — no cross-OS resolution needed, already on Windows |
| Writes sid file to | `~/.beacon/sessions/<sid>.json` in WSL; `/mnt/c/Users/<user>/.beacon/sessions/<sid>.json` with `BEACON_TRANSPORT=windows-mount` | `%USERPROFILE%\.beacon\sessions\<sid>.json` — same file, same directory the widget polls |
| `who` discriminator | `agent_type` or repo basename + `#<last-4-of-sid>` | Identical logic, byte-for-byte same values for the same payload |
| `SessionEnd` deletes | `os.remove()` (Python engine) on the sid file + `agents/<sid>.json` + `agents/<sid>.lock` + `agents/<sid>.rec.lock` | `Remove-Item -Force -ErrorAction SilentlyContinue` on the sid file + `agents/<sid>.json` (no separate lock file — the PowerShell side uses a named `Mutex`, not a lock file, so there's nothing extra to delete) |
| Per-session bookkeeping (`main_turn` + active-subagent set) | JSON file under `${TMPDIR}/claude-beacon/agents/<sid>.json` | Same shape, same location under `$env:TEMP\claude-beacon\agents\<sid>.json` |
| Cross-process lock on that bookkeeping file | `flock` on `agents/<sid>.lock` | A named, cross-process `System.Threading.Mutex` (`Global\BeaconAgentState_<sid>`) — the native-Windows equivalent of the same exclusive-lock guarantee |
| Atomic sid-file write | Temp file + `os.replace` | Temp file + `Move-Item -Force` — same same-filesystem-rename guarantee |
| Toast | Shells out to `powershell.exe` for the WinRT toast block | Same WinRT toast XML, invoked in-process (no shell-out needed) — same `toast` config gating, same `BEACON_TOAST` env override |
| Debug log | `${TMPDIR:-/tmp}/claude-beacon/debug.log`, off by default | `$env:TEMP\claude-beacon\debug.log`, always written; same raw-payload-per-line format |

`adapters/claude/hook.ps1` is bound via `windows/install-hook.ps1` (see
[`install.en.md`](install.en.md)), not `adapters/claude/install.sh` — that
installer targets WSL's `settings.json`, this one targets Windows' own.
