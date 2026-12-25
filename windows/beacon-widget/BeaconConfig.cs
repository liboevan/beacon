using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media;

namespace Beacon;

// Color-based keys: each names the physical lamp it paints, not the session
// state that happens to light it. State<->lamp is a separate mapping (see
// LampReducer.Reduce) -- red always lights on "waiting", amber always lights
// on "bg_done", green always lights on "working", regardless of color.
public sealed class BeaconColors
{
    public string Red = "#E74C3C";   // red lamp   -- lit on "waiting" (needs input)
    public string Amber = "#F39C12"; // amber lamp -- lit on "bg_done" (background completion)
    public string Green = "#2ECC71"; // green lamp -- lit on "working" (running, low-attention default)
    public string Off = "#3A3A3A";   // any lamp in its off position (before off_style tinting, if any)
}

// One entry in the "sources" config list (v2 Phase 1 -- see
// docs/architecture-v2.md "挂件:多源消费者"). Each source is polled over
// HTTP as GET {Url}/sessions with "Authorization: Bearer {Token}" -- see
// HttpSourcePoller.cs. Same-host uses "http://127.0.0.1:<port>"; a remote
// host uses whatever address your own VPN/LAN setup (e.g. Tailscale)
// makes that producer reachable at -- reachability itself is out of
// Beacon's scope.
//
// "Name"/"Enabled" are v2 Phase 2 additions (see docs/architecture-v2.md):
// Name is a short display label for the settings menu's "Sources" submenu
// (falls back to Url if blank/unset -- see MainWindow's source-label
// helper); Enabled (default true) lets the user pause polling a specific
// source -- e.g. the office PC when away -- without deleting its entry.
// A disabled source is skipped BEFORE any HTTP request is made (see
// HttpSourcePoller.FetchOneAsync) -- zero requests, not a fast no-op.
public sealed class SourceConfig
{
    public string Name = "";
    public string Url = "";
    public string Token = "";
    public bool Enabled = true;
}

// All keys optional, defaults cover every field -- a missing or malformed
// config.json must never crash the widget or block it from starting.
public sealed class BeaconConfig
{
    public int PollIntervalMs = 1500;
    public int BlinkIntervalMs = 500;   // on/off toggle period for a "blink" lamp
    public int DebounceMs = 1200;       // minimum-hold before a lamp's effect is allowed to change
    public string DockCorner = "top-right"; // top-right | top-left | bottom-right | bottom-left
    public int StaleMinutes = 15;       // sessions with no update in this long stop counting for any lamp
    public int DropMinutes = 20;        // sessions with no update in this long: delete the file
    // Safety cap for "working" sessions ONLY -- see Staleness.cs. A working
    // session's natural terminator is the hook's Stop event, not a timeout
    // (unlike "waiting"/"bg_done", which ARE awaiting-Evan states and should
    // still clear on the short stale_minutes/drop_minutes above if
    // abandoned, unless verified alive -- see Staleness.cs), so a long real task must not go stale/get its file dropped
    // just because stale_minutes/drop_minutes elapsed with no sub-event. This
    // is instead the sole cutoff (both "stops counting for the lamp" and
    // "delete the file") applied to a "working" record: generous by design,
    // so it only ever catches a truly-dead hook (crashed, no Stop ever
    // fired). 0 = never (a working session's file is never age-dropped).
    public int WorkingMaxMinutes = 720;
    public int DoneBlinkSeconds = 6;    // brief amber blink right when a session enters "bg_done"
    public string Mode = "both";        // floating | tray | both -- which surface(s) render
    public string Language = "auto";     // auto (follow Windows) | zh | en -- see Loc.cs
    public string TrayStyle = "combined"; // combined | separate -- one mini 3-lamp tray icon, or 3 independent full-size single-lamp tray icons. Only relevant when mode is tray or both
    public string WorkingEffect = "solid"; // solid | pulse -- how the green ("working") lamp renders while lit
    public double BackgroundOpacity = 1.0; // housing Border's Background alpha ONLY, clamped 0.0-1.0; the 3 lamp Ellipses always stay fully opaque and Window.Opacity is never touched (see MainWindow.ApplyBackgroundOpacity). 0 = fully transparent backplate (only the border outline + solid lamps visible), 1 = opaque backplate (default, original always-on look)
    public double BorderThickness = 2.0; // housing Border stroke width, DIPs; 0 = no border. Renders even when Transparent, so the lamp cluster keeps a defined outline against any wallpaper
    public string BorderColor = "#33383F"; // housing Border stroke color -- a deep slate frame, more traffic-light-housing-like than a light outline
    public string OffStyle = "tinted";  // neutral | tinted -- neutral: off lamp = colors.off; tinted: off lamp = a darkened version of its own lit color (traffic-light-style unlit lens)
    public bool PinAllDesktops = true;  // pin the floating widget so it follows you across every Windows virtual desktop, instead of only showing on the one it was created on. Best-effort (undocumented Windows COM surface) -- see VirtualDesktopPin.cs; a failure here never blocks or crashes the widget, it just stays on its current desktop like before this key existed. Tray icons are unaffected -- they're already cross-desktop.

