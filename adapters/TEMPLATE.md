# Writing a new Beacon adapter

This is the guide for wiring a NEW agent tool (anything that isn't Claude
Code -- `reasonix`, `mimo`, `opencode`, ...) into Beacon. Read this before
touching any code; it's meant to be followable end-to-end without needing to
read `adapters/claude/` first, though that directory is the reference
implementation if you want a worked example alongside this guide.

## The one rule

**The adapter is the ONLY tool-aware component in Beacon.** `beacon-serve`
and the widget never know or care which tool produced a session record --
they only speak the protocol (`docs/event-schema.md`). Your adapter's whole
job is: watch your tool's own lifecycle events, and produce records in that
protocol. Everything downstream (state machine, sid-file writes, the
never-raise wrapper) is already built for you in `adapters/_lib/` -- reuse
it, don't reimplement it.

## The contract: `~/.beacon/sessions/<sid>.json`

One JSON file per session, named after the session id, written atomically
(temp file + rename). Full field reference: `docs/event-schema.md` "The
per-session sid file (the contract)". The two fields that make your adapter
identifiable in a multi-tool, multi-host setup:

| Field | What YOUR adapter should put here |
|-------|-------------------------------------|
| `source` | Your tool's short name, e.g. `"reasonix"`. Set via `$BEACON_SOURCE`/`BEACON_SOURCE_NAME` -- see "Wiring it up" below. This is what lets the widget group/tag sessions by tool (`docs/architecture-v2.md` "协议"/"The protocol"). |
| `host` | The machine this adapter is running on (hostname). Already handled for you if you reuse `_lib` (the skeleton below does). |

Everything else (`sid`, `who`, `task`, `state`, `ts`, `cwd`, `msg`) is
tool-agnostic and produced by the shared engine from the envelope you hand
it (see below) -- you never construct the sid-file JSON yourself.

## The state model: working / waiting / bg_done / idle

See `docs/lamp-semantics.en.md` for the full spec and worked examples. In short:

- **`working`** (green) -- your tool is actively doing something: a main
  turn in progress, or a background subtask still running.
- **`waiting`** (red) -- your tool needs the human: either it just finished
  a turn with nothing left running, or it's genuinely blocked mid-turn on a
  permission/input prompt.
- **`bg_done`** (amber) -- a background subtask finished AFTER the main turn
  had already ended and the human had stopped watching. This is the
  "something happened while you weren't looking" signal -- don't skip it in
  favor of just `working`/`waiting`; it's the whole reason Beacon has three
  lights instead of two.
- **`idle`** (no lamp) -- the reply declared everything done. Written only by the
  shared bash engine, when a reply ends with the `🦀` closing mark.

## The 7 generic lifecycle ops

The shared engine (`adapters/_lib/beacon_adapter_engine.py`, or its
PowerShell twin `Invoke-BeaconAdapterEvent` in `beacon-adapter.ps1`) exposes
seven ops. Map your tool's own lifecycle events onto whichever of these
actually apply -- most tools will have some subset, not necessarily all
seven (a tool with no subagent/subtask concept just never emits
`subagent_start`/`subagent_stop`, and always sees count==0; `touch` and
`session_end` are both optional -- see "Keep-alive pattern" below and
"session_end" in the table):

| Op | When to call it | What it does |
|----|-------------------|----------------|
| `turn_start` | Your tool begins processing a new user request. | Marks `main_turn=working`, sets `state=working`, sets `task` from the request text (or preserves the existing one if you flag it as tool-internal noise -- see `task_opaque` below). Clears any prior `waiting`/`bg_done`, and clears `reason` (see below). |
| `notify` | Your tool needs human input/attention RIGHT NOW (mid-turn) or is idly nudging that it's still waiting. | With `notify_kind: "permission"`, writes `waiting` / `permission`. Any other call never overrides a conclusion already reached; with nothing on file to respect, it writes `waiting` or `working` from whether a turn is open and a subtask is active. |
| `turn_end` | Your tool finishes processing the current request. | Marks `main_turn=ended` and picks `state` / `reason` from the closing mark and what is still running -- see `docs/lamp-semantics.en.md` "How the end of a turn is judged". Sets `msg` from a short last-output snippet. |
| `subagent_start` | A background subtask begins. | Adds it to the active count; `state` becomes `working`, unless the session is `waiting`. |
| `subagent_stop` | A background subtask ends. | Removes it from the count; `state` becomes `bg_done` if nothing else runs AND the main turn already ended, else `working`. No change when the start was never reported, or the session is `waiting` / `idle` -- so always report the start. |
| `touch` | Any mid-turn activity signal your tool has that ISN'T one of the ops above (e.g. a tool-call/step event) -- see "Keep-alive pattern" below. | Re-stamps `ts` on the EXISTING record; a silent no-op if there is none. Changes `state` only when you send the optional tool keys (see "Optional envelope keys"). Never toasts. |
| `session_end` | Your tool's session/conversation closes or exits (if your tool's harness has an equivalent lifecycle hook -- optional, see "Closing the loop: session_end" below). | Deletes the sid file AND this session's private bookkeeping (best-effort, silent no-op if either is already gone). A closed session should contribute to no lamp at all. Never toasts, never writes a record. |

