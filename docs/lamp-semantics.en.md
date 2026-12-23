# Lamp semantics

> 中文: [中文版](lamp-semantics.md)

This is the canonical spec for Beacon's 3-lamp model — both the per-session
state machine on the hook side, and how the widget renders those states. If
this file and the code (`adapters/claude/hook.sh`, `adapters/claude/hook.ps1`,
`adapters/_lib/beacon_adapter_engine.py` (where the state machine actually
lives), `windows/beacon-widget/LampReducer.cs`,
`windows/beacon-widget/MainWindow.cs`, `windows/beacon-widget/TrayIcon.cs`,
`windows/beacon-widget/LampEffectsState.cs`,
`windows/beacon-widget/BorderHealthState.cs`, `windows/beacon-widget/Staleness.cs`)
ever disagree, one of them is wrong — fix both. See also [`event-schema.en.md`](event-schema.en.md) for the exact
per-session JSON contract these states are written into, [`config.en.md`](config.en.md)
for every widget/hook config key, and the repo root [`README.en.md`](../README.en.md)
for the wider project overview.

## The 3 lamps

Three lamps, always present, each independently **off / solid / blink**, in
fixed traffic-light order left→right: **red, amber, green**. That physical
order and each lamp's own color never change. What changes is *which session
state* lights which lamp:

| Lamp | Session state | Meaning |
|------|---------------|---------|
| 🔴 Red | `waiting` | Needs you — blocked on a specific answer (permission, question, decision; blinks), or the turn just ended with nothing running (solid) |
| 🟡 Amber | `bg_done` | Background completion — the last subagent just finished after you'd already stopped watching that turn |
| 🟢 Green | `working` | Busy — the main turn is in progress, a background task is still running, or the reply said it is waiting on something |
| (none) | `idle` | The reply said everything is done and the session is safe to close. Shown in the queue only |

`waiting` → red, `bg_done` → amber, `working` → green, and `idle` lights
nothing. These strings are the exact `state` values the hook writes — **hook
and widget must agree on the literal strings**. The `reason` field qualifies
the state (see below) and decides whether red blinks or stays solid. Each
session's own state is listed row by row in the
[attention queue](attention-queue.en.md). The
state names themselves are independent of lamp color — `BeaconConfig`'s
`colors.*` keys are named after the lamp they paint (`red`/`amber`/`green`/
`off`), not the state that lights it; see "Widget rendering" below and the
key reference in [`config.en.md`](config.en.md).

## Per-session state machine (the hook's side)

This section describes `adapters/claude/hook.sh` (WSL/Linux). The
native-Windows `hook.ps1` implements an earlier set of rules; the differences
are listed in [`event-schema.en.md`](event-schema.en.md) "Hook variant parity".

The hook keeps some private bookkeeping per main session (keyed by
`session_id`), used only to decide what to write:

- **`main_turn`**: `"working"` after `UserPromptSubmit`, `"ended"` after `Stop`.
- **Active subagent set**: `SubagentStart` adds an `agent_id`, `SubagentStop`
  removes it. Every `Stop` resets the set from the payload's
  `background_tasks`, so one missed event never skews the count for good.
- **Open tool calls**: used to tell whether a permission prompt or a question
  has been answered.

| Event | New `state` / `reason` |
|-------|-------------|
| `UserPromptSubmit` | `working`, `reason` cleared. |
| `Stop` | See "How the end of a turn is judged" below. |
| `Notification` of type `permission_prompt` | `waiting` / `permission`, whatever the main turn or background subagents are doing. A record already on `question` is left alone, keeping the question's text. |
| `Notification` of type `idle_prompt` | A nudge only; it never overrides a conclusion already reached: `idle`, `bg_done`, `waiting` with a `reason`, `working` / `pending` and `working` / `background` all stay as they are. If the turn never got its `Stop` (it was interrupted), the nudge writes `waiting` / `phase_done`. |
| `PreToolUse` for `AskUserQuestion` or `ExitPlanMode` | `waiting` / `question`. |
| Any other `PreToolUse` / `PostToolUse` | Refreshes `ts` only, or returns to `working` when a prompt has just been answered (below). |
| `SubagentStart` | `working`, unless the session is waiting for you, which stays. |
| `SubagentStop` | Nothing if that subagent's start was never seen. Nothing if the session is `waiting` or `idle`. Otherwise `bg_done` when the main turn has ended and no other background task runs, else `working`. |
| `SessionEnd` | Deletes the record. |

### How the end of a turn is judged

`Stop` takes the first rule that holds. Rules 1, 2 and 4 read a **closing
mark** in the reply:

| Order | Condition | `state` / `reason` |
|---|---|---|
| 1 | The last line is neither mark of rules 2 and 4, and a line starts with `⚖️` (a decision section) | `waiting` / `decision` |
| 2 | The last line starts with `⏳` | `working` / `pending` |
| 3 | A background task is still running (subagent, shell, monitor) | `working` / `background` |
| 4 | The last line ends with `🦀` | `idle` / `out` |
| 5 | None of the above | `waiting` / `phase_done` |

A session that uses no marks only ever
reaches rule 3 or 5.

A long-lived background shell (a dev server, say) keeps an unmarked session on
rule 3, so it shows green.

### When a prompt counts as answered

Claude Code sends no "the user approved" event, so the answer is inferred from
the tool calls around it. The session returns to `working` when either holds:

- **Every** tool call that was open when the prompt appeared has finished. One
  of several parallel calls finishing is not enough: it may not be the one
  waiting for approval.
- The main agent starts a new tool call (for example after a refusal). A
  subagent's new call does not count.

So after a slow command is approved, red stays lit until that command ends.

### Why a `SubagentStop` without a start is ignored

Claude Code's internal helper agents send `SubagentStop` but no
`SubagentStart`, mostly with an empty `agent_type`. Counting them as finished
background work would turn a red lamp that had just come on to amber.

## `reason`: qualifying a state

| `state` | `reason` | Meaning |
|---|---|---|
| `waiting` | `permission` | A tool call needs your approval |
| `waiting` | `question` | A question or a plan needs your answer |
| `waiting` | `decision` | The reply closes with a `⚖️` decision section |
| `waiting` | `phase_done` | The turn ended and declared nothing |
| `working` | `pending` | The reply says it is waiting on something (`⏳`) |
| `working` | `background` | The turn ended, a background task still runs |
| `idle` | `out` | The reply says all is done (`🦀`) |
| `working`, `bg_done` | `""` | Nothing to qualify |

`permission`, `question` and `decision` are **urgent**
(`SessionRecord.IsUrgent`): they wait for a specific answer. A `waiting` record
with no `reason` (an older producer) is treated as urgent too.

