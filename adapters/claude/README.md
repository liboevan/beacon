# Claude Code adapter

The Beacon adapter for Claude Code. Maps Claude Code's 8 hook events onto
the shared, tool-agnostic state machine in `adapters/_lib/` (see
`adapters/_lib/beacon-adapter.sh`'s header for the normalized envelope
contract, and `docs/lamp-semantics.md` for the full state
spec).

Two variants. They bind the same events; `hook.ps1` follows an earlier set of
rules (see `docs/event-schema.en.md` "Hook variant parity"). The rest of this file
describes `hook.sh`.

| Claude Code runs on | File | Bound via |
|----------------------|------|-----------|
| WSL (Linux) | `hook.sh` (bash) | `install.sh` (this dir) or manual paste -- see `docs/install.md` |
| Native Windows (no WSL) | `hook.ps1` (PowerShell) | `windows/install-hook.ps1` (unchanged location -- native-Windows topology is out of scope for this adapter's own `install.sh`, which is bash/WSL-only) |

## Event -> op mapping

| Claude Code event | Shared lib op | Notes |
|--------------------|----------------|-------|
| `UserPromptSubmit` | `turn_start` | Opens a turn. See "the `<task-notification>` quirk" below for what gets excluded from `task`. |
| `Notification` | `notify` | `notification_type` becomes `notify_kind`: a `permission_prompt` always turns the session red; an `idle_prompt` never overrides a conclusion already reached. |
| `Stop` | `turn_end` | Ends a turn. `last_assistant_message` becomes `msg` and is read for a closing mark; `background_tasks` becomes `running_agents` / `running_other`. |
| `SubagentStart` | `subagent_start` | Adds `agent_id` (or an anonymous slot if absent) to the active count. |
| `SubagentStop` | `subagent_stop` | Removes it; `bg_done` if nothing else runs and the main turn already ended. Ignored when its start was never seen: Claude Code's internal helpers send only the stop. |
| `PreToolUse` | `touch` | Keep-alive. `AskUserQuestion` and `ExitPlanMode` also set `ask_user`, which turns the session red with the question's text. |
| `PostToolUse` | `touch` | Keep-alive; also how an answered permission prompt is noticed (Claude Code has no event for it). |
| `SessionEnd` | `session_end` | Closed-session zombie fix. Deletes the sid file and this session's private bookkeeping so a closed session contributes to no lamp at all -- see "SessionEnd (session close)" below. |

Any other `hook_event_name` is silently ignored (never-raise contract --
matches the pre-refactor hook, which only ever branched on the original five
lifecycle events).

## `reason`

Every value and the rule that writes it: `docs/lamp-semantics.en.md` "Per-session
state machine" and "`reason`: qualifying a state".

## Name and pane

On `UserPromptSubmit` and `Stop` the hook also sends the session's `name`
(from `~/.claude/sessions/<pid>.json`, else the payload's `session_title`, else the
`claude` process's `--name`) and, from its
environment, `zellij_session`, `zellij_pane` and `distro`. The widget uses them
to label a queue row and jump to it; see `docs/attention-queue.en.md`.

## `SessionEnd` (session close)

Claude Code fires `SessionEnd` when a session closes or exits. A killed process
never fires it: `beacon-serve` filters that record out and `hook.sh`'s garbage
collection deletes it later (`docs/event-schema.en.md` "Internal hook
bookkeeping"). `session_end` deletes
that session's sid file immediately (and this adapter's own private
per-session bookkeeping file -- `main_turn`/active-subagent-set -- under
`${TMPDIR}/claude-beacon/agents/<sid>.json` plus its lock files), so a
closed session contributes to no lamp on the very next widget poll. Silent
no-op if the sid file/bookkeeping is already gone (e.g. already dropped by
the widget's own stale/drop cutoff). Never toasts.

## Keep-alive (`touch`, v2 wrap-up Pass B)

Root cause of the "long task -> all lamps went off" bug this fixes: every
sid-file write restamps `ts` to "now", but a long `working` turn with no
lifecycle sub-events (no subagents, no notifications) never gets a write at
all until `Stop` finally fires -- so `ts` ages past `stale_minutes` (lamp
turns off) and then `drop_minutes` (file deleted), even though the session
is genuinely still running.

`PreToolUse`/`PostToolUse` close that gap from the producer side: a long
turn is long because it's calling tools, so binding both events to the
shared lib's `touch` op re-stamps `ts` on every tool call, keeping a
genuinely-active session's file fresh without any background process.
`touch` never creates a new session file and never changes
`who`/`cwd`/`task`/`msg`. It changes `state` in two cases only: a tool call that
asks the user something, and the tool calls that show a prompt was answered. If no session file exists yet
for this `sid` (state not yet established by `turn_start`), it's a silent
no-op. See `adapters/_lib/beacon_adapter_engine.py`'s `touch` handler (and
`adapters/_lib/beacon-adapter.ps1`'s equivalent case) for the implementation,
and the widget side of this same fix (`working_max_minutes`) in
`docs/lamp-semantics.md` "State-aware staleness".

## Claude-specific quirks (the reason this needs its own adapter file)

- **The `<task-notification>` / system-injected-prompt ignore rule.** Claude
  Code delivers certain harness-internal wakeups (e.g. background
  task-completion notifications) as a `UserPromptSubmit` event whose
  `prompt` is NOT something the user typed -- confirmed example: it starts
  with `<task-notification>\n<task-id>...`. `hook.sh`/`hook.ps1` detect this
  (a small, documented marker list: `<task-notification`, `<system-reminder`,
  `[system notification`, `<agent-message`, `another claude session sent a
  message`, and the substring `not user input`) and set the
  envelope's `task_opaque`/`taskOpaque` flag, which tells the shared lib to
  preserve whatever `task` is already on file instead of overwriting it with
  this noise. This detection is Claude-specific -- a different tool's
  adapter would have its own equivalent list (or none at all) for its own
  harness-internal wakeup shapes.
- **The default `Notification` message text** (`"Claude needs your input"`)
  is applied here, in the adapter, when Claude Code's own payload doesn't
  carry a `message` -- not in the shared lib, which has no tool-specific
  wording baked in.
- **The `ts`-restamp-on-every-write fact.** Every sid-file write (from any
  of the 8 events) restamps `ts` to "now" -- there's no event that updates
  state/msg/task without also bumping `ts`. This matters for the widget's
  staleness math (`stale_minutes`/`drop_minutes`): a "waiting"/"bg_done"
  session that's genuinely abandoned (no events firing) eventually
  goes stale/dropped, unless `beacon-serve` marks it `alive`: then it stays in the
  queue, and stays red if it waits for a specific answer. A "working" session is different: `PreToolUse`/`PostToolUse`
  (see "Keep-alive" above) restamp `ts` on every tool call, and the widget's
  own `working_max_minutes` cutoff (not `stale_minutes`/`drop_minutes`)
  applies to "working" regardless -- see `docs/lamp-semantics.md`
  "State-aware staleness" for the full fix.
- **`bg_done` derivation.** `bg_done` is never set directly by an event
  handler's "primary" branch -- it falls out of `SubagentStop` bringing the
  active count to zero while the main turn has already ended (`Stop`
  already fired). There is no dedicated "background task fully done" event
  in Claude Code's hook set; the shared lib infers it from the
  turn_end + subagent_stop ordering. See `docs/lamp-semantics.md`'s
  transition table.
- **`who`/label derivation**: `agent_type` (when Claude Code's own subagent
  orchestration sets it) or else the `cwd` basename, with a `"claude"`
  fallback when neither resolves -- computed here before being handed to
  the shared lib as `label` (which just appends `#<sid tail>`).

## Files

- `translate.py` -- Claude Code's payload -> the normalized envelope. The one
  place this tool's field names and quirks are read.
- `hook.sh` -> `hook.py` -- the command hook: one `python3` process per event
  that runs `translate.py` and the shared engine. `hook.sh` is the file
  `settings.json` binds.
- `hook.ps1` -- the native-Windows hook (earlier rules, see above).
- `install.sh` / `uninstall.sh` -- WSL-only binding logic (production mode,
  driven by `install/install-adapter.sh claude`; `--dev` mode for direct
  repo-path iteration; `--http` to bind HTTP hooks instead of commands -- see
  each script's header).

With `--http`, Claude Code posts each event to `beacon-serve`'s local ingest
listener, which loads `translate.py` and the engine itself; no process starts
per event. The session's pid, name and pane then come from Claude Code's
session registry instead of the hook's own process (`RegistryFacts` against
`HookFacts` in `translate.py`). See `docs/serve.en.md` "Ingest". Native-Windows binding
  stays at `windows/install-hook.ps1`/`windows/uninstall.ps1` (unchanged
  location, now pointed at `adapters/claude/hook.ps1`).

See `adapters/TEMPLATE.md` for how to write an adapter for a different tool.