If your tool has no notion of "subtasks" at all, you simply never call
`subagent_start`/`subagent_stop` -- the count stays 0 forever and the state
machine degrades gracefully to a plain working/waiting toggle.

## `reason`

The shared engine sets `reason`; an adapter never does. Values:
`docs/lamp-semantics.en.md` "`reason`: qualifying a state".

## Closing the loop: `session_end`

If your tool's harness fires a hook/callback when a session/conversation
closes or exits (Claude Code's is `SessionEnd`), bind it to `session_end` --
this is the fix for the "closed session stays lit" zombie: without it, a
session killed mid-turn stays `working` until the widget's generous
`working_max_minutes` safety cap, and a closed `waiting`/`bg_done` session
lingers until it goes stale/is dropped. `session_end` deletes the sid file
immediately instead, so a closed session contributes to no lamp at all, the
moment it closes. If your tool has no such lifecycle hook, you simply never
call this op -- the session falls back to the existing staleness cutoffs,
same as before this op existed.

## Keep-alive pattern: `touch`

If your tool's harness fires ANY event mid-turn that isn't `turn_start`/
`notify`/`turn_end`/`subagent_*` (Claude Code's equivalent is
`PreToolUse`/`PostToolUse` -- see `adapters/claude/README.md` "Keep-alive"),
bind it to `touch` too. Without this, a long `working` turn with no
lifecycle sub-events ages its `ts` past the widget's `stale_minutes`/
`drop_minutes` even though it's genuinely still running -- its real
terminator is your `turn_end`-equivalent event, never a timeout (see
`docs/lamp-semantics.md` "State-aware staleness" for the full story,
including the widget-side `working_max_minutes` safety net this pairs
with). `touch` is the cheapest possible fix: it only moves `ts`, so binding
it liberally to any frequent, low-cost mid-turn event is safe and
recommended -- without the optional tool keys it never changes the state.

## The normalized envelope

Build one JSON object (bash/Python) or hashtable (PowerShell) per event and
hand it to the shared lib. See `adapters/_lib/beacon-adapter.sh`'s header
comment (bash) for the exact field names, or `adapters/_lib/beacon-adapter.ps1`'s
header (PowerShell) -- they're the same shape:

```json
{
  "op": "turn_start",
  "sid": "<your tool's session/conversation id>",
  "cwd": "<absolute working dir, or \"\">",
  "label": "<a short who-label -- your tool's name, a project name, whatever's useful pre-#<sidtail>>",
  "raw_task": "<the UNTRUNCATED request text -- turn_start only>",
  "task_opaque": false
}
```

### Optional envelope keys

Read by the bash engine only. Leave out what your tool cannot supply; the engine
then falls back to the simpler rule.

| Key | Op | Effect |
|---|---|---|
| `notify_kind` | `notify` | `"permission"` always turns red; `"idle"` is a nudge. During an open turn, `"idle"` marks the turn as finished (it was interrupted); a call without the key counts as a permission request, unless a conclusion is already on file |
| `running_agents`, `running_other` | `turn_end` (`running_other` also on `subagent_stop`) | The ids still running and the count of other background tasks. Replaces start/stop counting, which drifts when an event is missed |
| `tool_phase`, `tool_id`, `in_subagent` | `touch` | `"pre"` / `"post"`, the call's id, and whether a subagent made it. Lets red clear once a prompt is answered; without them it stays until the next op that changes state |
| `ask_user` | `touch` | The question's text, when the tool call itself asks the user. Turns red |
| `name` | any | The row's name in the queue |
| `zellij_session`, `zellij_pane`, `distro` | any | Where the session runs, for the jump (`docs/attention-queue.en.md`) |

You never truncate `task`/`msg` yourself -- hand over the raw text and the
shared engine truncates it (task to ~40 chars, msg to ~110 with an ellipsis)
exactly like every other adapter, so behavior stays consistent across tools.

## `task_opaque`: does your tool have "not real user input" wakeups?

If your tool's own harness ever re-invokes the equivalent of `turn_start`
for something that ISN'T literally what the user typed (a scheduled wakeup,
a system nudge, whatever your tool's internals do), detect that in YOUR
adapter (you know your tool's payload shapes; the shared lib doesn't) and
set `task_opaque: true` for that call. This tells the shared lib "don't
overwrite `task` with this noise, keep the last real one." If your tool has
no such thing, always pass `task_opaque: false` (or omit it) and move on --
this is optional, not a required step.

## The never-raise / exit-0 rule

**Every adapter must never fail visibly to its tool's harness.** Whatever
your tool's hook/callback mechanism is, wrap your entire adapter script so
it always reports success (exit code 0, or your tool's equivalent
"handled, no error" signal) regardless of what happens internally. A status
light that's occasionally wrong is fine; a status light that occasionally
BLOCKS OR BREAKS a real turn of actual work is not. Concretely:
- Every file write goes through a try/catch (or bash's `2>/dev/null`
  suppression) -- never let a permissions error or a full disk propagate.
  The shared lib already does this for the sid-file write and the
  agent-state file; you mainly need to apply the same discipline to
  whatever payload-parsing/translation code is uniquely yours.
- Never `set -e` your way into an unhandled failure taking down the whole
  script before it reaches its final `exit 0`.
- If your tool calls the adapter synchronously and waits for it, keep the
  adapter FAST (no network calls, no long blocking operations) -- it runs
  once per lifecycle event, potentially several times per second during a
  busy multi-subagent turn.

## Wiring it up: reusing `_lib`

**Bash/Linux tools:**
```bash
#!/usr/bin/env bash
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LIB_DIR="$(cd "$SCRIPT_DIR/../_lib" && pwd)"
source "$LIB_DIR/beacon-adapter.sh"

input=$(cat 2>/dev/null)                       # read your tool's payload
state_dir="${TMPDIR:-/tmp}/claude-beacon"        # or your own scratch dir
mkdir -p "$state_dir" 2>/dev/null
beacon_lib_debug_log "$state_dir" "$input"        # no-op unless BEACON_DEBUG=1 or ~/.beacon/debug exists

beacon_lib_setup_transport "$state_dir"          # resolves sessions_dir/config_path
sessions_dir="$BEACON_SESSIONS_DIR_RESOLVED"
config_path="$BEACON_CONFIG_PATH_RESOLVED"

beacon_host="$(hostname 2>/dev/null || echo unknown)"
beacon_source="reasonix"                          # <-- your tool's "source" value

# ... translate $input into $envelope (a JSON string) here ...

out=$(beacon_lib_process_event "$envelope" "$state_dir" "$sessions_dir" "$config_path" "$beacon_host" "$beacon_source")
if [ -n "$out" ]; then
  TITLE="${out%%$'\t'*}"; BODY="${out#*$'\t'}"
  beacon_lib_fire_toast "$TITLE" "$BODY" "$state_dir"   # optional -- skip if you don't want toasts
fi
exit 0
```

**PowerShell/Windows tools:**
```powershell
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$libDir = Join-Path (Split-Path -Parent $scriptDir) "_lib"
. (Join-Path $libDir "beacon-adapter.ps1")

# ... build $envelope as a hashtable here ...

Invoke-BeaconAdapterEvent -Envelope $envelope -SessionsDir $sessionsDir -ConfigPath $configPath `
  -StateDir $stateDir -HostName $beaconHost -SourceName "reasonix"
exit 0
```

Note `beacon_lib_setup_transport`/the Windows-profile-resolution parts of
`beacon-adapter.sh` are WSL-flavored conveniences (resolving
`C:\Users\<user>\...` from inside WSL) -- if your tool runs on plain Linux
(e.g. the NUC), you likely don't need that at all: just point
`$BEACON_SESSIONS_DIR` at `$HOME/.beacon/sessions` directly and skip
`beacon_lib_setup_transport` entirely.

## Directory layout for your new adapter

```
adapters/<your-tool>/
├── hook.sh / hook.ps1     the adapter itself (whichever platform(s) you need)
├── *.py                   optional: modules the hook loads; installed beside it (adapters/claude/ runs the
│                          engine in-process this way -- `beacon_adapter_engine.process_event(envelope, ctx)`)
├── install.sh             binding logic for your tool's own config format
├── uninstall.sh           reverses install.sh
└── README.md              your tool's event->op mapping + any quirks (mirrors adapters/claude/README.md)
```

`install/install-adapter.sh <your-tool>` will pick this up automatically
once `adapters/<your-tool>/install.sh` exists (see `docs/install.md`).

## Checklist

- [ ] `adapters/<tool>/hook.*` translates your tool's own event payload into
      the normalized envelope, for every lifecycle point your tool has an
      equivalent for.
- [ ] `source` is set to your tool's name on every write.
- [ ] The whole thing is wrapped so it can never fail visibly to your
      tool's harness (see "never-raise" above).
- [ ] `task_opaque` handles any of your tool's own "not real user input"
      wakeups, if it has any (optional if it doesn't).
- [ ] `adapters/<tool>/install.sh` binds your tool's own config to the
      adapter (mirroring `adapters/claude/install.sh`'s idempotent/backup/
      merge guarantees if your tool's config format supports partial
      merging; if it's a flat single-purpose config, simpler is fine).
- [ ] `adapters/<tool>/uninstall.sh` reverses it.
- [ ] `adapters/<tool>/README.md` documents your tool's event->op mapping
      and any quirks (mirrors `adapters/claude/README.md`).
- [ ] Manually drive a sequence of events through your adapter (see
      `docs/install.md` "手动测试"/"Manual testing" for the pattern used for
      Claude Code) and confirm the resulting sid-file states match what you
      expect from the state model above.