    // Floating-widget size multiplier (config key "scale"), clamped
    // MinScale..MaxScale -- see NormalizeScale below and
    // MainWindow.ApplyScale/SizeWindowToHousing. Applied as a LayoutTransform
    // on the housing plus a matching explicit window Width/Height, so every
    // lamp/border/padding DIP scales together with no per-element tuning. The
    // settings menu's Size submenu offers 1/2/5/10 (MainWindow.ScalePresets),
    // but any value in range is honored from a hand-edited config.json.
    // Floating widget ONLY -- tray icon dimensions are chosen by Windows
    // (notification-area icon size), so the tray surface is unaffected by
    // this key, same "floating-only" precedent as working_effect.
    public double Scale = 1.0;

    // Width of the session panel (the attention queue) in DIPs, config key
    // "queue_width". Set from the settings menu's Panel width submenu.
    public double QueueWidth = DefaultQueueWidth;

    public BeaconColors Colors = new();

    // ---- v2 polish lamp effects (see docs/lamp-semantics.md and
    // LampEffectsState.cs) -- all four are widget-only (no hook change),
    // config-toggleable, and default to their "on"/sensible value so an
    // existing config.json (predating these keys) picks up the new
    // behavior unless the user opts out.

    // Green-pulse: a session that stays "working" but whose record `ts`
    // advances between polls (a new event landed without changing the lamp
    // color) briefly pulses the green lamp ~3x, then returns to its steady
    // state. Floating-widget-only (same precedent as working_effect: the
    // tray's mini green lamp always renders flat) -- see
    // LampEffectsState.Update.
    public bool GreenPulseOnUpdate = true;

    // Entry-pulse: a lamp's committed effect transitioning Off -> lit gets
    // one brief pulse for consistency. In practice this is only visually
    // distinct for green (red already blinks and amber already
    // brief-blinks on entry -- see done_blink_seconds) -- see
    // MainWindow.TriggerGreenAckPulse.
    public bool EntryPulse = true;

    // Red-escalation: an urgent (SessionRecord.IsUrgent) session left unattended past this
    // many minutes gets one escalation step (a brighter red -- see
    // BeaconConfig.Brighten), on both the floating widget and the tray.
    // 0 = disabled. Based on the WIDGET's own first-seen-red clock per
    // session, not the record's "ts" -- see LampEffectsState's class
    // comment for why "ts" doesn't reliably mark when the wait began.
    public int RedEscalateMinutes = 5;

    // Idle-heartbeat: when every lamp is off (no sessions, or every source
    // down/disabled), a faint, slow "alive" pulse across all 3 (off-colored)
    // dots shows the widget itself is running, not frozen/crashed --
    // clearly fainter/slower than any real lamp effect so it's never
    // mistaken for activity. Floating-widget-only -- seeded via the tray's
    // signature-diff redraw model, a continuously-animating tray icon would
    // need a redraw loop the tray doesn't otherwise have; see
    // docs/lamp-semantics.md "Idle heartbeat" for that trade-off.
    public bool IdleHeartbeat = true;

    // ---- Widget border health (v2 wrap-up Pass C -- see
    // docs/lamp-semantics.md "Widget border health") ----
    //
    // The housing border (the whole-widget FRAME, not the lamps) is an
    // aggregate reachability channel, orthogonal to the 3 lamps: a down
    // source could otherwise hide a genuinely red/waiting session behind a
    // calm "all lamps off" -- see BorderHealthState.cs and
    // MainWindow.ApplyBorderHealth. Master opt-out below restores the exact
    // pre-existing (plain, always-Healthy-looking) border and heartbeat
    // behavior.

    // Master on/off for the whole feature. false = the border always
    // renders the plain configured look (border_thickness/border_color)
    // regardless of source health, and the idle-heartbeat gate falls back
    // to its pre-existing "all lamps off" trigger, ungated by source
    // health -- i.e. exactly this widget's behavior before this feature
    // existed.
    public bool BorderHealthEnabled = true;

    // Consecutive failed polls required before a source is DECLARED down
    // (debounced -- see BorderHealthState's class comment for the full "no
    // flapping" contract). Recovery is always immediate (a single
    // successful poll clears it), regardless of this value. Clamped to >=1
    // at read time (see BorderHealthState.Update).
    public int BorderHealthDebounceFailures = 3;

    // Border color while >=1 enabled source is down but >=1 is still up
    // (BorderTreatment.Degraded) -- a slow pulse between border_color and
    // this hex. Deliberately a neutral slate-blue, never a red/amber hue,
    // so it can never be mistaken for the red (waiting) or amber (bg_done)
    // lamp -- see docs/lamp-semantics.md "Widget border health".
    public string BorderDegradedColor = "#5B7A99";

    // Border color while EVERY enabled source is down
    // (BorderTreatment.Blackout) -- a faster pulse between a near-black
    // neutral tone and this hex. Deliberately a light neutral grey/silver,
    // never a red/amber hue, for the same reason as border_degraded_color
    // above -- this is an attention state, not a lamp color.
    public string BorderBlackoutColor = "#C9CDD3";

    // v2 Phase 1 (see docs/architecture-v2.md): list of HTTP sources to poll
    // instead of reading the local sessions directory. Empty (the default,
    // and the only option before this key existed) means: local-dir mode,
    // completely unchanged from v1 -- see MainWindow.PollAsync. Non-empty
    // means: poll every source's GET /sessions instead, merge by host+sid
    // (HttpSourcePoller.Merge), and tag the context label by host/source
    // (LampReducer's tagHostSource).
    public List<SourceConfig> Sources = new();

