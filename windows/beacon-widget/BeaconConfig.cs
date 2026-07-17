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
    public int DoneBlinkSeconds = 6;    // brief amber blink right when a session enters "bg_done"
    public string Mode = "both";        // floating | tray | both -- which surface(s) render
    public string TrayStyle = "combined"; // combined | separate -- one mini 3-lamp tray icon, or 3 independent full-size single-lamp tray icons. Only relevant when mode is tray or both
    public string WorkingEffect = "solid"; // solid | pulse -- how the green ("working") lamp renders while lit
    public double BackgroundOpacity = 1.0; // housing Border's Background alpha ONLY, clamped 0.0-1.0; the 3 lamp Ellipses always stay fully opaque and Window.Opacity is never touched (see MainWindow.ApplyBackgroundOpacity). 0 = fully transparent backplate (only the border outline + solid lamps visible), 1 = opaque backplate (default, original always-on look)
    public double BorderThickness = 2.0; // housing Border stroke width, DIPs; 0 = no border. Renders even when Transparent, so the lamp cluster keeps a defined outline against any wallpaper
    public string BorderColor = "#33383F"; // housing Border stroke color -- a deep slate frame, more traffic-light-housing-like than a light outline
    public string OffStyle = "tinted";  // neutral | tinted -- neutral: off lamp = colors.off; tinted: off lamp = a darkened version of its own lit color (traffic-light-style unlit lens)
    public bool PinAllDesktops = true;  // pin the floating widget so it follows you across every Windows virtual desktop, instead of only showing on the one it was created on. Best-effort (undocumented Windows COM surface) -- see VirtualDesktopPin.cs; a failure here never blocks or crashes the widget, it just stays on its current desktop like before this key existed. Tray icons are unaffected -- they're already cross-desktop.
    public BeaconColors Colors = new();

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
    ""off_style"": ""neutral | tinted"",
    ""working_effect"": ""solid | pulse"",
    ""toast"": ""red | all | off""
  },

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
  ""stale_minutes"": 15,

  // Minutes with no update before a session's file is deleted.
  ""drop_minutes"": 20,

  // ---- Toast ----

  // Windows toast gating -- read by the hook, not the widget: red = toast
  // only on red/""waiting"", all = toast on every state change, off = never
  // toast.
  ""toast"": ""red""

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
            if (root.TryGetProperty("done_blink_seconds", out v) && v.TryGetInt32(out iv)) cfg.DoneBlinkSeconds = iv;
            if (root.TryGetProperty("mode", out v) && v.ValueKind == JsonValueKind.String) cfg.Mode = v.GetString() ?? cfg.Mode;
            if (root.TryGetProperty("tray_style", out v) && v.ValueKind == JsonValueKind.String) cfg.TrayStyle = v.GetString() ?? cfg.TrayStyle;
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
            if (root.TryGetProperty("border_thickness", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dbt)) cfg.BorderThickness = dbt;
            if (root.TryGetProperty("border_color", out v) && v.ValueKind == JsonValueKind.String) cfg.BorderColor = v.GetString() ?? cfg.BorderColor;
            if (root.TryGetProperty("off_style", out v) && v.ValueKind == JsonValueKind.String) cfg.OffStyle = v.GetString() ?? cfg.OffStyle;
            if (root.TryGetProperty("pin_all_desktops", out v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)) cfg.PinAllDesktops = v.GetBoolean();
            if (root.TryGetProperty("window_x", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dx)) cfg.WindowX = dx;
            if (root.TryGetProperty("window_y", out v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var dy)) cfg.WindowY = dy;

            if (root.TryGetProperty("colors", out var colorsEl) && colorsEl.ValueKind == JsonValueKind.Object)
            {
                if (colorsEl.TryGetProperty("red", out var c) && c.ValueKind == JsonValueKind.String) cfg.Colors.Red = c.GetString()!;
                if (colorsEl.TryGetProperty("amber", out c) && c.ValueKind == JsonValueKind.String) cfg.Colors.Amber = c.GetString()!;
                if (colorsEl.TryGetProperty("green", out c) && c.ValueKind == JsonValueKind.String) cfg.Colors.Green = c.GetString()!;
                if (colorsEl.TryGetProperty("off", out c) && c.ValueKind == JsonValueKind.String) cfg.Colors.Off = c.GetString()!;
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

        // border_thickness: 0 is a valid "no border" -- only guard negative/
        // NaN/Infinity, falling back to the 2.0 default rather than clamping
        // toward 0 (a bad value shouldn't silently look like "no border").
        if (cfg.BorderThickness < 0 || double.IsNaN(cfg.BorderThickness) || double.IsInfinity(cfg.BorderThickness))
            cfg.BorderThickness = 2.0;

        return cfg;
    }

    // Shared read-modify-write plumbing for the small set of keys the
    // widget itself ever writes back (mode, window position): read the
    // existing config.json (or start a fresh object if missing/malformed),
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
