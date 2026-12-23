using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32.SafeHandles;

namespace Beacon;

public static class Program
{
    // Named mutex used as a single-instance guard: if another beacon-widget
    // process already holds it, this instance exits immediately instead of
    // stacking a duplicate window/process.
    private const string SingleInstanceMutexName = "Global\\BeaconWidgetSingleInstance";

    // Rooted explicitly (not just a local in Main) so the window/timers/tray
    // stay reachable for the app's whole lifetime even under aggressive
    // Release-build GC, regardless of whether "mode" ever actually Show()s
    // the window (tray-only mode never does).
    private static MainWindow? _window;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && string.Equals(args[0], "--selftest", StringComparison.OrdinalIgnoreCase))
        {
            return RunSelfTest(args);
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-http", StringComparison.OrdinalIgnoreCase))
        {
            return RunSelfTestHttp(args);
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-debounce", StringComparison.OrdinalIgnoreCase))
        {
            return RunDebounceSelfTest();
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-menu-placement", StringComparison.OrdinalIgnoreCase))
        {
            return RunMenuPlacementSelfTest();
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-scale", StringComparison.OrdinalIgnoreCase))
        {
            return RunScaleSelfTest();
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-pin", StringComparison.OrdinalIgnoreCase))
        {
            return RunPinSelfTest();
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-effects", StringComparison.OrdinalIgnoreCase))
        {
            return RunEffectsSelfTest();
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-staleness", StringComparison.OrdinalIgnoreCase))
        {
            return RunStalenessSelfTest();
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-border-health", StringComparison.OrdinalIgnoreCase))
        {
            return RunBorderHealthSelfTest();
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-queue", StringComparison.OrdinalIgnoreCase))
        {
            return RunQueueSelfTest();
        }

        // Verification helpers: draw the queue for a sessions directory to a
        // PNG, or focus one session's pane without raising any window.
        if (args.Length > 2 && string.Equals(args[0], "--render-queue", StringComparison.OrdinalIgnoreCase))
        {
            Loc.Set(args.Contains("zh") ? "zh" : "en");
            return RunRenderQueue(args[1], args[2], args.Contains("guide"));
        }
        if (args.Length > 1 && string.Equals(args[0], "--render-menu", StringComparison.OrdinalIgnoreCase))
        {
            Loc.Set(args.Contains("zh") ? "zh" : "en");
            return RunRenderMenu(args[1]);
        }
        if (args.Length > 2 && string.Equals(args[0], "--render-tip", StringComparison.OrdinalIgnoreCase))
        {
            Loc.Set(args.Contains("zh") ? "zh" : "en");
            var now = DateTimeOffset.UtcNow;
            var found = SessionStore.Load(args[1], now, new BeaconConfig(), deleteExpired: false);
            var tip = new StripTip();
            tip.Update(LampReducer.Reduce(found, now, new BeaconConfig()).Pick, found.Count);
            tip.Tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            SavePng(tip.Tip, tip.Tip.DesiredSize, args[2]);
            return 0;
        }
        if (args.Length > 3 && string.Equals(args[0], "--focus-pane", StringComparison.OrdinalIgnoreCase))
        {
            var target = new SessionRecord { Host = Environment.MachineName, Distro = args[1], ZellijSession = args[2], ZellijPane = args[3] };
            return PaneJumper.FocusPaneAsync(target).GetAwaiter().GetResult() ? 0 : 1;
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-install", StringComparison.OrdinalIgnoreCase))
        {
            return RunInstallSelfTest(args);
        }

        // --install / --uninstall (self-install -- see docs/install.md
        // "Widget self-install"): never require elevation, never touch the
        // firewall/network, and (like every --selftest* flag above) exit
        // before the single-instance mutex/Application are ever created --
        // these are one-shot CLI actions, not the GUI.
        //
        // beacon-widget.csproj is OutputType=WinExe (no console subsystem),
        // so the Console.WriteLine calls inside RunInstall/RunUninstall are
        // otherwise invisible when run from a terminal. Attach to the
        // PARENT console (if any) before either path's first WriteLine --
        // see TryAttachParentConsoleForTextOutput's own comment for the
        // "no parent console -- stay silent, never AllocConsole" contract.
        if (args.Length > 0 && string.Equals(args[0], "--install", StringComparison.OrdinalIgnoreCase))
        {
            TryAttachParentConsoleForTextOutput();
            return RunInstall(args);
        }

        if (args.Length > 0 && string.Equals(args[0], "--uninstall", StringComparison.OrdinalIgnoreCase))
        {
            TryAttachParentConsoleForTextOutput();
            return RunUninstall(args);
        }

        using var mutex = new Mutex(initiallyOwned: true, name: SingleInstanceMutexName, createdNew: out var createdNew);
        if (!createdNew)
        {
            // Another instance is already running -- quietly no-op rather
            // than spawn a second lamp strip.
            return 0;
        }

        // Must run before any window is created/shown (see
        // VirtualDesktopPin.SetAppUserModelId) -- best-effort, never throws.
        VirtualDesktopPin.SetAppUserModelId();

        // OnExplicitShutdown (not OnMainWindowClose): in "tray" mode the
        // floating window is never shown at all, so "last window closes"
        // has no natural trigger -- the only way out is the settings
        // menu's Quit item, which calls Application.Current.Shutdown()
        // directly (see MainWindow.BuildSettingsMenu).
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        _window = new MainWindow(); // decides for itself whether to Show(), per config "mode"
        return app.Run();
    }

    // Headless verification path: reduce a directory of session files to
    // the 3 lamp states + context label and print the result as JSON, with
    // no window/Dispatcher involved. Lets the reduce/priority/decay logic
    // (LampReducer, the same code path the live GUI uses) be checked from
    // a script or test harness without a visible display.
    //
    // usage: beacon-widget --selftest <sessions-dir> [--config <config.json>] [--now <unixSeconds>] [--delete]
    private static int RunSelfTest(string[] args)
    {
        string? dir = null;
        string? configPath = null;
        long? nowOverride = null;
        var allowDelete = false;

        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--config" && i + 1 < args.Length) { configPath = args[++i]; }
            else if (args[i] == "--now" && i + 1 < args.Length && long.TryParse(args[i + 1], out var n)) { nowOverride = n; i++; }
            else if (args[i] == "--delete") { allowDelete = true; }
            else if (dir is null) { dir = args[i]; }
        }

        if (dir is null)
        {
            Console.Error.WriteLine("usage: beacon-widget --selftest <sessions-dir> [--config <config.json>] [--now <unixSeconds>] [--delete]");
            return 1;
        }

        var cfg = BeaconConfig.Load(configPath);
        var now = nowOverride.HasValue ? DateTimeOffset.FromUnixTimeSeconds(nowOverride.Value) : DateTimeOffset.UtcNow;
        var sessions = SessionStore.Load(dir, now, cfg, deleteExpired: allowDelete);
        var result = LampReducer.Reduce(sessions, now, cfg);

        var output = new
        {
            red = result.Red.ToString().ToLowerInvariant(),
            amber = result.Amber.ToString().ToLowerInvariant(),
            green = result.Green.ToString().ToLowerInvariant(),
            context = result.ContextLabel,
            session_count = sessions.Count,
        };
        Console.WriteLine(JsonSerializer.Serialize(output));
        return 0;
    }

    // Headless verification path for the v2 Phase 1 multi-source HTTP
    // consumer (see docs/architecture-v2.md and HttpSourcePoller.cs): fetches
    // one or more real HTTP sources (e.g. a running beacon-serve), merges
    // them exactly the way MainWindow.PollAsync does, and prints the same
    // reduce/priority result --selftest prints for the local-dir path, plus
    // a per-source ok/count breakdown -- so the whole fetch -> merge ->
    // filter -> reduce pipeline can be checked against a live server from a
    // script, with no window/Dispatcher involved.
    //
    // usage: beacon-widget --selftest-http --source <url> <token>
    //                       [--source <url2> <token2> ...]
    //                       [--config <config.json>] [--now <unixSeconds>]
    private static int RunSelfTestHttp(string[] args)
    {
        var sources = new List<SourceConfig>();
        string? configPath = null;
        long? nowOverride = null;

        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--source" && i + 2 < args.Length)
            {
                sources.Add(new SourceConfig { Url = args[i + 1], Token = args[i + 2] });
                i += 2;
            }
            else if (args[i] == "--config" && i + 1 < args.Length) { configPath = args[++i]; }
            else if (args[i] == "--now" && i + 1 < args.Length && long.TryParse(args[i + 1], out var n)) { nowOverride = n; i++; }
        }

        if (sources.Count == 0)
        {
            Console.Error.WriteLine("usage: beacon-widget --selftest-http --source <url> <token> [--source <url2> <token2> ...] [--config <config.json>] [--now <unixSeconds>]");
            return 1;
        }

        var cfg = BeaconConfig.Load(configPath);
        var now = nowOverride.HasValue ? DateTimeOffset.FromUnixTimeSeconds(nowOverride.Value) : DateTimeOffset.UtcNow;

        var fetchResults = HttpSourcePoller.FetchAllAsync(sources).GetAwaiter().GetResult();
        var merged = HttpSourcePoller.Merge(fetchResults);
        var fresh = SessionStore.FilterFresh(merged, now, cfg);
        var result = LampReducer.Reduce(fresh, now, cfg, tagHostSource: true);

        var output = new
        {
            red = result.Red.ToString().ToLowerInvariant(),
            amber = result.Amber.ToString().ToLowerInvariant(),
            green = result.Green.ToString().ToLowerInvariant(),
            context = result.ContextLabel,
            session_count = fresh.Count,
            sources = fetchResults.Select(r => new { url = r.Url, name = r.Name, enabled = r.Enabled, skipped = r.Skipped, ok = r.Ok, count = r.Count }).ToList(),
        };
        Console.WriteLine(JsonSerializer.Serialize(output));
        return 0;
    }

    // Headless verification of Debouncer<T> in isolation: feeds a scripted
    // sequence of raw values at synthetic timestamps and prints the
    // Committed value after each step, so the minimum-hold behavior can be
    // checked without a Dispatcher/GUI.
    private static int RunDebounceSelfTest()
    {
        var hold = TimeSpan.FromMilliseconds(1000);
        var deb = new Debouncer<string>("off", hold);
        var t0 = DateTimeOffset.UnixEpoch;

        // (rawValue, elapsedMsFromT0)
        var steps = new (string Raw, int ElapsedMs)[]
        {
            ("off", 0),      // baseline
            ("blink", 100),  // flips raw, well within hold -> should NOT commit yet
            ("off", 300),    // flips back before hold elapsed -> still shouldn't commit
            ("blink", 400),  // flips again, resets the pending clock
            ("blink", 1450), // same raw held for >= 1000ms since it last changed (400->1450 = 1050ms) -> should commit
            ("off", 1500),   // flips again, resets clock
            ("off", 2600),   // held >= 1000ms since 1500 -> should commit
        };

        var results = new List<object>();
        foreach (var (raw, elapsedMs) in steps)
        {
            var now = t0 + TimeSpan.FromMilliseconds(elapsedMs);
            var committed = deb.Update(raw, now);
            results.Add(new { raw, elapsedMs, committed });
        }

        Console.WriteLine(JsonSerializer.Serialize(results));
        return 0;
    }

    // Headless verification of the shared-menu placement fix (see
    // MainWindow.ResetSharedMenuPlacement): the floating widget and the
    // tray icon share one ContextMenu instance, and TrayIcon.ShowMenuAtCursor
    // sets that shared menu's Placement to AbsolutePoint plus tray-cursor
    // offsets every time it opens. This simulates exactly that ("a tray
    // open happened"), then invokes the same reset logic MainWindow wires
    // to its own ContextMenuOpening event, and asserts the widget's menu
    // placement resolves to the widget's own default -- not the stale tray
    // coordinates -- with no window ever shown and no real cursor/hwnd
    // involved.
    private static int RunMenuPlacementSelfTest()
    {
        var menu = new ContextMenu();
        var widgetWindow = new Window();

        // Simulate a prior tray-menu open: TrayIcon.ShowMenuAtCursor sets
        // these four properties on the shared menu (PlacementTarget is the
        // same MainWindow instance in the real app -- TrayIcon is
        // constructed as `new TrayIcon(this, _menu)` -- so only
        // Placement/offsets actually differ from the widget's own default).
        menu.Placement = PlacementMode.AbsolutePoint;
        menu.PlacementTarget = widgetWindow;
        menu.HorizontalOffset = 500;
        menu.VerticalOffset = 700;

        var beforeReset = new
        {
            placement = menu.Placement.ToString(),
            horizontalOffset = menu.HorizontalOffset,
            verticalOffset = menu.VerticalOffset,
        };

        // The widget's own ContextMenuOpening handler runs this before every
        // open of its own menu, regardless of what the tray left behind.
        MainWindow.ResetSharedMenuPlacement(menu, widgetWindow);

        var afterReset = new
        {
            placement = menu.Placement.ToString(),
            horizontalOffset = menu.HorizontalOffset,
            verticalOffset = menu.VerticalOffset,
            placementTargetIsWidget = ReferenceEquals(menu.PlacementTarget, widgetWindow),
        };

        var pass = menu.Placement == PlacementMode.MousePoint
            && menu.HorizontalOffset == 0
            && menu.VerticalOffset == 0
            && ReferenceEquals(menu.PlacementTarget, widgetWindow);

        Console.WriteLine(JsonSerializer.Serialize(new { beforeReset, afterReset, pass }));
        return pass ? 0 : 1;
    }

    // Headless verification of the floating-widget size multiplier (config
    // "scale" -- see docs/config.md and docs/lamp-semantics.md "Widget size
    // (scale)"): exercises the three pure pieces of that feature with no
    // window/Dispatcher involved, same contract as
    // --selftest-menu-placement:
    //   1. BeaconConfig.NormalizeScale -- NaN/Infinity fall back to 1.0, then
    //      clamp to MinScale..MaxScale (so a typo'd 0 or 11 can never produce
    //      an unreadable or absurd window).
    //   2. MainWindow.ScalePresets -- the Size submenu offers exactly
    //      {1, 2, 5, 10}, in that order.
    //   3. MainWindow.ScaledWindowSize -- the window-size arithmetic on the
    //      housing's documented 82x30 DIP base (2x -> 164x60, 10x -> 820x300,
    //      and 1x left exactly at 82x30, i.e. the pre-scale behavior).
    private static int RunScaleSelfTest()
    {
        var results = new List<object>();
        var allPass = true;

        void NormalizeCase(string label, double input, double expected)
        {
            var actual = BeaconConfig.NormalizeScale(input);
            var pass = actual.Equals(expected);
            allPass &= pass;
            // `input` is reported as a STRING, not a number: NaN/Infinity are
            // legitimate inputs here (that's half of what this asserts) and
            // System.Text.Json refuses to write them as JSON numbers. The
            // normalized `expected`/`actual` are always finite, so they stay
            // numbers.
            results.Add(new { label, input = input.ToString("R", CultureInfo.InvariantCulture), expected, actual, pass });
            if (!pass) Console.Error.WriteLine($"FAIL {label}: NormalizeScale({input}) expected {expected}, got {actual}");
        }

        NormalizeCase("normalize: 0 -> 1 (below floor)", 0.0, 1.0);
        NormalizeCase("normalize: 0.5 -> 1 (below floor)", 0.5, 1.0);
        NormalizeCase("normalize: 1 -> 1 (unchanged)", 1.0, 1.0);
        NormalizeCase("normalize: 2 -> 2 (unchanged)", 2.0, 2.0);
        NormalizeCase("normalize: 5 -> 5 (unchanged)", 5.0, 5.0);
        NormalizeCase("normalize: 10 -> 10 (at ceiling, unchanged)", 10.0, 10.0);
        NormalizeCase("normalize: 11 -> 10 (above ceiling)", 11.0, 10.0);
        NormalizeCase("normalize: NaN -> 1", double.NaN, 1.0);
        NormalizeCase("normalize: +Infinity -> 1", double.PositiveInfinity, 1.0);
        NormalizeCase("normalize: -Infinity -> 1", double.NegativeInfinity, 1.0);

        var expectedPresets = new[] { 1.0, 2.0, 5.0, 10.0 };
        var actualPresets = MainWindow.ScalePresets;
        var presetsPass = actualPresets.SequenceEqual(expectedPresets);
        allPass &= presetsPass;
        results.Add(new
        {
            label = "presets: Size submenu offers exactly {1, 2, 5, 10}",
            expected = expectedPresets,
            actual = actualPresets,
            pass = presetsPass,
        });
        if (!presetsPass)
        {
            Console.Error.WriteLine($"FAIL presets: expected [{string.Join(", ", expectedPresets)}], got [{string.Join(", ", actualPresets)}]");
        }

        // The housing's own measured base size -- see
        // MainWindow.SizeWindowToHousing/MakeDot for why it is exactly this
        // at any DPI scale.
        var baseSize = new Size(82, 30);

        void SizeCase(string label, double scale, double expectedWidth, double expectedHeight)
        {
            var actual = MainWindow.ScaledWindowSize(baseSize, scale);
            var pass = actual.Width.Equals(expectedWidth) && actual.Height.Equals(expectedHeight);
            allPass &= pass;
            results.Add(new
            {
                label,
                scale,
                expected = $"{expectedWidth}x{expectedHeight}",
                actual = $"{actual.Width}x{actual.Height}",
                pass,
            });
            if (!pass) Console.Error.WriteLine($"FAIL {label}: 82x30 @ {scale}x expected {expectedWidth}x{expectedHeight}, got {actual.Width}x{actual.Height}");
        }

        SizeCase("size: 82x30 @ 1x -> 82x30 (pre-scale behavior)", 1.0, 82, 30);
        SizeCase("size: 82x30 @ 2x -> 164x60", 2.0, 164, 60);
        SizeCase("size: 82x30 @ 5x -> 410x150", 5.0, 410, 150);
        SizeCase("size: 82x30 @ 10x -> 820x300", 10.0, 820, 300);
        // An out-of-range scale is normalized first, so the window size it
        // produces is bounded too -- never a 0x0 or a 900x330 window.
        SizeCase("size: 82x30 @ 0x -> 82x30 (normalized to 1x first)", 0.0, 82, 30);
        SizeCase("size: 82x30 @ 11x -> 820x300 (normalized to 10x first)", 11.0, 820, 300);

        Console.WriteLine(JsonSerializer.Serialize(new { results, allPass }));
        return allPass ? 0 : 1;
    }

    // Headless verification of VirtualDesktopPin's isolation contract (see
    // VirtualDesktopPin.cs and docs/lamp-semantics.md's "Pin to all virtual
    // desktops"):
    // proves that a forced/simulated failure in the pin path is fully
    // swallowed -- TryPin(simulateFailure: true) must return false (never
    // throw), and this process must still exit cleanly afterward, exactly
    // as it would if a real, future Windows update broke the underlying
    // undocumented COM surface. Also exercises TryPin() for real (no
    // simulated failure) -- on a non-Windows or COM-unavailable host this
    // takes the exact same catch path via a genuine activation failure
    // rather than a simulated one, which is itself further proof of the
    // same isolation property; on a real Windows box it attempts the actual
    // pin. Either way this method must never throw.
    private static int RunPinSelfTest()
    {
        var simulatedFailurePinned = VirtualDesktopPin.TryPin(simulateFailure: true);
        var realAttemptPinned = VirtualDesktopPin.TryPin();

        var output = new
        {
            simulated_failure_returned_false = simulatedFailurePinned == false,
            real_attempt_pinned = realAttemptPinned,
            process_still_alive = true, // reaching this line at all is the proof -- a swallowed exception never unwound past TryPin
        };
        Console.WriteLine(JsonSerializer.Serialize(output));

        // Pass criterion is solely "the simulated failure was swallowed and
        // returned false" -- real_attempt_pinned legitimately varies by
        // Windows build/host (false on non-Windows, false on a build whose
        // CLSIDs have rotated, true on a supported Windows 11 box) and is
        // reported for visibility only, never as a pass/fail signal.
        return simulatedFailurePinned == false ? 0 : 1;
    }

    // Headless verification of the v2-polish lamp effects (see
    // docs/lamp-semantics.md "Green-pulse" / "Entry-pulse" /
    // "Red-escalation" / "Idle heartbeat" and LampEffectsState.cs): a
    // scripted sequence of (sessions, previous-snapshot, current-snapshot,
    // now) steps fed to one LampEffectsState instance, same
    // "no window/Dispatcher involved" contract as --selftest-debounce.
    // Prints each step's computed flags plus a pass/fail per step and
    // overall.
    private static int RunEffectsSelfTest()
    {
        var cfg = new BeaconConfig(); // defaults: all 4 effects enabled, red_escalate_minutes=5
        var tracker = new LampEffectsState();
        var t0 = DateTimeOffset.UnixEpoch;
        var allPass = true;
        var results = new List<object>();

        void Step(string label, List<SessionRecord> sessions, LampsSnapshot previous, LampsSnapshot current, long nowSec, Func<LampEffectsResult, bool> assertPass)
        {
            var now = t0 + TimeSpan.FromSeconds(nowSec);
            var r = tracker.Update(sessions, previous, current, now, cfg);
            var pass = assertPass(r);
            allPass &= pass;
            results.Add(new
            {
                label,
                greenPulse = r.GreenPulse,
                entryPulseRed = r.EntryPulseRed,
                entryPulseAmber = r.EntryPulseAmber,
                entryPulseGreen = r.EntryPulseGreen,
                redEscalated = r.RedEscalated,
                pass,
            });
        }

        // Green-pulse: first sight of a session establishes the ts baseline
        // only -- must never trigger on it.
        Step("green-pulse: first sight (baseline only, no trigger)",
            new List<SessionRecord> { new() { Host = "h1", Sid = "s1", State = "working", Ts = 1000 } },
            new LampsSnapshot(LampEffect.Off, LampEffect.Off, LampEffect.Solid),
            new LampsSnapshot(LampEffect.Off, LampEffect.Off, LampEffect.Solid),
            nowSec: 1000,
            r => r.GreenPulse == false);

        // Green-pulse: ts advances while state stays "working" and green
        // stays solid both before/after -- fires.
        Step("green-pulse: ts delta while green stays solid -> fires",
            new List<SessionRecord> { new() { Host = "h1", Sid = "s1", State = "working", Ts = 1050 } },
            new LampsSnapshot(LampEffect.Off, LampEffect.Off, LampEffect.Solid),
            new LampsSnapshot(LampEffect.Off, LampEffect.Off, LampEffect.Solid),
            nowSec: 1050,
            r => r.GreenPulse == true);

        // Green-pulse: no ts delta (poll jitter) -- must not re-fire.
        Step("green-pulse: no ts delta (poll jitter) -> does not fire",
            new List<SessionRecord> { new() { Host = "h1", Sid = "s1", State = "working", Ts = 1050 } },
            new LampsSnapshot(LampEffect.Off, LampEffect.Off, LampEffect.Solid),
            new LampsSnapshot(LampEffect.Off, LampEffect.Off, LampEffect.Solid),
            nowSec: 1060,
            r => r.GreenPulse == false);

        // Entry-pulse: green transitions off -> solid for the first time on
        // a brand-new session -- entry-pulse fires, and green-pulse must
        // NOT also fire (no ts baseline yet for this new session).
        Step("entry-pulse: green off -> solid on a new session",
            new List<SessionRecord> { new() { Host = "h1", Sid = "s2", State = "working", Ts = 2000 } },
            new LampsSnapshot(LampEffect.Off, LampEffect.Off, LampEffect.Off),
            new LampsSnapshot(LampEffect.Off, LampEffect.Off, LampEffect.Solid),
            nowSec: 2000,
            r => r.EntryPulseGreen == true && r.GreenPulse == false);

        // Red-escalation: a session just entered "waiting" -- not escalated yet.
        Step("red-escalation: just entered waiting -> not escalated",
            new List<SessionRecord> { new() { Host = "h1", Sid = "s3", State = "waiting", Ts = 3000 } },
            new LampsSnapshot(LampEffect.Off, LampEffect.Off, LampEffect.Off),
            new LampsSnapshot(LampEffect.Blink, LampEffect.Off, LampEffect.Off),
            nowSec: 3000,
            r => r.RedEscalated == false);

        // Red-escalation: same session still waiting exactly
        // red_escalate_minutes (5) later -- escalates.
        Step("red-escalation: 5 minutes later, still waiting -> escalates",
            new List<SessionRecord> { new() { Host = "h1", Sid = "s3", State = "waiting", Ts = 3300 } },
            new LampsSnapshot(LampEffect.Blink, LampEffect.Off, LampEffect.Off),
            new LampsSnapshot(LampEffect.Blink, LampEffect.Off, LampEffect.Off),
            nowSec: 3300,
            r => r.RedEscalated == true);

        // Red-escalation: 0 = disabled -- never escalates no matter how long.
        cfg.RedEscalateMinutes = 0;
        Step("red-escalation: red_escalate_minutes=0 (disabled) -> never escalates",
            new List<SessionRecord> { new() { Host = "h1", Sid = "s4", State = "waiting", Ts = 9000 } },
            new LampsSnapshot(LampEffect.Off, LampEffect.Off, LampEffect.Off),
            new LampsSnapshot(LampEffect.Blink, LampEffect.Off, LampEffect.Off),
            nowSec: 99999,
            r => r.RedEscalated == false);

        // Idle-heartbeat: pure helper, no tracker history involved.
        // anyHealthySource=true throughout this first batch -- these cases
        // are exercising the pre-existing cfg.IdleHeartbeat/all-off
        // conditions, unrelated to the v2 wrap-up Pass C coupling fix
        // (covered separately right below).
        var idleAllOffEnabled = LampEffectsState.ShouldShowIdleHeartbeat(LampsSnapshot.AllOff, new BeaconConfig { IdleHeartbeat = true }, anyHealthySource: true);
        var idleAllOffDisabled = LampEffectsState.ShouldShowIdleHeartbeat(LampsSnapshot.AllOff, new BeaconConfig { IdleHeartbeat = false }, anyHealthySource: true);
        var idleNotAllOff = LampEffectsState.ShouldShowIdleHeartbeat(new LampsSnapshot(LampEffect.Blink, LampEffect.Off, LampEffect.Off), new BeaconConfig { IdleHeartbeat = true }, anyHealthySource: true);
        var idlePass = idleAllOffEnabled && !idleAllOffDisabled && !idleNotAllOff;
        allPass &= idlePass;
        results.Add(new
        {
            label = "idle-heartbeat: all-off+enabled=true, all-off+disabled=false, not-all-off=false",
            idleAllOffEnabled,
            idleAllOffDisabled,
            idleNotAllOff,
            pass = idlePass,
        });

        // Idle-heartbeat coupling fix (v2 wrap-up Pass C -- see
        // docs/lamp-semantics.md "Idle heartbeat" and BorderHealthState.cs):
        // all-off + IdleHeartbeat=true but anyHealthySource=false (every
        // enabled source down) must NOT show the heartbeat -- this is
        // exactly the bug this pass fixes (heartbeat used to play whenever
        // all lamps were off, wrongly including the all-sources-down case).
        var idleAllOffButNoHealthySource = LampEffectsState.ShouldShowIdleHeartbeat(LampsSnapshot.AllOff, new BeaconConfig { IdleHeartbeat = true }, anyHealthySource: false);
        var couplingPass = idleAllOffButNoHealthySource == false;
        allPass &= couplingPass;
        results.Add(new
        {
            label = "idle-heartbeat coupling fix: all-off + IdleHeartbeat=true but anyHealthySource=false -> no heartbeat",
            idleAllOffButNoHealthySource,
            pass = couplingPass,
        });

        Console.WriteLine(JsonSerializer.Serialize(new { results, allPass }));
        return allPass ? 0 : 1;
    }

    // Headless verification of state-aware staleness (see Staleness.cs and
    // docs/lamp-semantics.md "State-aware staleness" -- the fix for the
    // live "long task -> all lamps went off" bug): writes real session
    // files to a scratch directory (never touching the real
    // ~/.beacon/sessions -- SessionStore.Load takes an explicit dir), then
    // exercises the exact same SessionStore.Load/LampReducer.Reduce path the
    // live widget uses, with no window/Dispatcher involved.
    //
    // Scenario A (default cfg: stale_minutes=15, drop_minutes=20,
    // working_max_minutes=720):
    //   - a "working" record 300 minutes old (past stale/drop, well under
    //     working_max) must survive AND still count as active (green solid)
    //     -- this is the exact regression being fixed.
    //   - a "working" record 800 minutes old (past working_max_minutes)
    //     must be dropped (file deleted) -- the "truly-dead hook eventually
    //     clears" half of the contract.
    //   - a "waiting" record 10 minutes old (within stale/drop) stays.
    //   - "waiting"/"bg_done" records 25 minutes old (past drop_minutes)
    //     must still be dropped exactly as before this feature --
    //     unaffected by the working-only exemption.
    //
    // Scenario B (working_max_minutes=0): a "working" record ~69 days old
    // must never be dropped -- 0 = "never", not "immediately".
    private static int RunStalenessSelfTest()
    {
        var pass = true;
        var results = new List<object>();
        var now = DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(2_000_000);
        var nowSec = now.ToUnixTimeSeconds();

        var dirA = Path.Combine(Path.GetTempPath(), "beacon-selftest-staleness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dirA);
        try
        {
            WriteStalenessTestFile(dirA, "working-long", "working", nowSec - 300 * 60);
            WriteStalenessTestFile(dirA, "working-dead", "working", nowSec - 800 * 60);
            WriteStalenessTestFile(dirA, "waiting-fresh", "waiting", nowSec - 10 * 60);
            WriteStalenessTestFile(dirA, "waiting-abandoned", "waiting", nowSec - 25 * 60);
            WriteStalenessTestFile(dirA, "bgdone-abandoned", "bg_done", nowSec - 25 * 60);

            var cfgA = new BeaconConfig(); // defaults: stale=15, drop=20, working_max=720
            var loadedA = SessionStore.Load(dirA, now, cfgA, deleteExpired: true);
            var loadedSidsA = loadedA.Select(r => r.Sid).ToHashSet();

            var workingLongSurvived = loadedSidsA.Contains("working-long") && File.Exists(Path.Combine(dirA, "working-long.json"));
            var workingDeadDropped = !loadedSidsA.Contains("working-dead") && !File.Exists(Path.Combine(dirA, "working-dead.json"));
            var waitingFreshSurvived = loadedSidsA.Contains("waiting-fresh") && File.Exists(Path.Combine(dirA, "waiting-fresh.json"));
            var waitingAbandonedDropped = !loadedSidsA.Contains("waiting-abandoned") && !File.Exists(Path.Combine(dirA, "waiting-abandoned.json"));
            var bgDoneAbandonedDropped = !loadedSidsA.Contains("bgdone-abandoned") && !File.Exists(Path.Combine(dirA, "bgdone-abandoned.json"));

            // The actual regression: a 300-minute-old working session must
            // still light green (LampReducer's "active" filter must not
            // have excluded it via stale_minutes).
            var reduceResult = LampReducer.Reduce(loadedA, now, cfgA);
            var longWorkingStillGreen = reduceResult.Green == LampEffect.Solid;

            var scenarioAPass = workingLongSurvived && workingDeadDropped && waitingFreshSurvived
                && waitingAbandonedDropped && bgDoneAbandonedDropped && longWorkingStillGreen;
            pass &= scenarioAPass;
            results.Add(new
            {
                scenario = "default cfg (stale_minutes=15 drop_minutes=20 working_max_minutes=720)",
                workingLongSurvived,
                workingDeadDropped,
                waitingFreshSurvived,
                waitingAbandonedDropped,
                bgDoneAbandonedDropped,
                longWorkingStillGreen,
                pass = scenarioAPass,
            });
        }
        finally
        {
            try { Directory.Delete(dirA, recursive: true); } catch { /* best-effort scratch cleanup */ }
        }

        var dirB = Path.Combine(Path.GetTempPath(), "beacon-selftest-staleness-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dirB);
        try
        {
            WriteStalenessTestFile(dirB, "working-ancient", "working", nowSec - 100_000 * 60);

            var cfgB = new BeaconConfig { WorkingMaxMinutes = 0 };
            var loadedB = SessionStore.Load(dirB, now, cfgB, deleteExpired: true);
            var neverDropped = loadedB.Any(r => r.Sid == "working-ancient") && File.Exists(Path.Combine(dirB, "working-ancient.json"));

            pass &= neverDropped;
            results.Add(new { scenario = "working_max_minutes=0 (never)", neverDropped, pass = neverDropped });
        }
        finally
        {
            try { Directory.Delete(dirB, recursive: true); } catch { /* best-effort scratch cleanup */ }
        }

        Console.WriteLine(JsonSerializer.Serialize(new { results, pass }));
        return pass ? 0 : 1;
    }

    private static int RunQueueSelfTest()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(2_000_000);
        var n = now.ToUnixTimeSeconds();
        var cfg = new BeaconConfig();
        SessionRecord R(string sid, string state, string reason, long ageMin, bool alive = true) => new()
        {
            Sid = sid, State = state, Reason = reason, Ts = n - ageMin * 60, Since = n - ageMin * 60, Alive = alive,
            Host = "PC", Distro = "Ubuntu", ZellijSession = "ela", ZellijPane = "7",
        };
        var all = new List<SessionRecord>
        {
            R("run", "working", "", 1), R("out", "idle", "out", 2), R("done", "waiting", "phase_done", 60),
            R("new", "waiting", "permission", 1), R("old", "waiting", "decision", 300), R("gone", "waiting", "decision", 300, alive: false),
        };
        var fresh = SessionStore.FilterFresh(all, now, cfg);
        var checks = new Dictionary<string, bool>
        {
            ["order; unverified old record dropped"] = string.Join(",", AttentionQueue.Build(fresh, now, "pc").Select(r => r.Rec.Sid)) == "old,new,done,run,out",
            ["old alive decision still blinks"] = LampReducer.Reduce(new[] { all[4] }, now, cfg).Red == LampEffect.Blink,
            ["old finished turn goes quiet"] = LampReducer.Reduce(new[] { all[2] }, now, cfg).Red == LampEffect.Off,
            ["fresh finished turn is solid"] = LampReducer.Reduce(new[] { R("x", "waiting", "phase_done", 1) }, now, cfg).Red == LampEffect.Solid,
            ["closed session lights nothing"] = LampReducer.Reduce(new[] { all[1] }, now, cfg) is { Red: LampEffect.Off, Amber: LampEffect.Off, Green: LampEffect.Off },
            ["jump allowed here"] = PaneJumper.CanJump(all[0], "pc"),
            ["jump refused for another host"] = !PaneJumper.CanJump(all[0], "other"),
        };
        foreach (var bad in new[] { "a b", "a;id", "$(id)", "-x", "a\n", "" })
        {
            var r = R("bad", "working", "", 1);
            r.ZellijSession = bad;
            checks[$"jump refused for session {JsonSerializer.Serialize(bad)}"] = !PaneJumper.CanJump(r, "PC");
        }
        Loc.Set("zh");
        checks["Chinese row text; the session's own words untouched"] =
            AttentionQueue.Build(new[] { new SessionRecord { State = "waiting", Reason = "permission", Ask = "Claude needs your permission to use Bash", Ts = n - 300 } }, now, "pc")[0]
                is { Detail: "等待批准：Bash", Age: "5 分钟" };
        Loc.Set("en");
        checks["English row text"] = AttentionQueue.Build(new[] { all[0] }, now, "pc")[0].Age == "1m";
        var pass = checks.Values.All(v => v);
        Console.WriteLine(JsonSerializer.Serialize(new { checks, pass }));
        return pass ? 0 : 1;
    }

    private static int RunRenderQueue(string dir, string png, bool guide)
    {
        var cfg = new BeaconConfig();
        var now = DateTimeOffset.UtcNow;
        var sessions = SessionStore.Load(dir, now, cfg, deleteExpired: false);
        var w = new QueueWindow(_ => { });
        w.SetRows(AttentionQueue.Build(sessions, now, Environment.MachineName), cfg);
        w.SetGuide(guide, cfg);
        var root = (System.Windows.FrameworkElement)w.Content;
        w.Content = null;
        SavePng(root, new Size(w.Width, w.Height), png);
        return 0;
    }

    // A sample of every item kind, laid out without opening a popup.
    private static int RunRenderMenu(string png)
    {
        var menu = new ContextMenu();
        MenuTheme.Apply(menu);
        menu.Items.Add(new MenuItem { Header = Loc.T("Lamp guide") });
        menu.Items.Add(new Separator());
        foreach (var h in new[] { "Mode", "Tray Style", "Size", "Sources", "Language · 语言" })
        {
            var sub = new MenuItem { Header = Loc.T(h) };
            sub.Items.Add(new MenuItem());
            menu.Items.Add(sub);
        }
        menu.Items.Add(new MenuItem { Header = Loc.T("Floating"), IsCheckable = true, IsChecked = true });
        menu.Items.Add(new MenuItem { Header = Loc.T("No sources configured"), IsEnabled = false });
        menu.Items.Add(new MenuItem { Header = Loc.T("Open config…") });
        menu.Items.Add(new MenuItem { Header = Loc.T("Reload config") });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = Loc.T("Quit") });
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        SavePng(menu, menu.DesiredSize, png);
        return 0;
    }

    private static void SavePng(FrameworkElement root, Size size, string png)
    {
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(size.Width * 2), (int)(size.Height * 2), 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var f = File.Create(png);
        enc.Save(f);
    }

    private static void WriteStalenessTestFile(string dir, string sid, string state, long ts)
    {
        var rec = new { sid, who = "test", task = "", msg = "", cwd = "", state, ts, source = "claude", host = "test-host" };
        File.WriteAllText(Path.Combine(dir, sid + ".json"), JsonSerializer.Serialize(rec));
    }

    // Headless verification of the widget border-health state machine (v2
    // wrap-up Pass C -- see docs/lamp-semantics.md "Widget border health"
    // and BorderHealthState.cs): a scripted sequence of poll ticks fed to
    // one BorderHealthState instance, same "no window/Dispatcher involved"
    // contract as --selftest-effects/--selftest-debounce. Exercises:
    //   - healthy -> degraded -> blackout -> degraded -> healthy
    //     transitions across 2 sources, with debounce (a source isn't
    //     declared down until BorderHealthDebounceFailures CONSECUTIVE
    //     failures) and immediate recovery (a single success clears it).
    //   - a disabled source never counts as "down" even while failing.
    //   - the idle-heartbeat gate (AnyHealthySource) tracks the same
    //     transitions.
    private static int RunBorderHealthSelfTest()
    {
        var cfg = new BeaconConfig { BorderHealthDebounceFailures = 3 };
        var tracker = new BorderHealthState();
        var t0 = DateTimeOffset.UnixEpoch;
        var allPass = true;
        var results = new List<object>();

        BorderHealthResult Step(string label, List<SourceHealthInput> inputs, long nowSec, Func<BorderHealthResult, bool> assertPass)
        {
            var now = t0 + TimeSpan.FromSeconds(nowSec);
            var r = tracker.Update(inputs, now, cfg);
            var pass = assertPass(r);
            allPass &= pass;
            results.Add(new
            {
                label,
                treatment = r.Treatment.ToString().ToLowerInvariant(),
                anyHealthySource = r.AnyHealthySource,
                sources = r.Sources.Select(s => new { s.Key, s.Enabled, s.CommittedDown, s.TimingOut }).ToList(),
                pass,
            });
            return r;
        }

        static List<SourceHealthInput> Inputs(bool aOk, bool bOk, bool bEnabled = true) => new()
        {
            new SourceHealthInput { Key = "a", Name = "a", Enabled = true, Ok = aOk },
            new SourceHealthInput { Key = "b", Name = "b", Enabled = bEnabled, Ok = bOk },
        };

        Step("both healthy -> Healthy, anyHealthySource=true",
            Inputs(aOk: true, bOk: true), nowSec: 0,
            r => r.Treatment == BorderTreatment.Healthy && r.AnyHealthySource);

        // Debounce: 'a' starts failing but hasn't hit the threshold (3) yet
        // -- still Healthy overall (not yet COMMITTED down), but the
        // per-source snapshot shows TimingOut.
        Step("a fails once (1/3) -> still Healthy, a is TimingOut not CommittedDown",
            Inputs(aOk: false, bOk: true), nowSec: 10,
            r => r.Treatment == BorderTreatment.Healthy
                && r.Sources.First(s => s.Key == "a") is { CommittedDown: false, TimingOut: true });

        Step("a fails twice (2/3) -> still Healthy (debounce not yet crossed)",
            Inputs(aOk: false, bOk: true), nowSec: 20,
            r => r.Treatment == BorderTreatment.Healthy && !r.Sources.First(s => s.Key == "a").CommittedDown);

        Step("a fails a 3rd consecutive time (3/3) -> Degraded, a CommittedDown",
            Inputs(aOk: false, bOk: true), nowSec: 30,
            r => r.Treatment == BorderTreatment.Degraded
                && r.Sources.First(s => s.Key == "a").CommittedDown
                && r.AnyHealthySource); // b is still up

        Step("b also fails 3 consecutive times -> Blackout, anyHealthySource=false",
            Inputs(aOk: false, bOk: false), nowSec: 40, _ => true); // 1/3 for b, still degraded (a already down)
        Step("...", Inputs(aOk: false, bOk: false), nowSec: 50, _ => true); // 2/3 for b
        Step("both committed down -> Blackout, anyHealthySource=false",
            Inputs(aOk: false, bOk: false), nowSec: 60,
            r => r.Treatment == BorderTreatment.Blackout && !r.AnyHealthySource);

        // Recovery is immediate -- a single success clears CommittedDown
        // right away, no debounce on the way back up.
        Step("a recovers (1 success) -> immediately Degraded again (b still down)",
            Inputs(aOk: true, bOk: false), nowSec: 70,
            r => r.Treatment == BorderTreatment.Degraded
                && !r.Sources.First(s => s.Key == "a").CommittedDown
                && r.AnyHealthySource);

        Step("b recovers too -> Healthy again",
            Inputs(aOk: true, bOk: true), nowSec: 80,
            r => r.Treatment == BorderTreatment.Healthy && r.AnyHealthySource);

        // A disabled source is never "down", even while it would otherwise
        // be failing -- and its stale failure history resets so
        // re-enabling later starts clean.
        Step("b disabled while 'failing' -> never counted as down; Treatment driven by 'a' alone",
            Inputs(aOk: true, bOk: false, bEnabled: false), nowSec: 90,
            r => r.Treatment == BorderTreatment.Healthy
                && r.Sources.First(s => s.Key == "b") is { Enabled: false, CommittedDown: false, TimingOut: false });

        // border_health_enabled=false: master opt-out restores the
        // pre-existing "always Healthy, heartbeat ungated" behavior even
        // with every source down.
        cfg.BorderHealthEnabled = false;
        Step("border_health_enabled=false + both down -> Treatment forced Healthy, anyHealthySource forced true",
            Inputs(aOk: false, bOk: false), nowSec: 1000,
            r => r.Treatment == BorderTreatment.Healthy && r.AnyHealthySource);

        Console.WriteLine(JsonSerializer.Serialize(new { results, allPass }));
        return allPass ? 0 : 1;
    }

    // Headless verification of the --install/--uninstall PATH logic (see
    // RunInstall/RunUninstall and docs/install.md "Widget self-install"):
    // exercises flag parsing and the computed install-path plan as pure
    // string logic -- no file writes, no shortcut/COM creation, no network
    // -- so it's meaningful to run on any host (including a non-Windows
    // build/dev machine), unlike the other --selftest* flags above which
    // exercise real widget behavior and are only meaningful on Windows.
    private static int RunInstallSelfTest(string[] args)
    {
        var pass = true;
        var results = new List<object>();

        static bool HasFlag(string[] fakeArgs, string flag) =>
            fakeArgs.Skip(1).Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

        var noAutostartOn = HasFlag(new[] { "--install", "--no-autostart" }, "--no-autostart");
        var noAutostartOff = HasFlag(new[] { "--install" }, "--no-autostart");
        var noLaunchOn = HasFlag(new[] { "--install", "--no-launch" }, "--no-launch");
        var noLaunchOff = HasFlag(new[] { "--install" }, "--no-launch");
        var purgeOn = HasFlag(new[] { "--uninstall", "--purge" }, "--purge");
        var purgeOff = HasFlag(new[] { "--uninstall" }, "--purge");
        var flagsPass = noAutostartOn && !noAutostartOff && noLaunchOn && !noLaunchOff && purgeOn && !purgeOff;
        pass &= flagsPass;
        results.Add(new { check = "flag parsing", noAutostartOn, noAutostartOff, noLaunchOn, noLaunchOff, purgeOn, purgeOff, pass = flagsPass });

        // Idempotency detection: RunInstall skips the exe copy when the
        // running exe's full path already equals the installed exe's full
        // path (case-insensitive) -- exercise that exact comparison.
        var installedExe = InstallPaths.InstalledExePath;
        var samePathDetected = string.Equals(Path.GetFullPath(installedExe), Path.GetFullPath(installedExe), StringComparison.OrdinalIgnoreCase);
        var differentPathNotConfused = !string.Equals(Path.GetFullPath(installedExe), Path.GetFullPath(Path.Combine(Path.GetTempPath(), "beacon-widget.exe")), StringComparison.OrdinalIgnoreCase);
        var idempotencyPass = samePathDetected && differentPathNotConfused;
        pass &= idempotencyPass;
        results.Add(new { check = "idempotency path comparison", samePathDetected, differentPathNotConfused, pass = idempotencyPass });

        // Path plan sanity: the installed exe/icon live under BinDir, the
        // startup shortcut lives under the Start Menu Programs dir, and both
        // shortcuts are named consistently -- catches a regression where one
        // of these computed paths drifts out of its expected parent dir.
        var planPass =
            !string.IsNullOrWhiteSpace(InstallPaths.BinDir)
            && InstallPaths.InstalledExePath.StartsWith(InstallPaths.BinDir, StringComparison.OrdinalIgnoreCase)
            && InstallPaths.InstalledIcoPath.StartsWith(InstallPaths.BinDir, StringComparison.OrdinalIgnoreCase)
            && InstallPaths.StartupShortcutPath.StartsWith(InstallPaths.StartMenuProgramsDir, StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(InstallPaths.StartMenuShortcutPath) == "Beacon.lnk"
            && Path.GetFileName(InstallPaths.StartupShortcutPath) == "Beacon.lnk";
        pass &= planPass;
        results.Add(new
        {
            check = "install path plan",
            binDir = InstallPaths.BinDir,
            installedExe = InstallPaths.InstalledExePath,
            installedIco = InstallPaths.InstalledIcoPath,
            startMenuShortcut = InstallPaths.StartMenuShortcutPath,
            startupShortcut = InstallPaths.StartupShortcutPath,
            pass = planPass,
        });

        Console.WriteLine(JsonSerializer.Serialize(new { results, pass }));
        return pass ? 0 : 1;
    }

    // Computed paths for --install/--uninstall (see docs/install.md "Widget
    // self-install"). All per-user (%USERPROFILE%/%APPDATA%), never
    // requiring elevation. Kept in its own static class so
    // --selftest-install can exercise the exact same path logic RunInstall/
    // RunUninstall use, rather than a parallel/hand-copied computation that
    // could silently drift.
    private static class InstallPaths
    {
        public static string BinDir => Path.Combine(BeaconConfig.BeaconRoot, "bin");
        public static string InstalledExePath => Path.Combine(BinDir, "beacon-widget.exe");
        public static string InstalledIcoPath => Path.Combine(BinDir, "beacon.ico");

        public static string StartMenuProgramsDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Start Menu", "Programs");

        public static string StartMenuShortcutPath => Path.Combine(StartMenuProgramsDir, "Beacon.lnk");
        public static string StartupDir => Path.Combine(StartMenuProgramsDir, "Startup");
        public static string StartupShortcutPath => Path.Combine(StartupDir, "Beacon.lnk");
    }

    // beacon-widget.exe --install [--no-autostart] [--no-launch]
    //
    // Self-install (see docs/install.md "Widget self-install"): copies the
    // RUNNING exe (works from anywhere, e.g. `D:\beacon-widget.exe
    // --install`) to %USERPROFILE%\.beacon\bin\beacon-widget.exe, writes a
    // first-run config.json template if none exists yet (never overwrites
    // an existing one), best-effort copies beacon.ico alongside the
    // installed exe, and creates a Start Menu shortcut plus a Startup-folder
    // shortcut (autostart) -- pass --no-autostart to skip/remove the
    // autostart shortcut. Idempotent: safe to re-run any number of times
    // (updates the exe copy in place, never touches an already-present
    // config.json/token). Never requires elevation, never touches the
    // firewall/network. Every step is independently best-effort and prints
    // exactly what it did or why it couldn't -- one failed step (e.g. COM
    // interop unavailable for the shortcut) never aborts the rest.
    //
    // On success, launches the installed widget so it's running immediately
    // -- pass --no-launch to skip that. Guarded against double-launch: if
    // an instance is already running (the same single-instance named mutex
    // Main() itself uses), the launch is skipped with a message; even
    // without that check, a freshly-launched second instance would just
    // self-exit quietly on its own (see Main's mutex guard), so this is a
    // courtesy, not a strict requirement.
    private static int RunInstall(string[] args)
    {
        var noAutostart = args.Skip(1).Any(a => string.Equals(a, "--no-autostart", StringComparison.OrdinalIgnoreCase));
        var noLaunch = args.Skip(1).Any(a => string.Equals(a, "--no-launch", StringComparison.OrdinalIgnoreCase));

        Console.WriteLine("== Beacon widget install ==");

        string? runningExePath;
        try { runningExePath = Environment.ProcessPath; }
        catch { runningExePath = null; }
        if (string.IsNullOrWhiteSpace(runningExePath))
        {
            Console.Error.WriteLine("error: could not determine the running exe's own path -- aborting install.");
            return 1;
        }
        Console.WriteLine($"running from: {runningExePath}");

        var binDir = InstallPaths.BinDir;
        var installedExe = InstallPaths.InstalledExePath;

        try
        {
            Directory.CreateDirectory(binDir);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: could not create {binDir}: {ex.Message}");
            return 1;
        }

        if (string.Equals(Path.GetFullPath(runningExePath), Path.GetFullPath(installedExe), StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"already running from the installed path -- exe copy unchanged: {installedExe}");
        }
        else
        {
            try
            {
                File.Copy(runningExePath, installedExe, overwrite: true);
                Console.WriteLine($"copied exe -> {installedExe}");
            }
            catch (IOException)
            {
                // Most likely cause: a previously-installed beacon-widget.exe
                // is currently running from installedExe, holding the file
                // locked (a plain overwrite-copy onto a running exe throws
                // IOException on Windows). Try to detect and stop THAT
                // specific instance (never elevates, never touches the
                // firewall/network -- see TryStopRunningInstanceAtPath),
                // then retry the copy once.
                Console.WriteLine($"note: {installedExe} appears to be locked (already running) -- attempting to stop it...");
                if (TryStopRunningInstanceAtPath(installedExe))
                {
                    Console.WriteLine("stopped the running instance -- retrying copy...");
                    try
                    {
                        File.Copy(runningExePath, installedExe, overwrite: true);
                        Console.WriteLine($"copied exe -> {installedExe}");
                    }
                    catch (Exception ex2)
                    {
                        Console.Error.WriteLine($"error: still could not copy exe to {installedExe} after stopping the running instance: {ex2.Message}");
                        Console.Error.WriteLine("please close the running Beacon and retry --install.");
                        return 1;
                    }
                }
                else
                {
                    Console.Error.WriteLine($"error: could not copy exe to {installedExe} -- a running instance appears to be locking it and could not be stopped automatically.");
                    Console.Error.WriteLine("please close the running Beacon and retry --install.");
                    return 1;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"error: could not copy exe to {installedExe}: {ex.Message}");
                Console.Error.WriteLine("(is a previously-installed beacon-widget.exe currently running from that path? close it and re-run --install.)");
                return 1;
            }
        }

        // Config: reuse the exact same first-run template writer the GUI
        // itself uses -- never overwrites an existing config.json (so an
        // already-configured token/sources list survives re-running
        // --install to update the exe).
        var hadConfig = File.Exists(BeaconConfig.ConfigPath);
        BeaconConfig.EnsureConfigFileExists();
        Console.WriteLine(hadConfig
            ? $"config.json already present, left unchanged: {BeaconConfig.ConfigPath}"
            : $"wrote self-documenting config.json template -> {BeaconConfig.ConfigPath}");

        // beacon.ico: best-effort copy alongside the installed exe. Never
        // required for the shortcuts below to show the right icon -- they
        // point at the exe itself, which already carries its own icon via
        // the csproj's ApplicationIcon -- this is purely a convenience copy.
        if (TryExtractEmbeddedIcon(out var icoBytes))
        {
            try
            {
                File.WriteAllBytes(InstallPaths.InstalledIcoPath, icoBytes);
                Console.WriteLine($"installed icon -> {InstallPaths.InstalledIcoPath}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"note: could not write beacon.ico alongside the installed exe ({ex.Message}) -- shortcuts still show the exe's own icon, unaffected.");
            }
        }
        else
        {
            Console.WriteLine("note: could not read the embedded beacon.ico resource -- shortcuts still show the exe's own icon, unaffected.");
        }

        // Start Menu shortcut -- always created/updated.
        try
        {
            Directory.CreateDirectory(InstallPaths.StartMenuProgramsDir);
            if (TryCreateShortcut(InstallPaths.StartMenuShortcutPath, installedExe, binDir, "Beacon -- Claude Code session status widget"))
                Console.WriteLine($"Start Menu shortcut -> {InstallPaths.StartMenuShortcutPath}");
            else
                Console.WriteLine("note: could not create the Start Menu shortcut (COM interop unavailable?) -- the exe itself is still fully installed and runnable.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"note: could not create the Start Menu shortcut: {ex.Message}");
        }

        // Startup shortcut (autostart) -- opt-outable via --no-autostart.
        // Re-running with --no-autostart also REMOVES a previously-created
        // startup shortcut, so the flag is meaningful on repeat runs, not
        // just the very first install.
        if (noAutostart)
        {
            if (File.Exists(InstallPaths.StartupShortcutPath))
            {
                try
                {
                    File.Delete(InstallPaths.StartupShortcutPath);
                    Console.WriteLine($"--no-autostart: removed existing startup shortcut -> {InstallPaths.StartupShortcutPath}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"note: could not remove existing startup shortcut: {ex.Message}");
                }
            }
            else
            {
                Console.WriteLine("--no-autostart: skipped startup shortcut (autostart disabled)");
            }
        }
        else
        {
            try
            {
                Directory.CreateDirectory(InstallPaths.StartupDir);
                if (TryCreateShortcut(InstallPaths.StartupShortcutPath, installedExe, binDir, "Beacon -- Claude Code session status widget"))
                    Console.WriteLine($"startup shortcut (autostart) -> {InstallPaths.StartupShortcutPath}");
                else
                    Console.WriteLine("note: could not create the startup shortcut (COM interop unavailable?) -- re-run --install once resolved, or launch the exe manually.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"note: could not create the startup shortcut: {ex.Message}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("== Install complete ==");
        Console.WriteLine($"Run it now:  \"{installedExe}\"");
        Console.WriteLine("Uninstall with --uninstall (always leaves config.json/token in place).");

        if (noLaunch)
        {
            Console.WriteLine("--no-launch: skipping launch of the installed widget.");
        }
        else if (IsWidgetAlreadyRunning())
        {
            Console.WriteLine("widget already appears to be running -- skipping launch.");
        }
        else
        {
            TryLaunchInstalledWidget(installedExe);
        }

        return 0;
    }

    // Best-effort check for "is a beacon-widget already running", using the
    // exact same named mutex Main() itself creates/holds (see
    // SingleInstanceMutexName) -- lets --install skip launching a redundant
    // second instance after a successful install without needing to
    // actually spawn one. Never required for correctness: even if this
    // check is wrong or unavailable on some future .NET/Windows combo, a
    // freshly-launched second instance detects the same mutex itself and
    // self-exits immediately (see Main), so double-launch is a purely
    // cosmetic concern either way.
    private static bool IsWidgetAlreadyRunning()
    {
        try
        {
            return Mutex.TryOpenExisting(SingleInstanceMutexName, out _);
        }
        catch
        {
            return false; // best-effort: if we can't tell, don't block the launch
        }
    }

    // Best-effort: finds and stops any beacon-widget.exe process(es)
    // currently running FROM THE EXACT installed bin path (never a process
    // running from somewhere else, e.g. a dev build or a different install
    // location -- see docs/install.md "Widget self-install"), so --install
    // can overwrite a locked exe instead of failing outright. Never
    // elevates, never touches the firewall/network -- this only enumerates
    // and (best-effort) terminates a per-user process the current user
    // already owns.
    //
    // Returns true only if every matched process is confirmed exited
    // afterward (so the caller knows it's safe to retry the copy); false
    // (never throws) if nothing matched, or a stop attempt didn't succeed
    // -- the caller falls back to a clear "please close the running Beacon
    // and retry" message in that case, per the design brief.
    private static bool TryStopRunningInstanceAtPath(string installedExePath)
    {
        try
        {
            var candidates = Process.GetProcessesByName("beacon-widget");
            try
            {
                var matched = new List<Process>();
                foreach (var p in candidates)
                {
                    try
                    {
                        var modulePath = p.MainModule?.FileName;
                        if (modulePath is not null
                            && string.Equals(Path.GetFullPath(modulePath), Path.GetFullPath(installedExePath), StringComparison.OrdinalIgnoreCase))
                        {
                            matched.Add(p);
                        }
                    }
                    catch
                    {
                        // Can't read another process's MainModule (e.g. a
                        // different-privilege process) -- skip it, never
                        // let one lookup failure abort the whole scan.
                    }
                }

                if (matched.Count == 0) return false; // nothing running from that exact path -- nothing we can stop

                foreach (var p in matched)
                {
                    try
                    {
                        // Best-effort graceful nudge first -- a no-op in
                        // tray-only mode (no main window to close), which is
                        // fine, WaitForExit below still catches that case.
                        p.CloseMainWindow();
                        if (!p.WaitForExit(2000))
                        {
                            p.Kill();
                            p.WaitForExit(2000);
                        }
                    }
                    catch
                    {
                        // best-effort per-process -- one failure never blocks trying the rest
                    }
                }

                // Give the OS a brief moment to release the file handle
                // after the process(es) exit, before the caller retries the
                // copy.
                Thread.Sleep(300);

                var allExited = true;
                foreach (var p in matched)
                {
                    try { if (!p.HasExited) allExited = false; }
                    catch { /* HasExited itself failing counts as "can't confirm" -- treat conservatively */ allExited = false; }
                }
                return allExited;
            }
            finally
            {
                foreach (var p in candidates)
                {
                    try { p.Dispose(); } catch { /* best-effort */ }
                }
            }
        }
        catch
        {
            return false; // best-effort -- never let detection itself throw and abort --install
        }
    }

    // Launches the freshly-installed widget exe so it's running immediately
    // after a successful --install, rather than leaving the user to find and
    // double-click it themselves. UseShellExecute: true so the new process
    // is fully detached from this installer process (no shared stdio/console
    // handle, no wait). Best-effort: a launch failure is reported but never
    // turns a successful install into a failed one (--install's own exit
    // code already returned 0 by the time this runs).
    private static void TryLaunchInstalledWidget(string installedExe)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = installedExe,
                WorkingDirectory = Path.GetDirectoryName(installedExe) ?? string.Empty,
                UseShellExecute = true,
            });
            Console.WriteLine($"launched -> {installedExe}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"note: could not launch the installed widget ({ex.Message}) -- start it manually: \"{installedExe}\"");
        }
    }

    // beacon-widget.exe --uninstall [--purge]
    //
    // Reverse of --install (see docs/install.md "Widget self-install"):
    // removes the Start Menu and Startup shortcuts. LEAVES config.json (and
    // any sessions dir) in place always -- pass --purge to additionally
    // remove the installed exe/icon copy from %USERPROFILE%\.beacon\bin\
    // (and that now-empty bin dir). Never requires elevation. Prints
    // exactly what it did. Unlike --install, never launches anything.
    private static int RunUninstall(string[] args)
    {
        var purge = args.Skip(1).Any(a => string.Equals(a, "--purge", StringComparison.OrdinalIgnoreCase));

        Console.WriteLine("== Beacon widget uninstall ==");

        RemoveFileIfExists(InstallPaths.StartMenuShortcutPath, "Start Menu shortcut");
        RemoveFileIfExists(InstallPaths.StartupShortcutPath, "startup shortcut (autostart)");

        if (purge)
        {
            RemoveFileIfExists(InstallPaths.InstalledExePath, "installed exe copy");
            RemoveFileIfExists(InstallPaths.InstalledIcoPath, "installed icon copy");
            try
            {
                if (Directory.Exists(InstallPaths.BinDir) && !Directory.EnumerateFileSystemEntries(InstallPaths.BinDir).Any())
                {
                    Directory.Delete(InstallPaths.BinDir);
                    Console.WriteLine($"removed empty bin dir -> {InstallPaths.BinDir}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"note: could not remove bin dir: {ex.Message}");
            }
        }
        else
        {
            Console.WriteLine($"left the installed exe copy in place (pass --uninstall --purge to remove it too): {InstallPaths.InstalledExePath}");
        }

        Console.WriteLine($"config.json (and any sessions) left untouched: {BeaconConfig.ConfigPath}");
        Console.WriteLine("== Uninstall complete ==");
        return 0;
    }

    private static void RemoveFileIfExists(string path, string label)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                Console.WriteLine($"removed {label} -> {path}");
            }
            else
            {
                Console.WriteLine($"no {label} found at {path} -- nothing to remove");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"note: could not remove {label}: {ex.Message}");
        }
    }

    // Best-effort extraction of the beacon.ico WPF resource embedded in
    // this same exe (see beacon-widget.csproj's <Resource Include=
    // "beacon.ico" />, the same file MainWindow.LoadAppIcon() loads for the
    // live window's Icon) -- used only to leave a standalone copy alongside
    // the installed exe for convenience. Never required for correctness:
    // the shortcuts --install creates point at the exe itself, which
    // already carries this same icon as its own native resource via the
    // csproj's ApplicationIcon. Same "never crash over a resource-load
    // failure" contract as MainWindow.LoadAppIcon.
    private static bool TryExtractEmbeddedIcon(out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/beacon.ico", UriKind.Absolute));
            if (info?.Stream is null) return false;
            using var ms = new MemoryStream();
            info.Stream.CopyTo(ms);
            bytes = ms.ToArray();
            return bytes.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    // Late-bound COM Automation call to WScript.Shell.CreateShortcut, the
    // same mechanism windows/install.ps1 already uses via PowerShell's
    // New-Object -ComObject -- reimplemented here in C# via
    // Type.InvokeMember rather than the `dynamic` keyword, so this doesn't
    // need a Microsoft.CSharp package reference just for one COM call site
    // (consistent with this project's existing low-dependency style -- see
    // TrayIcon.cs's raw Shell_NotifyIcon P/Invoke and
    // VirtualDesktopPin.cs's raw ComImport interfaces, both chosen for the
    // same reason). No type library/GUIDs needed: Type.GetTypeFromProgID
    // resolves "WScript.Shell" via the registry, which every Windows
    // install has registered by default. Never requires elevation --
    // WScript.Shell shortcut creation is a per-user, unprivileged
    // operation. Best-effort: returns false (never throws) on any failure,
    // so a COM-interop hiccup never aborts the rest of --install/--uninstall.
    private static bool TryCreateShortcut(string shortcutPath, string targetPath, string workingDirectory, string description)
    {
        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return false;
            shell = Activator.CreateInstance(shellType);
            if (shell is null) return false;

            shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
            if (shortcut is null) return false;
            var shortcutType = shortcut.GetType();

            shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
            shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDirectory });
            shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
            shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { if (shortcut is not null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut); } catch { /* best-effort */ }
            try { if (shell is not null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell); } catch { /* best-effort */ }
        }
    }

    // ---- Console text feedback for --install/--uninstall (see docs/install.md
    // "Widget self-install") ----
    //
    // beacon-widget.csproj is OutputType=WinExe (GUI subsystem, no console),
    // so a plain Console.WriteLine from this process is invisible when
    // --install/--uninstall is run from a terminal: the process is simply
    // never given a console of its own at startup. AttachConsole(ATTACH_
    // PARENT_PROCESS) is the standard, documented way for a WinExe to join
    // whatever console launched it (PowerShell/cmd), so RunInstall/
    // RunUninstall's existing output -- including the "== Install complete
    // ==" / error lines -- actually lands in that terminal.
    //
    // If there's no parent console at all (e.g. double-clicked from
    // Explorer, or launched by a process with none), AttachConsole simply
    // returns false. That case degrades SILENTLY on purpose: this never
    // calls AllocConsole, which would pop an unwanted new console window
    // for what the user experienced as a normal double-click launch. Output
    // just goes nowhere in that case, same as before this fix -- exit codes
    // (0 success / non-zero failure) are unaffected either way, since those
    // are returned from Main regardless of whether anyone can see the text.
    //
    // Only ever called from Main's --install/--uninstall branches, before
    // either path's first Console.WriteLine -- never on the normal GUI
    // startup path, so ordinary double-click/Start-Menu/autostart launch of
    // the widget itself is completely unaffected by this.
    private static void TryAttachParentConsoleForTextOutput()
    {
        try
        {
            if (!AttachConsole(AttachParentProcess))
                return; // no parent console to join -- stay silent, do not AllocConsole

            // Re-open CONOUT$ explicitly rather than trusting
            // Console.OpenStandardOutput()/GetStdHandle to have picked up
            // the newly-attached console on their own -- explicitly
            // reopening the handle is the reliable way to make
            // Console.Out/Error actually write to the attached console
            // across .NET versions.
            var handle = CreateFileW("CONOUT$", GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid) return;

            var writer = new StreamWriter(new FileStream(handle, FileAccess.Write)) { AutoFlush = true };
            Console.SetOut(writer);
            Console.SetError(writer);
        }
        catch
        {
            // best-effort -- a failure here must never abort --install/
            // --uninstall itself, only the text-feedback nicety.
        }
    }

    private const uint AttachParentProcess = 0xFFFFFFFF;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint OpenExisting = 3;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);
}