    // Floating widget's last dragged position (screen coordinates), persisted
    // to config.json on drag-end. Null on first run / before the widget has
    // ever been dragged -- in that case MainWindow falls back to docking at
    // dock_corner. Not meant to be hand-edited (though nothing stops you);
    // see MainWindow.PositionWindow() / BeaconConfig.SaveWindowPosition().
    public double? WindowX;
    public double? WindowY;

    // Computes the "tinted" off-lamp color for off_style="tinted": a
    // darkened version of the lamp's own lit hex, scaled toward black to
    // ~40% brightness -- like a real traffic light's unlit colored lens,
    // rather than a neutral grey. Bumped up from an earlier ~28% factor:
    // at 28%, the tinted shade's luminance sat too close to the opaque
    // housing backplate's own dark grey, so an "off" lamp nearly vanished
    // into the housing in opaque mode -- 40% keeps the hue clearly readable
    // while still unmistakably dimmer than the lit color (see also the
    // housing backplate + lamp ring changes in MainWindow.ApplyTransparency/
    // MakeDot). Shared by both the floating widget (MainWindow.SetDot) and
    // the tray icon (TrayIcon's ResolveBrush call sites), so the two
    // surfaces render an identical dark shade for the same lamp.
    // Best-effort: an unparseable hex falls back to returning it unchanged
    // rather than throwing -- same "never crash the widget" contract as
    // every other color path here.
    public static string Darken(string hex, double factor = 0.40)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex)!;
            var r = (byte)Math.Clamp(c.R * factor, 0, 255);
            var g = (byte)Math.Clamp(c.G * factor, 0, 255);
            var b = (byte)Math.Clamp(c.B * factor, 0, 255);
            return $"#{c.A:X2}{r:X2}{g:X2}{b:X2}";
        }
        catch
        {
            return hex;
        }
    }

    // Red-escalation's "brighter" step (see red_escalate_minutes above):
    // the inverse of Darken -- scales a lit lamp color's RGB UP toward
    // white by `factor`, rather than down toward black. Used only for the
    // escalated "on" phase of an already-blinking red lamp (the "off" phase
    // is untouched) -- see MainWindow.SetDot and TrayIcon's red-escalation
    // call sites. Same "never crash the widget over a malformed color"
    // contract as Darken: an unparseable hex is returned unchanged.
    public static string Brighten(string hex, double factor = 0.35)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex)!;
            var r = (byte)Math.Clamp(c.R + (255 - c.R) * factor, 0, 255);
            var g = (byte)Math.Clamp(c.G + (255 - c.G) * factor, 0, 255);
            var b = (byte)Math.Clamp(c.B + (255 - c.B) * factor, 0, 255);
            return $"#{c.A:X2}{r:X2}{g:X2}{b:X2}";
        }
        catch
        {
            return hex;
        }
    }

    // Accepted range for the "scale" key above. 1.0 is the floor by design:
    // the widget is already sized to its own measured content (82x30 DIP --
    // see MainWindow.SizeWindowToHousing), and shrinking below that produces
    // lamps too small to read at a glance, which defeats the whole point of
    // an ambient indicator. 10x is a generous ceiling that still fits a
    // 1080p work area, and bounds the window size a malformed/typo'd value
    // can ever produce.
    internal const double MinScale = 1.0;
    internal const double MaxScale = 10.0;
    internal const double DefaultQueueWidth = 440;

    internal static double NormalizeQueueWidth(double width) =>
        double.IsFinite(width) ? Math.Clamp(width, 260, 800) : DefaultQueueWidth;

    // Normalizes a raw "scale" value to something the renderer can always
    // use: NaN/Infinity fall back to 1.0 (the default -- a nonsense value
    // must never produce a nonsense window size), then the result is clamped
    // to MinScale..MaxScale. Factored out of Load()'s validation block so
    // both the live menu path (MainWindow.SetScale/ApplyScale) and the
    // headless --selftest-scale run exercise the exact same normalization,
    // with no window or Dispatcher involved.
    internal static double NormalizeScale(double scale)
    {
        if (double.IsNaN(scale) || double.IsInfinity(scale)) return 1.0;
        return Math.Clamp(scale, MinScale, MaxScale);
    }

    public static string BeaconRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".beacon");

    public static string SessionsDir => Path.Combine(BeaconRoot, "sessions");
    public static string ConfigPath => Path.Combine(BeaconRoot, "config.json");

    // Full commented JSONC config template, byte-for-byte identical to the
    // repo's beacon.config.example.json (the two must be kept in sync by
    // hand whenever a key is added/changed -- see EnsureConfigFileExists()
    // and MainWindow.OpenConfig(), the only two call sites that write this
    // out). Every key documents its own allowed values and meaning, so a
    // user never has to read docs/config.md to know what a setting does.
    public const string ConfigTemplateJson =
