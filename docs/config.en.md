# Config reference

> 中文: [中文版](config.md)

One plain JSON file, all keys optional (every key has a hardcoded default,
so nothing breaks if the file is missing or partially filled in). The file
is actually JSONC — `//` line comments and trailing commas are both
tolerated by the widget's loader (`JsonDocumentOptions` with
`CommentHandling.Skip` + `AllowTrailingCommas`), so you can leave the
explanatory comments in place while you edit values.

Default location: `%USERPROFILE%\.beacon\config.json` (i.e.
`/mnt/c/Users/<user>/.beacon/config.json` from WSL). Self-documenting by
design — a first-run widget (no `config.json` present yet) writes the full
commented template below to that path automatically, so every setting and
what it does is visible in the file itself without reading this doc. This
repo ships the same content at
[`beacon.config.example.json`](../beacon.config.example.json) — both are
generated from one source, `BeaconConfig.ConfigTemplateJson`, so they can't
drift apart. Copy the example file there yourself (and edit) if you'd rather
not wait for first-run, or use the settings menu's "Open config…" (which
does the same first-run write on demand).

Note: this JSONC formatting only survives until the widget's own
read-modify-write path (`BeaconConfig.MutateConfigFile`, used by the Mode /
Tray Style / Size settings-menu items and by remembering the floating widget's
dragged position) next touches the file — `JsonObject` re-serialization
doesn't preserve comments, so the first drag or Mode/Tray Style/Size switch
after a fresh install rewrites `config.json` as plain, comment-free JSON. Values
are preserved exactly; only the explanatory comments are lost at that point.
Delete `config.json` and relaunch (or use "Open config…" after deleting it)
to get the fully commented template back.

## `sources` is the mode switch (file mode vs HTTP mode)

`sources` is not just another field — it is the **explicit switch between the
widget's two operating modes**, decided by whether the list is **empty**, and
it is strictly one or the other:

- **`sources: []` (empty, the default) → file mode.** The widget reads the
  local sessions directory (`%USERPROFILE%\.beacon\sessions`) directly. No
  HTTP, no token, no `beacon-serve`. This is the simplest single-box setup.
- **`sources: [ {url, token, …}, … ]` (non-empty) → HTTP mode.** The widget
  stops reading the local directory and instead polls each configured source
  over HTTP (`GET {url}/sessions`, bearer token), for viewing one or more
  hosts — including remote ones. Each source needs a `beacon-serve`.