## Effects (the widget's side)

`windows/beacon-widget/LampReducer.cs` reduces every session file's `state`
(plus config) into one `LampEffect` (`Off` / `Solid` / `Blink`) per lamp.
Three lamps are **always present**; each lamp only answers "is there ≥1 session currently in this
state", reduced across every `*.json` file in the sessions dir on every poll
tick. Multiple sessions/states coexist naturally.

| Lamp | Off | Solid | Blink |
|------|-----|-------|-------|
| Red | no session is `waiting` | the only `waiting` sessions are `phase_done` | ≥1 session is urgent (permission, question, decision) |
| Amber | no session is `bg_done` (or the only `bg_done` session(s) have gone stale) | ≥1 `bg_done` session is past its brief blink window, stays solid indefinitely from there | a `bg_done` session is within `done_blink_seconds` of the moment it entered `bg_done` |
| Green | no session is `working` | ≥1 session is `working` — flat (`working_effect: "solid"`, default) or a slow breathing fade (`working_effect: "pulse"`) | — |

**Note**: how long each state stays lit differs; see "State-aware staleness"
below.

`working_effect: "pulse"` is a floating-widget-only rendering choice (the
lamp's Off/Solid *state* from the table above is unchanged either way). The
tray icon's mini-lamp always renders green as flat solid/off, regardless of
`working_effect` — animating a systray icon at that size isn't worth the
redraw churn.

- **Red clears on your answer**: your next prompt, or the approved tool call
  finishing, writes `working`, which drops that session out of the
  red pool on the widget's next poll tick.
- **Any lamp clears on session close**: `SessionEnd` (see
  [`event-schema.en.md`](event-schema.en.md) "SessionEnd — deleting the sid
  file") deletes the sid file outright, regardless of which state it was in
  — a closed session drops out of whichever pool it was contributing to on
  the widget's very next poll tick, the same way `working`'s
  `working_max_minutes` cutoff or `waiting`/`bg_done`'s `stale_minutes`
  eventually would, just immediately instead of on a timer.
- **Amber persists until new prompt or stale**: no wall-clock decay. A
  `bg_done` session stays solid until it either leaves `bg_done` (a fresh
  `UserPromptSubmit` flips it to `working`) or goes stale (`stale_minutes`,
  stops counting toward any lamp) or is dropped (`drop_minutes`, file
  deleted). Once dark, a session whose process is alive still has its
  row in the [attention queue](attention-queue.en.md).
  Notably, this includes Claude Code's own idle "waiting for input"
  `Notification`, which fires ~60s into a genuinely idle turn — without the
  hook's `bg_done`-current-state guard (see the transition table above),
  that notification would silently demote amber back to red the moment it
  fired after a background completion; the hook now leaves the sid file
  untouched in that case instead.
- **Green while subagents run**: `SubagentStart` yields `working`
  whether or not the main turn has ended, unless the session is waiting for you — so a background
  agent still chugging away after you've stopped watching keeps the green
  lamp lit, not amber, until it actually finishes.
- **Amber on background completion**: the moment the *last* running
  subagent finishes while the main turn has already ended, with no other
  background task left and the session neither waiting for you nor `idle`, it
  flips straight to `bg_done` (amber) — the "I stepped away and it's done
  now" signal.

**One-line context label**: the highest-priority triggering session's
`name — task` (`who` when it has no `name`; state priority `waiting` >
`bg_done` > `working`, with an urgent `waiting` ahead of `phase_done`), so you know which terminal to go to when summoned, e.g.
`nikita #a1b2 — traffic-light widget`. Truncated to ~60 chars. Empty
(`Beacon — idle`) when nothing is active. The floating widget shows just the
3 lamps by default — no inline text, so it stays compact — and reveals this
label as a hover tooltip instead of a permanent label.

The hover tip shows the session's name, what it wants and how many sessions are
open, plus the host name when the session is on another machine. The tray icon uses
the system's one-line tooltip.

**Debounce**: every lamp's *displayed* effect only changes after the newly
computed value has been the latest observed value continuously for
`debounce_ms` — a rapid raw flip (e.g. two poll ticks racing a hook's
read-merge-write) never visibly flickers the lamp.

**Single-instance**: a named OS mutex (`Global\BeaconWidgetSingleInstance`)
guards startup — launching a second `beacon-widget.exe` while one is
already running just exits immediately (exit code 0) rather than spawning a
duplicate window/process.

**High-DPI**: the widget declares itself Per-Monitor-V2 DPI aware (see
`windows/beacon-widget/app.manifest`), so the lamp row lays out and renders
correctly at any Windows display-scale setting (100%, 125%, 150%, ...), not
just 100% — layout is entirely device-independent (`StackPanel` + margins,
no hardcoded pixel positions), and the window re-layouts correctly if
dragged to a monitor with a different scale factor.

## State-aware staleness (v2 wrap-up Pass B)

**The bug this fixes**: the hook only re-stamps `ts` when an **event**
(`turn_start`/`notify`/`turn_end`/`subagent_*`) actually fires. A long turn
with no sub-events in the middle (no tool calls, no subagent activity) ages
its `ts` past `stale_minutes` (lamp stops counting, goes dark) and then
`drop_minutes` (file deleted) with zero real signal that anything went
wrong -- even though the session is genuinely, actively still running. Its
real terminator is the hook's `Stop` event, never a timeout.

**The rules** live in one place, `windows/beacon-widget/Staleness.cs`, shared by
`SessionStore` and `LampReducer`, and by local-dir and HTTP mode alike:

| Session | Lamp goes dark after | Leaves the widget (queue included) after |
|---|---|---|
| `working` | `working_max_minutes` (default 720; 0 = never) | the same; never while `alive` |
| urgent `waiting`, `alive` | never, until you answer | the session closes |
| other `waiting` / `bg_done`, `alive` | `stale_minutes` | the session closes |
| `waiting` / `bg_done` / `idle`, not `alive` | `stale_minutes` (`idle` lights nothing) | `drop_minutes` |

`alive` is added by `beacon-serve` once it has verified the process (see
[`serve.en.md`](serve.en.md) "Pid-liveness reaper"). **File mode has no
`alive`**, so a red lamp waiting for you still goes dark after `stale_minutes`
there.

`phase_done` goes dark even while alive because every open session ends up in
that state; keeping them all lit would leave no signal.

**The producer-side companion fix (keep-alive)**: widening the cutoff alone
isn't enough -- see `adapters/claude/README.md` "Keep-alive": Claude Code's
`PreToolUse`/`PostToolUse` events are now also bound to the shared engine's
`touch` op, re-stamping `ts` before and after every tool call. A turn that's genuinely busy calling
tools stays fresh on its own, without ever needing the `working_max_minutes`
safety net -- that cap only ever matters when the hook has genuinely crashed
or `Stop` never fired at all.

**The pid-liveness reaper (complementary, not a replacement)**: even with
the above, a session whose Claude Code process is suspended (`kill -STOP`,
proc state `T`) or killed (`kill -9`) never gets to fire `SessionEnd`, so it
would otherwise sit at `working` (green) for the full `working_max_minutes`
window even though nothing is actually running. `serve/beacon_serve.py`
catches this immediately instead of waiting on that safety net: it filters a
record, whatever its state, out of the `/sessions` response the moment its owning
process is found to be dead, a zombie, stopped/suspended, or reused by an
unrelated process (via `pid`/`pid_start`, written by `hook.sh` on
Linux/WSL — see [`event-schema.en.md`](event-schema.en.md) "pid"/"pid_start"
and [`serve.en.md`](serve.en.md) "Pid-liveness reaper"). This is filter-only
(never deletes the sid file) and pid-less/Windows/cross-host records are
never affected, so `working_max_minutes` remains the safety net for every
case the reaper can't see (Windows producers, or a hook that crashed before
ever writing a pid).

## Lamp effects (v2 polish)

On top of the off/solid/blink model above, 4 additional effects layer in,
all implemented widget-side only (no hook change needed), each with its own
`config.json` toggle, all on by default (`red_escalate_minutes` defaults to
`5`; `0` disables it). Implemented in
`windows/beacon-widget/LampEffectsState.cs` — a pure, headlessly-unit-testable
tracker class that fills in exactly the "compare this poll against a
previous one" gap `LampReducer` deliberately doesn't cover (it's a
stateless, single-pass reducer by design — see its own class comment).