@"// Beacon config template -- every key below is present at its real default,
// with a one-line comment explaining what it does and its allowed values.
// `//` comments and trailing commas are both fine in this file (and in your
// live config.json) -- the widget's loader tolerates them.
//
// Copy this file to %USERPROFILE%\.beacon\config.json and edit. All keys are
// optional -- delete anything you don't want to override and the widget
// falls back to the default shown here. A first-run widget also writes this
// exact template to that path automatically if no config.json exists yet.
{
  // Quick reference for the string-enum keys below -- a real JSON field
  // (not just a comment) so it survives the widget's own read-modify-write
  // rewrites (see BeaconConfig.MutateConfigFile) and stays visible in any
  // JSON viewer even after the `//` comments in this file are stripped by
  // that rewrite. Purely informational -- the loader ignores this key.
  ""_options"": {
    ""mode"": ""floating | tray | both"",
    ""tray_style"": ""combined | separate"",
    ""language"": ""auto | zh | en"",
    ""off_style"": ""neutral | tinted"",
    ""working_effect"": ""solid | pulse"",
    ""toast"": ""red | all | off""
  },

  // ---- Lamp effects (v2 polish -- see docs/lamp-semantics.md) ----

  // Green-pulse: pulse the green lamp ~3x when a session stays ""working""
  // but its record advances (a new event landed without changing the lamp
  // color), then settle back. Floating widget only.
  ""green_pulse_on_update"": true,

  // Entry-pulse: one brief pulse when a lamp first turns on (off -> lit).
  // Mainly visible on green -- red/amber already have their own on-entry
  // blink.
  ""entry_pulse"": true,

  // Minutes a session can wait for a specific answer (permission, question,
  // decision) before its red blink escalates one step (brighter).
  // 0 = disabled.
  ""red_escalate_minutes"": 5,

  // Faint, slow ""alive"" pulse across all 3 dots when every lamp is off, so
  // you can tell the widget itself is running vs frozen/crashed. Floating
  // widget only. Only plays when >=1 enabled source is actually healthy AND
  // no session is active -- see border_health_enabled below: a
  // fully-unreachable widget never gets this reassuring ""all calm"" pulse.
  ""idle_heartbeat"": true,

  // ---- Widget border health (v2 wrap-up Pass C) ----
  //
  // The housing BORDER (the whole-widget frame, not the lamps) is a
  // separate, aggregate reachability channel: healthy = the plain
  // border_color above, degraded = >=1 enabled source down but >=1 still
  // up (a slow neutral-tone pulse), blackout = every enabled source down
  // (a faster neutral-tone pulse, an attention state). Deliberately never
  // reuses the red/amber lamp hues, so it can never be confused with a
  // red (waiting) or amber (bg_done) lamp. In local-dir mode (no `sources`
  // configured) a local sessions-directory read failure is treated as the
  // single implicit source going down.

  // Master on/off for the whole border-health feature. false = the border
  // always shows the plain look above regardless of source health, and
  // idle_heartbeat falls back to its old ""all lamps off"" trigger, ungated
  // by source health -- a full opt-out to the pre-this-feature behavior.
  ""border_health_enabled"": true,

  // Consecutive failed polls required before a source is DECLARED down
  // (debounced, so one blip never flips the border). Recovery is always
  // immediate on the very next successful poll, regardless of this value.
  ""border_health_debounce_failures"": 3,

  // Border color while degraded (>=1 enabled source down, >=1 still up) --
  // pulses between border_color and this hex.
  ""border_degraded_color"": ""#5B7A99"",

  // Border color while every enabled source is down (blackout) -- pulses
  // between a near-black tone and this hex.
  ""border_blackout_color"": ""#C9CDD3"",

  // ---- Display / window ----

  // Housing backplate opacity, 0.0-1.0. 0 = fully transparent (only the
  // border outline + solid lamps visible), 1 = opaque backplate. The 3 lamp
  // dots always stay fully opaque regardless of this value.
  ""background_opacity"": 1.0,

  // Housing border stroke width in DIPs. 0 = no border. Renders even at
  // background_opacity 0, so the lamp cluster keeps a defined outline.
  ""border_thickness"": 2.0,

  // Housing border stroke color (hex).
  ""border_color"": ""#33383F"",

  // Floating-widget size multiplier. The settings menu's Size submenu offers
  // 1, 2, 5 and 10; any value from 1.0 to 10.0 works when set here by hand
  // (e.g. 3.5 -- the Size submenu then lists it as one extra checked
  // ""3.5x (custom)"" entry below the presets, so the submenu always shows
  // exactly one checkmark). Scales the floating widget only -- the tray icon(s) are sized by
  // Windows and are unaffected.
  ""scale"": 1.0,

  // Width of the session panel that opens on a click, 260 to 800. The
  // settings menu's Panel width submenu offers 300, 340, 380 and 440.
  ""queue_width"": 440,

  // First-run dock corner for the floating widget: top-right | top-left |
  // bottom-right | bottom-left. Only used until the widget is dragged for
  // the first time -- after that, window_x/window_y (bottom of this file)
  // take over.
  ""dock_corner"": ""top-right"",

  // Pin the floating widget so it follows you across every Windows virtual
  // desktop, instead of only the one it was created on. Best-effort -- a
  // failure here never blocks startup or crashes the widget.
  ""pin_all_desktops"": true,

  // ---- Lamps / color ----

  // Lamp hex colors, named after the physical lamp they paint (not the
  // session state that lights it): red lights on ""waiting"" (needs input),
  // amber lights on ""bg_done"" (background completion), green lights on
  // ""working"" (running). ""off"" is the flat color for any lamp in its off
  // position when off_style is ""neutral"" (see below).
  ""colors"": {
    ""red"": ""#E74C3C"",
    ""amber"": ""#F39C12"",
    ""green"": ""#2ECC71"",
    ""off"": ""#3A3A3A""
  },

  // Off-lamp look: neutral = flat colors.off for every off lamp, tinted = a
  // darkened version of the lamp's own lit color (traffic-light-style
  // unlit lens).
  ""off_style"": ""tinted"",

  // How the green (""working"") lamp renders while lit, on the floating
  // widget only: solid | pulse (a slow breathing fade). The tray icon's
  // mini-lamp always renders green flat regardless.
  ""working_effect"": ""solid"",

  // ---- Tray ----

  // Which surface(s) render: floating | tray | both. Live-switchable from
  // the settings menu.
  ""mode"": ""both"",

  // Tray icon style, only relevant when mode is tray or both: combined =
  // one mini 3-lamp tray icon, separate = 3 independent full-size
  // single-lamp tray icons. Live-switchable from the settings menu.
  ""tray_style"": ""combined"",

  // Language of the menu, the queue and the lamp guide: auto = follow the
  // Windows display language, zh = Chinese, en = English. Live-switchable
  // from the settings menu.
  ""language"": ""auto"",

  // ---- Timing / lifecycle ----

  // How often (ms) the widget re-scans the sessions directory.
  ""poll_interval_ms"": 1500,

  // On/off toggle period (ms) for a blinking lamp.
  ""blink_interval_ms"": 500,

  // Minimum time (ms) a raw lamp value must hold before it's displayed, so a
  // single noisy sample can't flicker a lamp.
  ""debounce_ms"": 1200,

  // How long (seconds) amber blinks right when a session enters ""bg_done"",
  // before settling to solid (indefinitely, until the session leaves
  // bg_done or goes stale).
  ""done_blink_seconds"": 6,

  // Minutes with no update before a session stops counting toward any lamp.
  // Does NOT apply to a ""working"" session -- see working_max_minutes below,
  // its own separate (and much more generous) cutoff. With beacon-serve, a
  // live session waiting for a specific answer is exempt too.
  ""stale_minutes"": 15,

  // Minutes with no update before a session's file is deleted. Does NOT
  // apply to a ""working"" session -- see working_max_minutes below. With
  // beacon-serve, a live session never leaves the widget.
  ""drop_minutes"": 20,

  // Safety cap for ""working"" sessions ONLY: a working session's natural
  // terminator is the hook's Stop event, not a timeout, so it ignores
  // stale_minutes/drop_minutes above entirely and instead stops counting
  // toward the lamp / gets its file dropped only after THIS many minutes
  // with no update -- generous by design, so a long real task stays green
  // and only a truly-dead hook (crashed, no Stop ever fired) eventually
  // clears. 0 = never (a working session's file is never age-dropped).
  ""working_max_minutes"": 720,

  // ---- Toast ----

  // Windows toast gating -- read by the hook, not the widget: red = toast
  // when a session asks for input, all = also when a turn ends, off = never.
  ""toast"": ""red"",

  // ---- Multi-source (v2 -- see docs/architecture-v2.md) ----

  // List of { ""name"", ""url"", ""token"", ""enabled"" } HTTP sources to poll
  // (GET {url}/sessions, ""Authorization: Bearer <token>""), instead of
  // reading the local sessions directory directly. Empty (default) =
  // local-dir mode, unchanged from v1. Non-empty = poll every ENABLED
  // source concurrently (each with its own short timeout), merge sessions
  // by host+sid across all of them, and tag the context label by
  // host/source. ""name"" is a short label shown in the settings menu's
  // Sources submenu (falls back to the url if omitted). ""enabled"" (default
  // true) lets you pause a source -- e.g. the office PC when away -- from
  // that same submenu without deleting its entry; a disabled source is
  // never polled at all (zero requests). A source that fails/times out
  // this tick contributes zero sessions this tick (never stale data shown
  // as live) without affecting any other source. Example (beacon-serve
  // running on this same machine):
  // ""sources"": [ { ""name"": ""this-pc"", ""url"": ""http://127.0.0.1:7691"", ""token"": ""<paste the token beacon-serve printed>"", ""enabled"": true } ]
  ""sources"": []

  // ---- Window position (auto-managed, not for hand-editing) ----
  //
  // ""window_x"" and ""window_y"": the floating widget's last dragged screen
  // position. The widget writes these itself on drag-end and reads them
  // back on next launch. Unset (as in this template) means ""use
  // dock_corner instead"" (see above). Not meant to be hand-edited, though
  // nothing stops you -- uncomment and set both to hand-pin a starting
  // position:
  // ""window_x"": 100,
  // ""window_y"": 100
}
";

    // Comment/trailing-comma tolerant parse options: config.json (and the
    // shipped beacon.config.example.json / ConfigTemplateJson above) may
    // contain `//` line comments and trailing commas for readability -- both
    // are otherwise rejected by strict JSON. Applied to every JsonDocument
    // parse of a user-facing config file in this class (Load() below); a
    // config.json with neither comments nor trailing commas parses exactly
    // as before, so this is purely additive.
    private static readonly JsonDocumentOptions PermissiveJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // Called once at startup (see MainWindow's constructor), before Load():
    // if no config.json exists yet, writes the full commented template so a
    // first-run user sees every available setting and what it does directly
    // in the file, instead of an absent file that sends them to docs/config.md.
    // Best-effort/never throws -- same "never block startup" contract as
    // Load() itself; a failure here just means the widget runs on in-memory
    // defaults exactly as it did before this method existed.
    public static void EnsureConfigFileExists()
    {
        try
        {
            if (File.Exists(ConfigPath)) return;
            Directory.CreateDirectory(BeaconRoot);
            File.WriteAllText(ConfigPath, ConfigTemplateJson);
        }
        catch
        {
            // best-effort -- never block/crash startup over a template write failure
        }
    }

    public static BeaconConfig Load(string? overridePath = null)
    {
        var cfg = new BeaconConfig();
        var path = overridePath ?? ConfigPath;
        try
        {
            if (!File.Exists(path)) return cfg;
            var raw = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(raw)) return cfg;

            using var doc = JsonDocument.Parse(raw, PermissiveJsonOptions);
            var root = doc.RootElement;

            if (root.TryGetProperty("poll_interval_ms", out var v) && v.TryGetInt32(out var iv)) cfg.PollIntervalMs = iv;
            if (root.TryGetProperty("blink_interval_ms", out v) && v.TryGetInt32(out iv)) cfg.BlinkIntervalMs = iv;
            if (root.TryGetProperty("debounce_ms", out v) && v.TryGetInt32(out iv)) cfg.DebounceMs = iv;
            if (root.TryGetProperty("dock_corner", out v) && v.ValueKind == JsonValueKind.String) cfg.DockCorner = v.GetString() ?? cfg.DockCorner;
            if (root.TryGetProperty("stale_minutes", out v) && v.TryGetInt32(out iv)) cfg.StaleMinutes = iv;
            if (root.TryGetProperty("drop_minutes", out v) && v.TryGetInt32(out iv)) cfg.DropMinutes = iv;
            if (root.TryGetProperty("working_max_minutes", out v) && v.TryGetInt32(out iv)) cfg.WorkingMaxMinutes = iv;
            if (root.TryGetProperty("done_blink_seconds", out v) && v.TryGetInt32(out iv)) cfg.DoneBlinkSeconds = iv;
            if (root.TryGetProperty("mode", out v) && v.ValueKind == JsonValueKind.String) cfg.Mode = v.GetString() ?? cfg.Mode;
            if (root.TryGetProperty("tray_style", out v) && v.ValueKind == JsonValueKind.String) cfg.TrayStyle = v.GetString() ?? cfg.TrayStyle;
            if (root.TryGetProperty("language", out v) && v.ValueKind == JsonValueKind.String) cfg.Language = (v.GetString() ?? cfg.Language).Trim().ToLowerInvariant();
            if (root.TryGetProperty("working_effect", out v) && v.ValueKind == JsonValueKind.String) cfg.WorkingEffect = v.GetString() ?? cfg.WorkingEffect;
            // Legacy read: an existing config.json from before this key was
            // renamed may still have the old "transparent" bool (the wrong
            // whole-window-adjacent flag this key replaces -- see
            // MainWindow's class comment). Map it to the equivalent
            // background_opacity value ONLY as a fallback, so an old file
            // still renders the look the user had -- "background_opacity" is
            // the sole canonical key going forward, and always wins if both
            // are present (checked after, so it can overwrite this).
            if (root.TryGetProperty("transparent", out v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                cfg.BackgroundOpacity = v.GetBoolean() ? 0.0 : 1.0;
            if (root.TryGetProperty("background_opacity", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dbo)) cfg.BackgroundOpacity = dbo;
            if (root.TryGetProperty("scale", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dsc)) cfg.Scale = dsc;
            if (root.TryGetProperty("queue_width", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dqw)) cfg.QueueWidth = dqw;
            if (root.TryGetProperty("border_thickness", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dbt)) cfg.BorderThickness = dbt;
            if (root.TryGetProperty("border_color", out v) && v.ValueKind == JsonValueKind.String) cfg.BorderColor = v.GetString() ?? cfg.BorderColor;
            if (root.TryGetProperty("off_style", out v) && v.ValueKind == JsonValueKind.String) cfg.OffStyle = v.GetString() ?? cfg.OffStyle;
            if (root.TryGetProperty("pin_all_desktops", out v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)) cfg.PinAllDesktops = v.GetBoolean();
            if (root.TryGetProperty("window_x", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dx)) cfg.WindowX = dx;
            if (root.TryGetProperty("window_y", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dy)) cfg.WindowY = dy;
            if (root.TryGetProperty("green_pulse_on_update", out v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)) cfg.GreenPulseOnUpdate = v.GetBoolean();
            if (root.TryGetProperty("entry_pulse", out v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)) cfg.EntryPulse = v.GetBoolean();
            if (root.TryGetProperty("red_escalate_minutes", out v) && v.TryGetInt32(out iv)) cfg.RedEscalateMinutes = iv;
            if (root.TryGetProperty("idle_heartbeat", out v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)) cfg.IdleHeartbeat = v.GetBoolean();
            if (root.TryGetProperty("border_health_enabled", out v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)) cfg.BorderHealthEnabled = v.GetBoolean();
            if (root.TryGetProperty("border_health_debounce_failures", out v) && v.TryGetInt32(out iv)) cfg.BorderHealthDebounceFailures = iv;
            if (root.TryGetProperty("border_degraded_color", out v) && v.ValueKind == JsonValueKind.String) cfg.BorderDegradedColor = v.GetString() ?? cfg.BorderDegradedColor;
            if (root.TryGetProperty("border_blackout_color", out v) && v.ValueKind == JsonValueKind.String) cfg.BorderBlackoutColor = v.GetString() ?? cfg.BorderBlackoutColor;

            if (root.TryGetProperty("colors", out var colorsEl) && colorsEl.ValueKind == JsonValueKind.Object)
            {
                if (colorsEl.TryGetProperty("red", out var c) && c.ValueKind == JsonValueKind.String) cfg.Colors.Red = c.GetString()!;
                if (colorsEl.TryGetProperty("amber", out c) && c.ValueKind == JsonValueKind.String) cfg.Colors.Amber = c.GetString()!;
                if (colorsEl.TryGetProperty("green", out c) && c.ValueKind == JsonValueKind.String) cfg.Colors.Green = c.GetString()!;
                if (colorsEl.TryGetProperty("off", out c) && c.ValueKind == JsonValueKind.String) cfg.Colors.Off = c.GetString()!;
            }

            // "sources": array of { "name": ..., "url": ..., "token": ...,
            // "enabled": ... }. Any entry that isn't an object, or is
            // missing/has a non-string "url"/"token", is skipped rather than
            // aborting the whole parse -- same "never let a malformed key
            // crash the widget" contract as everything else in this loader.
            // A missing/empty "url" makes that entry useless (HttpSourcePoller
            // can't build a request without one), so entries with no url are
            // dropped entirely. "name" defaults to "" (callers fall back to
            // Url for display -- see MainWindow); "enabled" (v2 Phase 2)
            // defaults to true when absent, so an existing config.json
            // written before this key existed still polls every source
            // exactly as it did before.
            if (root.TryGetProperty("sources", out var sourcesEl) && sourcesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in sourcesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? url = null;
                    string token = "";
                    string name = "";
                    var enabled = true;
                    if (item.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String) url = u.GetString();
                    if (item.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String) token = t.GetString() ?? "";
                    if (item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) name = n.GetString() ?? "";
                    if (item.TryGetProperty("enabled", out var e) && (e.ValueKind == JsonValueKind.True || e.ValueKind == JsonValueKind.False)) enabled = e.GetBoolean();
                    if (string.IsNullOrWhiteSpace(url)) continue;
                    cfg.Sources.Add(new SourceConfig { Name = name, Url = url!, Token = token, Enabled = enabled });
                }
            }
        }
        catch
        {
            // malformed config -> fall back to defaults silently, never crash the widget
            return new BeaconConfig();
        }

        // Defensive: an unrecognized value for an enum-like key must never
        // put the widget in an undefined state -- fall back to the default
        // for that key alone, same "never crash / never wedge" contract as
        // the rest of this loader.
        if (cfg.Mode is not ("floating" or "tray" or "both")) cfg.Mode = "both";
        if (cfg.TrayStyle is not ("combined" or "separate")) cfg.TrayStyle = "combined";
        if (cfg.WorkingEffect is not ("solid" or "pulse")) cfg.WorkingEffect = "solid";
        if (cfg.OffStyle is not ("neutral" or "tinted")) cfg.OffStyle = "tinted";

        // background_opacity: clamp to 0.0-1.0 (unlike the old whole-window
        // "opacity" this replaces, 0 is a legitimate, fully-supported value
        // -- a fully transparent backplate with solid lamps on top is
        // exactly the point, not a floor to guard against), and guard
        // NaN/Infinity (malformed JSON numbers can't produce these, but a
        // defensive floor never hurts -- same "never put the widget in an
        // undefined state" contract as the enum-like keys above).
        if (double.IsNaN(cfg.BackgroundOpacity) || double.IsInfinity(cfg.BackgroundOpacity)) cfg.BackgroundOpacity = 1.0;
        cfg.BackgroundOpacity = Math.Clamp(cfg.BackgroundOpacity, 0.0, 1.0);

        // scale: same NaN/Infinity-then-clamp shape as background_opacity
        // above, but with its own range (MinScale..MaxScale) -- see
        // NormalizeScale, which the live menu path reuses so a value coming
        // from the file and a value coming from a menu click can never
        // normalize differently.
        cfg.Scale = NormalizeScale(cfg.Scale);
        cfg.QueueWidth = NormalizeQueueWidth(cfg.QueueWidth);

        // border_thickness: 0 is a valid "no border" -- only guard negative/
        // NaN/Infinity, falling back to the 2.0 default rather than clamping
        // toward 0 (a bad value shouldn't silently look like "no border").
        if (cfg.BorderThickness < 0 || double.IsNaN(cfg.BorderThickness) || double.IsInfinity(cfg.BorderThickness))
            cfg.BorderThickness = 2.0;

        // red_escalate_minutes: 0 means "disabled" by design (see the field's
        // own comment) -- a negative value has no sane meaning here, so it's
        // folded into "disabled" too rather than left to produce a nonsense
        // (always-already-elapsed) threshold.
        if (cfg.RedEscalateMinutes < 0) cfg.RedEscalateMinutes = 0;

        // working_max_minutes: 0 already has a defined meaning ("never" --
        // see the field's own comment), unlike red_escalate_minutes' 0 =
        // disabled; a negative value has no sane meaning for either reading,
        // so (unlike red_escalate_minutes) it falls back to this field's own
        // default rather than being folded into 0's "never" behavior -- a
        // typo'd negative shouldn't silently turn into the most permissive
        // (never-expire) setting.
        if (cfg.WorkingMaxMinutes < 0) cfg.WorkingMaxMinutes = 720;

        // border_health_debounce_failures: must be a positive count of
        // polls -- 0/negative has no sane "consecutive failures" meaning,
        // so it falls back to the field's own default (BorderHealthState
        // also defensively clamps to >=1 at read time, so this is a
        // belt-and-suspenders guard, same pattern as the other int keys
        // above).
        if (cfg.BorderHealthDebounceFailures < 1) cfg.BorderHealthDebounceFailures = 3;

        return cfg;
    }

    // Shared read-modify-write plumbing for the small set of keys the
    // widget itself ever writes back (mode, tray_style, a source's enabled
    // flag, scale, window position): read the existing config.json (or start
    // a fresh object if missing/malformed),
    // apply `mutate`, then write via temp-file-then-rename (atomic on the
    // same volume, same pattern the hook uses for session files -- see
    // SessionStore.cs). Best-effort / never throws: a failed read or write
    // leaves the in-memory change intact for this session but silently
    // does not persist, same "never crash the widget" contract as Load().
    private static void MutateConfigFile(Action<JsonObject> mutate)
    {
        try
        {
            Directory.CreateDirectory(BeaconRoot);

            // Same comment/trailing-comma tolerant parse as Load() above --
            // config.json may well be the fully-commented first-run template
            // at this point (see EnsureConfigFileExists), and a plain
            // JsonNode.Parse(raw) with default (strict) options throws on
            // `//` comments, which this whole method silently swallows via
            // the catch below -- without this, the very first Mode/Tray
            // Style click or window drag after a first-run install would
            // quietly fail to persist. Re-serializing below (JsonObject
            // doesn't retain comments) does drop the template's comments
            // from config.json once this runs -- documented in docs/config.md
            // as the expected trade-off of the first programmatic write.
            JsonNode root;
            if (File.Exists(ConfigPath))
            {
                var raw = File.ReadAllText(ConfigPath);
                root = string.IsNullOrWhiteSpace(raw) ? new JsonObject() : (JsonNode.Parse(raw, documentOptions: PermissiveJsonOptions) ?? new JsonObject());
            }
            else
            {
                root = new JsonObject();
            }
            if (root is not JsonObject obj)
            {
                obj = new JsonObject();
            }
            mutate(obj);

            var tmpPath = ConfigPath + ".tmp";
            File.WriteAllText(tmpPath, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmpPath, ConfigPath, overwrite: true);
        }
        catch
        {
            // best-effort -- never crash the widget over a config write failure
        }
    }

    // Persists just the "mode" key back to config.json, preserving every
    // other key already there (read-modify-write via JsonNode rather than a
    // full rewrite from this typed model, so hand-edited/unrecognized keys
    // in a user's config.json survive a mode switch from the settings
    // menu).
    public static void SaveMode(string mode) =>
        MutateConfigFile(obj => obj["mode"] = mode);

    // Persists just the "tray_style" key back to config.json, same
    // preserve-everything-else contract as SaveMode. Called from the
    // settings menu's Tray Style submenu (Combined / Separate).
    public static void SaveTrayStyle(string trayStyle) =>
        MutateConfigFile(obj => obj["tray_style"] = trayStyle);

    // Same contract as SaveMode, for the Language submenu.
    public static void SaveLanguage(string language) =>
        MutateConfigFile(obj => obj["language"] = language);

    // Persists just the "scale" key back to config.json, same
    // preserve-everything-else contract as SaveMode. Called from the
    // settings menu's Size submenu (1x / 2x / 5x / 10x -- see
    // MainWindow.SetScale), which is why this is one of the few keys the
    // widget writes itself rather than only reading.
    public static void SaveScale(double scale) =>
        MutateConfigFile(obj => obj["scale"] = scale);

    // Same contract as SaveMode, for the Panel width submenu.
    public static void SaveQueueWidth(double width) =>
        MutateConfigFile(obj => obj["queue_width"] = width);

    // Persists one "sources" entry's "enabled" flag back to config.json
    // (v2 Phase 2 -- see docs/architecture-v2.md), same
    // preserve-everything-else read-modify-write contract as SaveMode.
    // Matched by "url" rather than "name": url is the one field
    // HttpSourcePoller actually requires to be non-empty (Load() drops any
    // entry without one), so it's the more reliable join key -- "name" is
    // only a display label and isn't guaranteed unique or even present.
    // A "sources" array that's missing, malformed, or has no entry with a
    // matching url is a silent no-op here (nothing to toggle) -- same
    // "never crash the widget over a config write" contract as the rest of
    // this class; MutateConfigFile's own try/catch is the outermost net.
    public static void SaveSourceEnabled(string url, bool enabled) =>
        MutateConfigFile(obj =>
        {
            if (obj["sources"] is not JsonArray arr) return;
            foreach (var item in arr)
            {
                if (item is not JsonObject srcObj) continue;
                if (!srcObj.TryGetPropertyValue("url", out var u)) continue;
                string? itemUrl;
                try { itemUrl = u?.GetValue<string>(); } catch { continue; }
                if (string.Equals(itemUrl, url, StringComparison.Ordinal))
                {
                    srcObj["enabled"] = enabled;
                }
            }
        });

    // Persists the floating widget's dragged position ("window_x"/"window_y")
    // back to config.json, same preserve-everything-else contract as
    // SaveMode. Called once per drag (on drag-end, see MainWindow), not on
    // every mouse-move tick.
    public static void SaveWindowPosition(double x, double y) =>
        MutateConfigFile(obj =>
        {
            obj["window_x"] = x;
            obj["window_y"] = y;
        });
}
