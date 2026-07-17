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
Tray Style settings-menu items and by remembering the floating widget's
dragged position) next touches the file — `JsonObject` re-serialization
doesn't preserve comments, so the first drag or Mode/Tray Style switch after
a fresh install rewrites `config.json` as plain, comment-free JSON. Values
are preserved exactly; only the explanatory comments are lost at that point.
Delete `config.json` and relaunch (or use "Open config…" after deleting it)
to get the fully commented template back.

| Key | Default | Meaning |
|-----|---------|---------|
| `_options` | *(reference)* | Documentation-only field listing the allowed values for the string-enum keys (`mode`, `tray_style`, `off_style`, `working_effect`, `toast`). Ignored by the loader and **preserved across the widget's config rewrites**, so the choices stay visible in your `config.json` |
| `poll_interval_ms` | `1500` | How often the widget re-scans the sessions dir |
| `blink_interval_ms` | `500` | On/off toggle period for a blinking lamp |
| `debounce_ms` | `1200` | Minimum time a raw lamp value must hold before it's displayed |
| `dock_corner` | `"top-right"` | `top-right` \| `top-left` \| `bottom-right` \| `bottom-left` — first-run default dock position, with a ~36px margin from the screen edge. Only used until the widget is dragged for the first time; after that, `window_x`/`window_y` (below) take over |
| `stale_minutes` | `15` | Minutes with no update before a session stops counting toward any lamp |
| `drop_minutes` | `20` | Minutes with no update before a session's file is deleted |
| `done_blink_seconds` | `6` | How long amber blinks right when a session enters `bg_done`, before settling to solid (indefinitely, until the session leaves `bg_done` or goes stale) |
| `mode` | `"both"` | `floating` \| `tray` \| `both` — which surface(s) render (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Surfaces: floating / tray / both"). Live-switchable from the settings menu |
| `tray_style` | `"combined"` | `combined` \| `separate` — one mini 3-lamp tray icon, or 3 independent full-size single-lamp tray icons (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Tray style: combined / separate"). Only relevant when `mode` is `tray` or `both`. Live-switchable from the settings menu's Tray Style submenu |
| `working_effect` | `"solid"` | `solid` \| `pulse` — how the green lamp renders while lit on the **floating widget** (flat color, or a slow breathing fade); the tray icon's mini-lamp always renders green flat regardless |
| `background_opacity` | `1.0` | Housing `Border` **background alpha only**, clamped `0.0`–`1.0` (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Background opacity"). `0` = fully transparent backplate (only border + solid lamps visible), `1` = opaque backplate. The 3 lamp dots always stay fully opaque regardless of this value. Live-switchable via "Reload config". Replaces the old `transparent` bool and whole-window `opacity` key (both removed — a legacy `transparent: true` in an existing config.json is still read as a fallback, mapped to `background_opacity: 0`) |
| `border_thickness` | `2.0` | Housing `Border` outline thickness in DIPs; `0` = no border. Renders even at `background_opacity: 0` (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Housing border"). Live-switchable via "Reload config" |
| `border_color` | `"#33383F"` | Housing `Border` outline color (hex). Live-switchable via "Reload config" |
| `off_style` | `"tinted"` | `neutral` \| `tinted` — an off lamp as flat `colors.off`, or a darkened version of its own lit color (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Off-lamp style"). Live-switchable via "Reload config" |
| `pin_all_desktops` | `true` | When `true`, the floating widget is pinned so it follows you to every Windows virtual desktop instead of only showing on the one it was created on (see [`lamp-semantics.en.md`](lamp-semantics.en.md) "Pin to all virtual desktops"). Best-effort — never blocks startup and never crashes the widget if it fails. Applied once at startup, not live-switchable via "Reload config" (change it and relaunch) |
| `toast` | `"red"` | `red` \| `all` \| `off` — read by **the hook**, not the widget (see [`event-schema.en.md`](event-schema.en.md) "Toasts (hook side effect)") |
| `window_x` / `window_y` | unset | The floating widget's last dragged screen position. Not meant to be hand-edited — the widget writes these itself on drag-end (see "Window position" below) and reads them back on next launch. Unset (the default, e.g. on a fresh install) means "use `dock_corner` instead" |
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
`mode` has a dedicated live UI control (the settings menu's Mode submenu);
every other rendering-related key here (`background_opacity`,
`border_thickness`/`border_color`, `off_style`, ...) applies live via the
settings menu's "Reload config" instead, since switching `mode` specifically
is common enough to warrant its own submenu. `window_x`/`window_y`
are the one pair that's neither — the widget manages them itself entirely
via dragging (see "Window position" below).

## Window position

The floating widget remembers where you last dragged it. On drag-end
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
</content>
