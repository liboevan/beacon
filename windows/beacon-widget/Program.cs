using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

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

        if (args.Length > 0 && string.Equals(args[0], "--selftest-debounce", StringComparison.OrdinalIgnoreCase))
        {
            return RunDebounceSelfTest();
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-menu-placement", StringComparison.OrdinalIgnoreCase))
        {
            return RunMenuPlacementSelfTest();
        }

        if (args.Length > 0 && string.Equals(args[0], "--selftest-pin", StringComparison.OrdinalIgnoreCase))
        {
            return RunPinSelfTest();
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
        var sessions = SessionStore.Load(dir, now, cfg.DropMinutes, deleteExpired: allowDelete);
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
}