There is **no per-source "local vs http" type** — today it is whole-list
either/or (see [`architecture-v2.en.md`](architecture-v2.en.md) "Future
candidates"). The from-scratch deploy order for each mode is in
[`deploy-runbook.en.md`](deploy-runbook.en.md). The `sources` row in the table
below is that field's own per-entry semantics.

| Key | Default | Meaning |
|-----|---------|---------|
| `_options` | *(reference)* | Documentation-only field listing the allowed values for the string-enum keys (`mode`, `tray_style`, `language`, `off_style`, `working_effect`, `toast`). Ignored by the loader and **preserved across the widget's config rewrites**, so the choices stay visible in your `config.json` |
| `poll_interval_ms` | `1500` | How often the widget re-scans the sessions dir |
| `blink_interval_ms` | `500` | On/off toggle period for a blinking lamp |
| `debounce_ms` | `1200` | Minimum time a raw lamp value must hold before it's displayed |
| `dock_corner` | `"top-right"` | `top-right` \| `top-left` \| `bottom-right` \| `bottom-left` — first-run default dock position, with a ~36px margin from the screen edge. Only used until the widget is dragged for the first time; after that, `window_x`/`window_y` (below) take over |
| `stale_minutes` | `15` | Minutes with no update before a session stops counting toward any lamp. **Does not apply to a `working` session** -- see `working_max_minutes` below (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "State-aware staleness"). In serve mode it also does not apply to a live session waiting for a specific answer |
| `drop_minutes` | `20` | Minutes with no update before a session's file is deleted. **Does not apply to a `working` session** -- see `working_max_minutes` below. In serve mode a session whose process is alive never leaves; HTTP sources are only filtered out of the widget, no file is deleted |
| `working_max_minutes` | `720` | Separate safety cap (minutes), for `working` sessions ONLY: a `working` session's real terminator is the hook's `Stop` event, not a timeout, so it ignores the two short cutoffs above entirely and instead stops counting toward the lamp / gets its file dropped only after this many minutes with no update -- generous by design, so a long real task is never misjudged, and only a truly-dead hook (`Stop` never fired) eventually gets cleaned up. `0` = never expires (a `working` session's file is never age-dropped). See [`lamp-semantics.en.md`](lamp-semantics.en.md) "State-aware staleness" |
| `done_blink_seconds` | `6` | How long amber blinks right when a session enters `bg_done`, before settling to solid (indefinitely, until the session leaves `bg_done` or goes stale) |
| `mode` | `"both"` | `floating` \| `tray` \| `both` — which surface(s) render (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Surfaces: floating / tray / both"). Live-switchable from the settings menu |
| `tray_style` | `"combined"` | `combined` \| `separate` — one mini 3-lamp tray icon, or 3 independent full-size single-lamp tray icons (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Tray style: combined / separate"). Only relevant when `mode` is `tray` or `both`. Live-switchable from the settings menu's Tray Style submenu |
| `language` | `"auto"` | `auto` \| `zh` \| `en` — language of the menu, the queue, the hover tip and the lamp guide; `auto` follows the Windows display language. Live-switchable from the settings menu. Toasts, which the hook fires, stay English |
| `working_effect` | `"solid"` | `solid` \| `pulse` — how the green lamp renders while lit on the **floating widget** (flat color, or a slow breathing fade); the tray icon's mini-lamp always renders green flat regardless |
| `background_opacity` | `1.0` | Housing `Border` **background alpha only**, clamped `0.0`–`1.0` (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Background opacity"). `0` = fully transparent backplate (only border + solid lamps visible), `1` = opaque backplate. The 3 lamp dots always stay fully opaque regardless of this value. Live-switchable via "Reload config". Replaces the old `transparent` bool and whole-window `opacity` key (both removed — a legacy `transparent: true` in an existing config.json is still read as a fallback, mapped to `background_opacity: 0`) |
| `border_thickness` | `2.0` | Housing `Border` outline thickness in DIPs; `0` = no border. Renders even at `background_opacity: 0` (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Housing border"). Live-switchable via "Reload config" |
| `border_color` | `"#33383F"` | Housing `Border` outline color (hex). Live-switchable via "Reload config" |
| `off_style` | `"tinted"` | `neutral` \| `tinted` — an off lamp as flat `colors.off`, or a darkened version of its own lit color (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Off-lamp style"). Live-switchable via "Reload config" |
| `scale` | `1.0` | Floating-widget size multiplier, clamped `1.0`–`10.0` (a NaN/Infinity value falls back to `1.0`). Scales the **floating widget only** — every lamp, gap, padding and border DIP grows together; the tray icon(s) are sized by Windows and are completely unaffected (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Widget size (scale)"). Live-switchable from the settings menu's **Size** submenu, which offers the `1x` / `2x` / `5x` / `10x` presets and persists your pick back here. Any other in-range value (e.g. `3.5`) works when hand-edited — the Size submenu then lists one extra entry, `3.5x (custom)`, below the presets and checks that instead, so the submenu always shows exactly one checkmark on the value actually in effect (clicking that entry is a no-op — it's already active). Also re-applied by "Reload config" |
| `queue_width` | `440` | Width of the session panel that opens on a click, clamped `260`–`800`. The settings menu's **Panel width** submenu offers `300` / `340` / `380` / `440` and persists your pick back here |
| `pin_all_desktops` | `true` | When `true`, the floating widget is pinned so it follows you to every Windows virtual desktop instead of only showing on the one it was created on (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Pin to all virtual desktops"). Best-effort — never blocks startup and never crashes the widget if it fails. Applied once at startup, not live-switchable via "Reload config" (change it and relaunch) |
| `toast` | `"red"` | `red` \| `all` \| `off` — read by **the hook**, not the widget (see [`event-schema.en.md`](event-schema.en.md) "Toasts (hook side effect)") |
| `sources` | `[]` | A list of `{ "name", "url", "token", "enabled" }` entries, polled as `GET {url}/sessions` (with `Authorization: Bearer <token>`) instead of reading the local sessions directory directly. Empty (default) = local-dir mode, unchanged from v1 — still a supported fallback. Non-empty = poll every ENABLED source concurrently (each with its own short timeout, v2 Phase 2), merge all sessions by `host`+`sid`, and tag the context label by host/source. `name` is a short display label for the settings menu's Sources submenu (falls back to `url` if omitted). `enabled` (default `true`, v2 Phase 2) lets you pause one source — e.g. the office PC when away — from that submenu without deleting its entry; a disabled source is never polled at all (zero requests), live-switchable, persists to `config.json`. A source that fails/times out this tick contributes zero sessions this tick without affecting any other source (never shows stale data as live). See [`serve.en.md`](serve.en.md) (running `beacon-serve`) and [`architecture-v2.en.md`](architecture-v2.en.md) "Widget: multi-source consumer" |
| `window_x` / `window_y` | unset | The floating widget's last dragged screen position. Not meant to be hand-edited — the widget writes these itself on drag-end (see "Window position" below) and reads them back on next launch. Unset (the default, e.g. on a fresh install) means "use `dock_corner` instead" |
| `green_pulse_on_update` | `true` | When a session stays `working` (green already solid) but its record `ts` advances between polls, the green lamp briefly pulses ~3x then settles back to solid (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Lamp effects (v2 polish)" → "Green-pulse"). Floating widget only. Live-switchable via "Reload config" |
| `entry_pulse` | `true` | One brief pulse when a lamp's committed effect turns on from off; red/amber already have their own on-entry blink, so this is mainly visible the first time green lights (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Entry-pulse"). Floating widget only. Live-switchable via "Reload config" |
| `red_escalate_minutes` | `5` | A session waiting for a specific answer (permission, question, decision) left unattended past this many minutes gets its blink escalated one step (brighter, `BeaconConfig.Brighten`) — one step only, never escalates further. `0` = disabled. Based on the widget's own "first saw this session urgent" clock, not the record's `ts` (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Red-escalation" for why). Applies to both the floating widget and both tray styles. Live-switchable via "Reload config" |
| `idle_heartbeat` | `true` | When all 3 lamps are off, a very faint/slow "alive" breathing effect layers onto all 3 dots, so you can tell the widget is running vs frozen/crashed (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Idle heartbeat"). Floating widget only — the tray's redraw model has no continuous-animation mechanism. Only plays when `border_health_enabled` sources report **≥1 healthy** (see below) — an all-sources-down widget never shows this reassuring "all calm" pulse. Live-switchable via "Reload config" |
| `border_health_enabled` | `true` | Master on/off for the housing border's reachability channel (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Widget border health"). `false` = the border always shows the plain `border_color` look regardless of source health, and `idle_heartbeat` falls back to its pre-existing "all lamps off" trigger, ungated by source health — a full opt-out to the exact behavior from before this feature existed. Live-switchable via "Reload config" |
| `border_health_debounce_failures` | `3` | Consecutive failed polls required before a source is DECLARED down (debounced, so one blip never flips the border). Recovery is always immediate on the very next successful poll, regardless of this value. Clamped to `>=1` |
| `border_degraded_color` | `"#5B7A99"` | Border color while ≥1 enabled source is down but ≥1 is still up (`Degraded`) — the border pulses between `border_color` and this hex. A neutral slate-blue by design, never a red/amber hue, so it can never be mistaken for the red (`waiting`) or amber (`bg_done`) lamp |
| `border_blackout_color` | `"#C9CDD3"` | Border color while EVERY enabled source is down (`Blackout`) — the border pulses between a near-black neutral tone and this hex, faster than the degraded pulse. A light neutral grey/silver by design, same never-a-lamp-hue rationale as above |
| `colors.red` | `"#E74C3C"` | Red lamp hex color (lit on `waiting`) |
| `colors.amber` | `"#F39C12"` | Amber lamp hex color (lit on `bg_done`) |
| `colors.green` | `"#2ECC71"` | Green lamp hex color (lit on `working`) |
| `colors.off` | `"#3A3A3A"` | Hex color for any lamp in its off position |

`colors.*` keys are named after the physical lamp they paint, not the
session state that lights it — see
[`lamp-semantics.en.md`](lamp-semantics.en.md) "The 3 lamps" for the full
state→lamp mapping.

There is no settings UI for the colors/timing keys by design — edit the
JSON file directly (or use the settings menu's "Open config…" shortcut).
`mode`, `tray_style`, `scale`, `queue_width` and `language` have dedicated live UI controls (the
settings menu's Mode / Tray Style / Size / Panel width / Language submenus); every other
rendering-related key here (`background_opacity`,
`border_thickness`/`border_color`, `off_style`, ...) applies live via the
settings menu's "Reload config" instead, since those four specifically are
common enough to warrant their own submenus. `window_x`/`window_y`
are the one pair that's neither — the widget manages them itself entirely
via dragging (see "Window position" below).

## Window position

The floating widget remembers where you last dragged it; a click that does not
move it opens the [attention queue](attention-queue.en.md). On drag-end
(mouse-up after a drag), it writes its current `Left`/`Top` back to
`config.json` as `window_x`/`window_y` (same read-modify-write-preserving-
other-keys pattern `mode` uses — see `BeaconConfig.SaveWindowPosition`).
On next launch (or whenever the floating window is (re)shown, e.g. switching
`mode` back to `floating`/`both` from the settings menu), it restores that
exact position instead of re-docking to `dock_corner` — clamped onto the
current primary work area so a saved position from a since-changed display
configuration (an unplugged monitor, a resolution change) never leaves the
widget permanently off-screen.

Before the widget has ever been dragged (fresh install, or `window_x`/
`window_y` absent from `config.json`), it falls back to `dock_corner` with a
comfortable default margin (see the config table above).