### Green-pulse

A session stays `working` (green already solid), but its record `ts`
advances between polls — i.e. "something happened, but the lamp color
didn't change" (a new turn started, or the main turn ended while a subagent
keeps going) — the green lamp briefly pulses ~3x, then settles back to
solid. This is exactly the "something happened but the color didn't change"
acknowledgement Evan asked for.

- Tracks the last-observed `ts` per `(host, sid)`; a positive `ts` delta
  only triggers once a prior baseline exists for that session — **first
  sight of a session** (no baseline yet) never triggers, and mere poll
  jitter (no `ts` change) never triggers either.
- Only fires when green was ALREADY solid both before and after this poll
  (not a fresh off→on transition) — that transition belongs to entry-pulse
  below instead; this guard is what keeps the two mutually exclusive rather
  than double-firing on the same transition.
- Config: `green_pulse_on_update` (default `true`).
- Floating widget only, same precedent as `working_effect` (see "Tray
  limitations" below) — the tray's mini green lamp always renders flat.

### Entry-pulse

A lamp's COMMITTED (actually-rendered, post-debounce) effect transitions
from off to lit (solid or blink) this poll — give it one brief pulse, for
consistency with red's existing blink and amber's existing brief
blink-then-solid. Since red and amber already have their own on-entry
flourish, this effect is mainly visible on **green** the first time it
lights — which is exactly the case Evan asked for.

- Config: `entry_pulse` (default `true`).
- Floating widget only, same rationale as green-pulse.
- Shares the same pulse animation as green-pulse
  (`MainWindow.TriggerGreenAckPulse`) — both are fundamentally "green, give
  me one brief ack", just with different triggers.

### Red-escalation

An urgent `waiting` session (permission, question, decision; not `phase_done`)
left unattended past `red_escalate_minutes`
(default `5`; `0` = disabled) gets its blink escalated one step — brighter
and more attention-grabbing (`BeaconConfig.Brighten`, scaling the red lamp's
lit color toward white) — rather than escalating forever into something
obnoxious: **one step only**, then it stays there.

The clock is **not** the record's `ts`: every write re-stamps `ts`, keep-alives
included, so a session with activity around it might never escalate. The widget
instead tracks, per `(host, sid)`, when it first saw the session urgent. That entry
is cleared once the session is no longer urgent (answered, or `phase_done`; see
`LampEffectsState.PruneMissing`), so the next wait starts a fresh clock.

- Config: `red_escalate_minutes` (default `5`; `0` = disabled).
- Applies to **both the floating widget and both tray styles** — it's just
  a brighter "lit" color swap, not a cadence change, so it needs no extra
  timer and both surfaces reuse the same color-resolution path (the
  `redEscalated` parameter on `MainWindow.SetDot` / `TrayIcon.UpdateState`).

### Idle heartbeat

When all 3 lamps are off AND at least one enabled source is confirmed
healthy (no sessions at all, but the widget can actually see that), a very
faint, very slow "alive" breathing effect layers onto all 3 dots, so you can
tell the widget itself is alive versus frozen/crashed. Deliberately fainter
and slower than any real lamp effect (amplitude `1.0→0.65`, 4s half-cycle,
versus `working_effect: "pulse"`'s `1.0→0.35`, 1.4s half-cycle) so it's never
mistaken for actual activity.

- Config: `idle_heartbeat` (default `true`).
- Floating widget only. The tray icon's redraw model only repaints when its
  render "signature" changes (see `TrayIcon.UpdateState`'s `signature`
  dedup check) — there's no continuous-animation loop to hook into there.
  Making this work on the tray too would need a dedicated redraw loop,
  which is out of scope for this pass — deliberately left as a
  floating-widget-only feature, documented here as a known limitation
  rather than forcing an awkward tray approximation.

**Idle-heartbeat / border-health coupling (v2 wrap-up Pass C fix)**: before
this pass, the heartbeat played whenever all 3 lamps were off, full stop —
which wrongly included the case where every enabled source is unreachable
(no data at all, not genuine calm-idle). The heartbeat now requires BOTH "no
active sessions" (all 3 lamps off, unchanged) AND ">=1 enabled source
confirmed healthy" (`BorderHealthResult.AnyHealthySource` — see "Widget
border health" below) — `LampEffectsState.ShouldShowIdleHeartbeat` takes
this as an explicit third parameter now. An all-sources-down widget shows
the blackout border instead (below) and gets NO heartbeat: the lamps read
as unknown/not-trustworthy in that state, never as a falsely-reassuring
"everything's calm."

## Widget border health (v2 wrap-up Pass C)

The housing **border** (the whole-widget FRAME — `border_thickness`/
`border_color`, see "Housing border" above — never the 3 lamp dots
themselves) is a second, separate signal, layered on top of everything
above: an AGGREGATE reachability channel across every currently ENABLED
source, deliberately ORTHOGONAL to the 3 lamps. The lamps answer "what's
happening in the sessions this widget can currently see"; the border
answers "can this widget currently see anything at all, from every source
it's supposed to be watching". A down source could otherwise hide a
genuinely red/waiting session behind a calm "all lamps off" — the border is
the independent signal that tells you not to trust that calm reading.
Implemented in `windows/beacon-widget/BorderHealthState.cs` (a pure,
per-poll-history tracker, same "one instance lives for the widget's whole
lifetime" shape as `LampEffectsState`) and applied by
`MainWindow.ApplyBorderHealth`.

**Sources, in both modes**: in HTTP multi-source mode (`sources` configured
— see [`architecture-v2.en.md`](architecture-v2.en.md) "Widget: multi-source
consumer"), each configured `sources` entry is its own source, keyed by
`url`, fed from `HttpSourcePoller`'s own per-source `Ok`/`Enabled` result
every poll tick (never a throw — see that class's per-source-degrade
contract). **Local-dir mode has no `sources` list at all** — there is a
single IMPLICIT local source (`BorderHealthState.LocalSourceKey`), whose
health is the local sessions-directory read's own success/failure:
`SessionStore.Load` now has an `out bool ok` signal, true unless the
directory enumeration itself threw (a genuine read failure — permission
error, I/O error, etc.); a directory that simply doesn't exist yet (nothing
ever written) or is merely empty (no active sessions) is NOT a failure. A
local read failure is thus treated exactly like "the single implicit source
went down" for border-health purposes, documented here as the local-dir
equivalent of an HTTP source's per-source degrade.

**3 treatments** (`BorderTreatment` — `Healthy` / `Degraded` / `Blackout`),
computed once per poll tick from the CURRENT set of enabled sources'
debounced (see below) health:

| Treatment | When | Border look |
|-----------|------|--------------|
| `Healthy` | Every enabled source reachable (or `border_health_enabled: false`, or zero sources enabled at all) | The plain, configured look (`border_color`/`border_thickness`) — completely unchanged from before this feature existed |
| `Degraded` | ≥1 enabled source down, but ≥1 still up | The border color slowly pulses (1.6s half-cycle) between `border_color` and `border_degraded_color` (default a neutral slate-blue, `#5B7A99`) |
| `Blackout` | EVERY enabled source down | The border color pulses faster (0.8s half-cycle) between a near-black neutral tone and `border_blackout_color` (default a light neutral grey/silver, `#C9CDD3`) — an attention state |

**Deliberately never a red/amber hue** — both pulse colors are neutral
tones by design (slate-blue, grey/silver), specifically so the border can
never be confused with a lit red (`waiting`) or amber (`bg_done`) lamp; the
border communicates reachability, the lamps communicate session state, and
conflating their colors would blur that distinction. The pulse (an
animated `ColorAnimation` on the housing `Border`'s `BorderBrush`) is itself
the "pattern/animation" cue that distinguishes a border-health state from
the lamps' own off/solid/blink vocabulary.

**Debounce (no flapping)**: a source is only DECLARED down after
`border_health_debounce_failures` (default `3`) CONSECUTIVE failed polls —
a single blip never flips the border. Recovery is always immediate: the
very next successful poll clears that source's down state right away, no
debounce on the way back up. This asymmetry (slow-to-declare-down,
instant-to-clear) is the whole "no flapping" contract — see
`BorderHealthState`'s own class comment.

**A disabled source is never "down"** — `sources` entries with
`"enabled": false` (paused from the Sources submenu — see "Settings menu"
below) are excluded from the aggregate entirely and never contribute a
failure, so intentionally pausing a source (e.g. the office PC when away)
never degrades or blacks out the border. If EVERY source is disabled (zero
enabled sources), the border stays `Healthy` (an intentional user choice,
not a failure) but the idle-heartbeat gate (`AnyHealthySource`) is `false`
in that case too — no source is confirmed healthy to gate a reassuring
pulse on, since there's nothing left enabled to check.

**Per-source health glyph (Sources submenu)**: in HTTP multi-source mode,
each `sources` entry in the settings menu's Sources submenu (see "Settings
menu" below) is refreshed every poll tick (`MainWindow.
UpdateSourcesMenuHealth`) with a leading glyph plus a last-success age
suffix: `✓` reachable, `⏱` timing out (failing this poll, but not yet past
the debounce threshold), `✗` down (debounced/committed). A disabled entry
gets no glyph at all. **Local-dir mode has no `sources` list**, so there's
nothing to add a glyph to there — the border itself is that mode's health
signal instead (see "Sources, in both modes" above).

**Master opt-out**: `border_health_enabled` (default `true`) — `false`
forces the border to always render `Healthy` (the plain look) regardless of
actual source health, AND makes the idle-heartbeat gate fall back to its
pre-existing "all lamps off, full stop" trigger (see "Idle-heartbeat /
border-health coupling" above) — a complete opt-out to the exact behavior
from before this feature existed.

Config keys: `border_health_enabled`, `border_health_debounce_failures`,
`border_degraded_color`, `border_blackout_color` — see
[`config.en.md`](config.en.md) for full defaults/detail.

### Tray limitations, at a glance

| Effect | Floating | Tray (combined / separate) |
|--------|----------|------------------------------|
| Green-pulse | Yes | No (same precedent as `working_effect: pulse` — the mini lamp always renders flat) |
| Entry-pulse | Yes (mainly visible on green) | No (same reason) |
| Red-escalation | Yes | Yes (just a brighter "lit" color swap, no animation needed) |
| Idle heartbeat | Yes | No (no continuous redraw loop on the tray surface — see above) |

## Surfaces: floating / tray / both

Controlled by `mode` in `config.json` (default `"both"`, see
[`config.en.md`](config.en.md)):

| Mode | What renders |
|------|--------------|
| `floating` | Just the lamp-strip window (see "Effects" above) |
| `tray` | Just a system-tray (notification area) surface — see "Tray style" below for `combined` vs. `separate`. Hover it for the same one-line context tooltip the floating widget shows |
| `both` | Both at once (default, so you can compare) |

Switch modes live from the settings menu (below) — no restart needed, and
the choice persists back to `config.json`.

## Tray style: combined / separate

Controlled by `tray_style` in `config.json` (default `"combined"`) —
only relevant when `mode` is `tray` or `both`:

| Style | What renders in the tray |
|-------|--------------------------|
| `combined` | One tray icon: the mini 3-lamp (all three lamps in one small icon), live-updated the same way as the floating strip (default, unchanged from before this key existed) |
| `separate` | Three independent tray icons — one per lamp (red / amber / green) — each rendered full-size, roughly 3× the diameter of a single lamp inside the `combined` icon, so each is bigger and more noticeable on its own. Each icon reflects that one lamp's off/solid/blink exactly as the `combined` icon renders it per-lamp: off is the same dim/dark `colors.off` shade (so all three stay visibly present, not just missing), lit is that lamp's color, and blink is the same on/off swap. All three share the same one-line context tooltip |

Both styles share the exact same right-click settings menu, opened at the
cursor on whichever icon you clicked (see "Settings menu" below) — with
`separate`, right-clicking any of the three works identically since all
three route to the one shared menu.

Switch styles live from the settings menu's **Tray Style** submenu — no
restart needed, and the choice persists back to `config.json`. Switching
never leaks a tray icon: the old icon(s) are explicitly removed
(`Shell_NotifyIcon(NIM_DELETE)`) and their icon handles destroyed before the
new style's icon(s) are added (see `TrayIcon.cs`'s `TeardownSlots()`).

Each icon (the 3 `separate` icons and the single `combined` icon) is
registered with a fixed, hardcoded GUID (`NIF_GUID`/`guidItem` in
`TrayIcon.cs`), not the default `(hwnd, uID)` identity. This matters because
this app's `hwnd` is a brand-new value every launch, so identifying icons by
`(hwnd, uID)` made Explorer treat every restart's icon(s) as entirely new and
re-place them from scratch — shuffling red/amber/green order and position in
the tray on every restart. A hardcoded GUID keeps that identity stable across
restarts, so Explorer preserves each icon's taskbar position instead of
reshuffling it. Per `NIF_GUID`'s documented semantics this identity is also
bound to the exe's file path — stable here since Beacon's installed exe lives
at a fixed path. If a prior instance died without cleanly removing its
icon(s) (crash/kill before `Dispose()`), `TrayIcon.cs` detects the resulting
"GUID already registered" add-failure and retries once (delete-then-add) so
the new instance still gets its icon. Note this only stops the *involuntary*
restart shuffle — a user who manually drags an icon to a different tray
position keeps making that choice themselves; Windows still owns manual
reordering.

## Background opacity

`"background_opacity"` (default `1.0`, clamped `0.0`–`1.0`) controls **only**
the housing `Border`'s own background alpha — the dark backplate behind the
lamp row. The 3 lamp dots are separate child `Ellipse`s and always render
fully solid/opaque regardless of this setting, and the whole-window
`Window.Opacity` is never touched, so this key can never dim the lamps
themselves:

| `background_opacity` | Result |
|-----------------------|--------|
| `1.0` (default) | Normal opaque housing backplate, full-brightness lamps |
| `0.5` | Half-see-through backplate, full-brightness lamps on top |
| `0.0` | Fully transparent backplate — only the border outline + the 3 solid lamp dots are visible against the desktop |

The border outline (`border_thickness`/`border_color`, below) always renders
regardless of `background_opacity` — it's a separate `Border` property from
`Background`, so the lamp cluster keeps a defined edge against any wallpaper
even at `background_opacity: 0`. Dragging (grab a lamp), right-click (the
same settings menu), the hover tooltip, and the green lamp's pulse effect all
keep working exactly the same at every opacity level — none of that is tied
to the backplate's paint. Live-switchable from the settings menu's "Reload
config".

The `Window` itself has always painted fully transparent
(`AllowsTransparency` + a transparent `Background`); `background_opacity`
only scales the inner housing `Border`'s own background brush's alpha
channel. This replaces an earlier design where a `transparent` bool fully
removed the backplate and a separate `opacity` key applied `Window.Opacity`
to the *entire* window (housing and lamps together, wrongly dimming the
lamps along with the housing). Folding both into one alpha-only
`background_opacity` key removes that axis entirely: the lamps can never be
dimmed by a transparency setting, by construction. An old config file with
`"transparent"` still set is read as a fallback (`true` →
`background_opacity: 0`, `false` → `1`) so it keeps rendering the look it
had, but `background_opacity` is what's written from here on and takes
precedence if both keys happen to be present.

## Housing border

`"border_thickness"` (default `2.0`, DIPs; `0` = no border) and
`"border_color"` (default `#33383F`, a deep slate) draw an outline around
the housing `Border`, tuned for a more traffic-light-housing frame look.
Crucially, the border **still renders at `background_opacity: 0`** — it's a
separate property from the housing's background paint, so even with no
backplate at all, the lamp cluster keeps a defined edge against any
wallpaper. Live-switchable from the settings menu's "Reload config".

## Off-lamp style

`"off_style"` (`neutral` | `tinted`, default `tinted`) controls how an *off*
lamp renders:

| Style | An off lamp renders as |
|-------|-------------------------|
| `neutral` | `colors.off` (flat neutral grey) — the original look |
| `tinted` | a darkened version of that lamp's **own** lit color (dark red / dark amber / dark green) — like a real traffic light's unlit colored lens, computed by scaling the lit hex's RGB down toward black (`BeaconConfig.Darken`) |

Applied everywhere a lamp renders — the floating widget and both tray
styles (`combined` and `separate`) — via the same `Darken()` mechanism, but
**not all at the same brightness**. The floating widget uses `Darken()`'s
default ~40% factor. Each tray style tunes its own, brighter factor (~55%)
instead, for a rendering problem specific to that surface, not the widget:

- `combined` — with 3 mini lamps packed into one 32px icon there's no room
  for a per-lamp backing plate (see below), so a same-brightness tinted-off
  dot sitting directly on the tray's own background under-read against a
  dark taskbar; a brighter factor compensates for the lost backing-contrast
  (`TrayIcon.ResolveCombinedOffHex`).
- `separate` — each lamp keeps its own backing plate (no backing-loss
  problem), but Windows itself downscales the 32px icon again to the small
  size it actually displays notification-area icons at (commonly 16x16),
  and at the widget's ~40% factor dark red and dark amber sit close enough
  in RGB (similar red channel, low shared luminance) that this second,
  tray-only downscale reads them as a near-identical muddy brown; a
  brighter factor keeps each lamp's hue legible after that downscale
  (`TrayIcon.ResolveSeparateOffHex`).

Both tray-only factors currently land on the same value (~55%) — that's a
coincidence of two independently-tuned legibility floors, not a shared
constant; each has its own named factor in `TrayIcon.cs` and can move
independently. The floating widget's own off lamp is unaffected by either.
Live-switchable from the settings menu's "Reload config".

**Opaque-mode contrast**: at `background_opacity: 1` (the default, opaque
look), the housing backplate is a near-black `#141416`, and every lamp
carries a subtle mid-slate bezel ring (`MainWindow.MakeDot`'s `Stroke`)
regardless of its lit/off state — together with the ~40% tint brightness
above (bumped from an earlier ~28%, which sat too close to the housing's own
luminance), a `tinted`-off lamp stays clearly distinguishable from the
housing rather than blending into it. The same bezel ring is present at
every `background_opacity` level, including `0`. This is a deliberate
3-part tuning (backplate depth + tint factor + bezel ring), not one knob —
each moves the same "tinted-off lamp reads as indistinguishable from the
housing" problem from a different direction, and no single change alone was
judged a clean enough fix.

**Tray icons get their own version of the same contrast fix.** The
system-tray lamp(s) render on a bare 32px canvas with no widget housing
behind them. `separate` (`RenderSingleLampPng`) paints a small dark
circular backing behind its one lamp plus the same bezel ring stroke, since
one lamp per icon has plenty of room for it. `combined`
(`RenderCombinedPng`) skips that backing rect — 3 mini lamps packed into the
same 32px canvas made a full backing plate read as cramped/muddy — and
keeps only the per-lamp bezel ring, compensating with its own brighter
off-tint factor instead (see above). Both styles' bezel ring is the same
stroke either way, before Windows composites the icon onto the taskbar. See
`TrayIcon.cs`'s `HousingBrush`/`LampRingPen`/`LampRingBrush`.

## Widget size (scale)

`"scale"` (default `1.0`, clamped `1.0`–`10.0` — see
[`config.en.md`](config.en.md)) is a **rendering knob for the floating widget
only**: a uniform size multiplier applied to the whole lamp strip.

| `scale` | Floating widget | Tray icon(s) |
|---------|-----------------|--------------|
| `1.0` (default) | The measured 82×30 DIP strip — byte-identical to how it rendered before this key existed | Unaffected |
| `2.0` | 164×60 DIP | Unaffected |
| `10.0` | 820×300 DIP | Unaffected |

Mechanically it's one `ScaleTransform` set as the housing's
`LayoutTransform`, plus a matching explicit window `Width`/`Height` — so every
lamp diameter, inter-lamp gap, housing padding, corner radius and border
stroke scales together, with nothing to re-tune per size. Everything else
about the widget is unchanged at any scale: drag, right-click, the hover
tooltip, all lamp effects, and the border-health channel all behave
identically (none of them are tied to the widget's pixel size).

**Tray icons are deliberately out of scope.** Notification-area icon
dimensions are chosen by Windows, not by the app, so `scale` has no meaning
there — same floating-only precedent as `working_effect`, `green_pulse_on_update`,
`entry_pulse` and `idle_heartbeat`. Want a bigger tray signal instead? That's
`tray_style: "separate"` (see "Tray style: combined / separate" above).

Switch it live from the settings menu's **Size** submenu (`1x` / `2x` / `5x` /
`10x`) — no restart, and the choice persists back to `config.json`. A
hand-edited in-between value (e.g. `3.5`) is honored too and shows up in that
submenu as **one extra entry below the presets**, `3.5x (custom)`, checked in
place of any preset — so the submenu always carries exactly one checkmark, on
the scale actually in effect, and a custom value reads as a real choice rather
than as "nothing is selected". That entry is checkable like the presets but
clicking it does nothing beyond restoring its own checkmark (it is already the
active value, so there is nothing to apply and `config.json` is not rewritten).
"Reload config" re-applies the key as well, moving the checkmark between a
preset and the custom entry in either direction.

After any scale change the widget is **re-clamped onto the current work
area**, reusing the same clamp that protects a saved drag position across a
display-configuration change (see "Window position" in
[`config.en.md`](config.en.md)) — so growing a widget that sits near a screen
edge slides it back fully on-screen instead of letting it hang off.

Headless proof of the normalization (clamp + NaN/Infinity fallback), the
preset list, and the size arithmetic (82×30 → 164×60 at 2x, 820×300 at 10x) —
run `beacon-widget.exe --selftest-scale`, which needs no display and exits
non-zero with a diff line on any mismatch.

## Pin to all virtual desktops

A normal WPF window (which is what the floating lamp strip is) only shows
on the virtual desktop it was created on — switch desktops and it's gone
until you switch back. `"pin_all_desktops"` (default `true`) pins it so it
follows you everywhere instead, same as how the tray icons already behave
(tray icons are cross-desktop by nature; this setting is floating-widget-only).

This is implemented against an **undocumented** Windows COM surface —
Windows has no public/documented API for "show this window on every virtual
desktop" — so treat it as best-effort, not a guarantee:

- On success: the floating widget shows on every virtual desktop, same as
  the tray icons.
- On failure (unsupported Windows build, a future Windows update that
  rotates the underlying COM interface's identifiers — this WILL eventually
  happen): the widget silently falls back to normal single-desktop
  behavior, one line is appended to the shared debug log (same file,
  `%TEMP%\claude-beacon\debug.log` / `${TMPDIR:-/tmp}/claude-beacon/debug.log`
  — see [`event-schema.en.md`](event-schema.en.md)), and nothing else about
  the widget is affected. Pinning is attempted once at startup, strictly
  after the window/timers/poll loop are already up — it has zero ability to
  block startup or crash the widget, by construction (see
  `windows/beacon-widget/VirtualDesktopPin.cs` for the full contract).

Set `"pin_all_desktops": false` to skip the attempt entirely (no COM calls
made at all). Applied once at startup — change it and relaunch the widget,
rather than "Reload config" (which only re-applies rendering/timing keys
live).

Headless proof of the graceful-degradation guarantee (no Windows virtual
desktops needed) — see [`install.en.md`](install.en.md) "Manual testing" for
the full worked example with `--selftest-pin`.

## Settings menu

**Left-click** the floating widget or the tray icon to open the
[attention queue](attention-queue.en.md); dragging the widget still moves it.
**Right-click** opens the settings menu where you clicked. Menu and queue share
one dark, rounded style (`MenuTheme.cs`):

- **Lamp guide** — opens the queue window with the lamp guide unfolded
- **Mode** — Floating / Tray / Both (radio-style; switches live, persists to `config.json`)
- **Tray Style** — Combined / Separate (radio-style; only takes visible effect while Mode is Tray or Both, but always settable ahead of switching into one of those — switches live, persists to `config.json`; see "Tray style: combined / separate" above)
- **Size** — `1x (default)` / `2x` / `5x` / `10x` (radio-style; the floating widget's size multiplier, applied instantly and persisted to `config.json` as `scale`). Floating-widget-only — tray icons are OS-sized and unaffected. A hand-edited non-preset `scale` adds one extra checked entry, `3.5x (custom)`, below the presets instead of checking one of them; see "Widget size (scale)" above
- **Sources** (v2 Phase 2 — see [`architecture-v2.en.md`](architecture-v2.en.md) "Widget: multi-source consumer") — one checkable item per configured `sources` entry, labeled by its `name` (falling back to its `url` if unnamed); unchecking pauses that source (e.g. the office PC when away) without deleting its config entry — a disabled source is never polled at all (zero requests), takes effect on the very next poll tick, and persists to `config.json`. Reads "No sources configured" (disabled placeholder) when the list is empty. Each item's label is also prefixed every poll tick with a per-source health glyph + last-success age (v2 wrap-up Pass C — see "Widget border health" above): `✓` reachable, `⏱` timing out, `✗` down; a disabled entry gets no glyph
- **Language · 语言** — Follow Windows / 中文 / English (switches live, persists to `config.json` as `language`); covers the menu, the queue, the hover tip and the lamp guide
- **Open config…** — opens `config.json` in the OS default editor (writes the full commented template — see [`config.en.md`](config.en.md) — first if it doesn't exist yet)
- **Reload config** — re-reads `config.json` and applies it immediately (poll/blink intervals, debounce, colors, dock corner, stale/drop minutes, mode, tray style, scale, working effect, background opacity, border thickness/color, off style, the 4 toggles from "Lamp effects" above: `green_pulse_on_update`, `entry_pulse`, `red_escalate_minutes`, `idle_heartbeat`, plus the border-health keys from "Widget border health" above: `border_health_enabled`, `border_health_debounce_failures`, `border_degraded_color`, `border_blackout_color`) without restarting the widget
- **Quit**

## Widget rendering — design decisions

- **Green is solid, not blinking.** Green is the common/default "lit" lamp —
  it's on whenever something is simply running, the everyday state — so
  reserving blink for red (summon) and amber's brief heads-up flash on a
  background completion keeps the widget calm when several sessions are
  simply running in the background at once.
- **Lamp position and color are fixed; state→lamp is the only thing that's
  configurable via which state exists.** The 3 physical lamps stay
  red/amber/green, left→right, always — only *which session state* lights
  which lamp is a fixed mapping in `LampReducer` (`waiting`→red,
  `bg_done`→amber, `working`→green), and `BeaconConfig`'s `colors.*` keys
  are named after the lamp (`red`/`amber`/`green`/`off`), not the state, so
  restyling a lamp's color never implies restyling what triggers it.
- **Compact by default, context on hover or click.** The floating widget shows just
  the 3 lamps, sized to the lamp row's own measured content — no inline
  label, so the window never has to widen. The one-line `name — task`
  context is a native WPF `ToolTip`; every session is in the queue, one click
  away.
- **Window is sized explicitly, not via `SizeToContent`.** On this exact
  window flavor (`WindowStyle.None` + `AllowsTransparency=true`, PerMonitorV2
  DPI-aware), WPF's `SizeToContent.WidthAndHeight` produces a window
  noticeably wider/taller than its own measured content (confirmed via an
  instrumented capture: the housing measured 82×30 DIP while the
  auto-sized window came out ~133×38 DIP at 125% scale) — every element
  then stretches to fill that oversized window, and since a horizontal
  `StackPanel` doesn't center its children, all the excess lands as dead
  housing to the right of the last (green) lamp. `MainWindow` measures the
  housing itself and sets `Width`/`Height` from that `DesiredSize` instead
  (`SizeWindowToHousing()`) — WPF layout is always DIP-based, so this is
  correct at any DPI scale without extra per-DPI handling.
- **`scale` multiplies that measured base; it never introduces a second
  sizing model.** The size multiplier (see "Widget size (scale)" above) is a
  `ScaleTransform` set as the housing's `LayoutTransform` plus
  `Width`/`Height` = base × scale — and the base is deliberately measured
  with the transform temporarily forced to `Transform.Identity`, then
  re-measured with the real transform restored (`SizeWindowToHousing()`).
  Rationale: whether a `FrameworkElement`'s `DesiredSize` already accounts
  for its own `LayoutTransform` is exactly the kind of layout assumption this
  window flavor already burned us on once (the `SizeToContent` divergence
  just above), so the scaled size comes from explicit arithmetic on a known
  base (82×30 × scale) rather than from trusting that detail. It also keeps
  `scale: 1.0` byte-identical to the pre-scale behavior — Identity in both
  measure passes, so `Width`/`Height` come straight from `DesiredSize`
  exactly as before. The presets are a coarse ladder (1/2/5/10), not a
  slider: an ambient indicator has a handful of useful sizes, not a
  continuum — any in-range value is still available by hand-editing
  `config.json`.
- **Tray icon is raw `Shell_NotifyIcon` P/Invoke, not
  `System.Windows.Forms.NotifyIcon`.** Adding `<UseWindowsForms>true</UseWindowsForms>`
  to get `NotifyIcon` would auto-generate a `global using
  System.Windows.Forms;` alongside this project's existing `global using
  System.Windows;` (from `UseWPF`) — both namespaces define `Application`,
  which would make every unqualified `Application` reference in
  `Program.cs`/`MainWindow.cs` an ambiguous-symbol build error. Staying
  WPF + Win32-interop-only (`TrayIcon.cs`) avoids that regression risk
  entirely, and lets the tray icon's right-click menu be the *same* WPF
  `ContextMenu` instance the floating widget uses (shown via
  `PlacementMode.AbsolutePoint`, converted from the physical cursor
  position to device-independent units via the window's per-monitor DPI
  transform so it lands at the cursor at any display scale) rather than a
  second, parallel WinForms menu to keep in sync.
- **Tray icon + surface modes.** `mode: "floating" | "tray" | "both"`
  (default `both`) controls which surface(s) render, so a tray-only
  footprint is available for anyone who prefers it to the floating strip.
- **Tray style: one icon or three.** `tray_style: "combined" | "separate"`
  (default `combined`) controls whether the tray surface is the original
  single mini-3-lamp icon, or three independent, full-size, single-lamp
  icons (~3× the dot diameter of the mini icon's own lamps) for anyone who
  wants the tray signal bigger and more noticeable than the combined icon
  allows at that size. `TrayIcon.cs` manages this as a list of icon
  "slots" (1 for `combined`, 3 for `separate`), all sharing the same hwnd
  and callback message — so right-click-anywhere-on-any-icon opens the
  identical shared settings menu regardless of style — and tears every
  slot's `Shell_NotifyIcon`/`HICON` down before rebuilding the list on a
  style switch, so switching styles (or quitting) never leaks a tray icon.
- **Tray icon identity is a fixed GUID, not `(hwnd, uID)`.** See "Tray
  style: combined / separate" above for why (`hwnd` is new every launch,
  which shuffles tray icon order/position on every restart without a fixed
  identity to anchor it) and how the stale-GUID add-failure from a prior
  crashed instance is retried.
- **`background_opacity` is a housing-paint alpha, not a hit-testing
  change, and never touches the lamps.** Because the window's hit-testable
  area was never tied to the housing's paint, drag and right-click keep
  working across the same area at any opacity level — no separate
  click-through logic needed. See "Background opacity" above for the full
  rationale.
- **The housing border is independent of the housing background.** WPF's
  `Border` control exposes `Background` and `BorderBrush`/`BorderThickness`
  as separate properties — `background_opacity` only ever touches
  `Background`, so `border_thickness`/`border_color` keep rendering
  regardless, giving the lamp cluster a defined edge even at
  `background_opacity: 0`.
- **`off_style: "tinted"` derives its color, rather than adding 3 more
  config keys.** A tinted off-lamp is computed from the lamp's own lit hex
  (`BeaconConfig.Darken`, scaled to ~40% brightness) instead of asking for
  three separate "dim" colors in `config.json` — so a custom `colors.*`
  palette (see [`config.en.md`](config.en.md)) automatically gets matching
  tinted off-states for free, with nothing extra to keep in sync.
- **Background completion is its own state.** Keeping `bg_done` (amber) apart
  from `waiting` (red) means a background task that finished while you were away
  does not look like someone waiting for you.
- **Blinking is kept for things that need an answer.** A turn that simply ended
  also lights red, but solid; only a permission, question or decision blinks and
  escalates. If both blinked, blinking would tell you nothing.
- **`idle` lights nothing.** A session that declared everything done needs no
  attention; the queue lists it as safe to close.
- **Widget remembers where you dragged it.** The floating widget persists
  its dragged position to `config.json` (`window_x`/`window_y`) on drag-end
  and restores it on next launch — see "Window position" in
  [`config.en.md`](config.en.md). The first-run default dock margin is 36px
  from the screen edge.
- **App icon wired via both `ApplicationIcon` and WPF `Window.Icon`.**
  `ApplicationIcon` in the csproj only sets the compiled exe's own file
  icon (what Explorer shows for `beacon-widget.exe`); it does not affect
  the *live window's* title bar / Alt-Tab thumbnail. `beacon.ico` is also
  embedded as a WPF `Resource` and loaded via a `pack://` URI into
  `Window.Icon` at construction (`MainWindow.LoadAppIcon()`) so both are
  covered from the one source file.
- **`InvariantGlobalization` stays off.** WPF needs culture data to open any
  `ContextMenu`/`Popup`/`ToolTip`, and the widget opens several (the
  settings menu on both surfaces, the hover tooltip) — so this stays
  disabled in the csproj rather than special-cased per popup.

## Closed-loop combo table

A quick reference for how a session's lamp contribution evolves through a
full turn, including a detour through a subagent:

| # | Event | `main_turn` | active count | `state` written | Lamp lit |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | Green |
| 2 | `SubagentStart` | working | 1 | `working` | Green |
| 3 | `Stop` (main turn ends, subagent still running) | ended | 1 | `working` | Green |
| 4 | `SubagentStop` (last one finishes) | ended | 0 | `bg_done` | Amber (brief blink, then solid) |
| 5 | `UserPromptSubmit` (next turn) | working | 0 | `working` | Green (clears amber) |

And the same background-completion path, but the user is away and Claude
Code's own idle "waiting for input" `Notification` fires before they come
back — the amber signal must survive it (this is the fix this section
documents):

| # | Event | `main_turn` | active count | `state` written | Lamp lit |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | Green |
| 2 | `SubagentStart` | working | 1 | `working` | Green |
| 3 | `Stop` (main turn ends, subagent still running) | ended | 1 | `working` | Green |
| 4 | `SubagentStop` (last one finishes) | ended | 0 | `bg_done` | Amber |
| 5 | `Notification` (idle, nothing running — would otherwise mean `waiting`) | ended | 0 | unchanged — sid file not written | Amber (unchanged, **not** demoted to red) |
| 6 | `UserPromptSubmit` (user returns) | working | 0 | `working` | Green (clears amber) |

And the simpler no-subagent path:

| # | Event | `main_turn` | active count | `state` written | Lamp lit |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | Green |
| 2 | `Stop` (no closing mark) | ended | 0 | `waiting` / `phase_done` | Red (solid) |
| 3 | `UserPromptSubmit` (you respond) | working | 0 | `working` | Green (clears red) |

And a mid-turn permission prompt:

| # | Event | `main_turn` | active count | `state` written | Lamp lit |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | Green |
| 2 | `Notification` (permission needed) | working | 0 | `waiting` / `permission` | Red (blinking) |
| 3 | `PostToolUse` (the approved call finishes) | working | 0 | `working` | Green |
| 4 | `Stop` (turn ends, no closing mark) | ended | 0 | `waiting` / `phase_done` | Red (solid) |

And a genuine mid-turn permission request while a subagent is still running
(the fix this section documents — this must show red: the main turn itself
is blocked on the user right now, regardless of what a background subagent
happens to be doing at the same moment):

| # | Event | `main_turn` | active count | `state` written | Lamp lit |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | Green |
| 2 | `SubagentStart` | working | 1 | `working` | Green |
| 3 | `Notification` (permission needed, subagent still running) | working | 1 | `waiting` / `permission` | Red (blinking) |
| 4 | `SubagentStop` (subagent finishes) | working | 0 | unchanged | Red (still blocked on you; a finished subagent does not change that) |
| 5 | `PostToolUse` (the approved call finishes) | working | 0 | `working` | Green |
| 6 | `Stop` (turn ends, no closing mark) | ended | 0 | `waiting` / `phase_done` | Red (solid) |

And an idle "waiting for input" nudge firing *after* the turn already ended,
while a subagent is still running (the earlier false-positive fix stays
unchanged here — the lamp must stay green, not flip red, since this is not
a genuine mid-turn ask and background work is still genuinely in progress):

| # | Event | `main_turn` | active count | `state` written | Lamp lit |
|---|-------|-------------|---------------|------------------|----------|
| 1 | `UserPromptSubmit` | working | 0 | `working` | Green |
| 2 | `SubagentStart` | working | 1 | `working` | Green |
| 3 | `Stop` (main turn ends, subagent still running) | ended | 1 | `working` | Green |
| 4 | `Notification` (idle, subagent still running) | ended | 1 | `working` | Green (stays lit — **not** red) |
| 5 | `SubagentStop` (subagent finishes) | ended | 0 | `bg_done` | Amber |
| 6 | `Notification` (idle, nothing running now) | ended | 0 | unchanged | Amber (an idle nudge never clears it) |

## Possible future enhancements

- **Error-exit subagents**: `SubagentStop` with `exit_reason == "error"` is
  currently treated exactly like a normal completion (`bg_done`, amber). A
  distinct signal for a failed background subagent (e.g. a dedicated
  red/waiting condition) is a plausible future addition, not implemented
  here.
