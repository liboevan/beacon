using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Beacon;

// Borderless, always-on-top, draggable strip: 3 lamps (red/amber/green,
// always present, each independently off/solid/blink). Compact by default
// (just the 3 lamps); the one-line context label is revealed as a hover
// tooltip instead of an inline widget, so the window never permanently
// widens. See docs/lamp-semantics.md "Effects (the widget's side)".
//
// Also doubles as the tray-icon host and the owner of the shared
// right-click settings menu (Mode / Tray Style / Open config / Reload
// config / Quit) -- see "mode"/"tray_style" in BeaconConfig and
// TrayIcon.cs.
//
// "background_opacity" in BeaconConfig controls only the housing Border's
// own Background alpha (0 = fully transparent backplate, 1 = opaque) -- the
// 3 lamp Ellipses are separate child elements and always render fully
// opaque regardless of this setting, and Window.Opacity itself is never
// touched -- see ApplyBackgroundOpacity().
public sealed class MainWindow : Window
{
    private BeaconConfig _cfg;

    private readonly Border _housing;
    private readonly Ellipse _redDot;
    private readonly Ellipse _amberDot;
    private readonly Ellipse _greenDot;

    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _blinkTimer;
    private bool _blinkPhaseOn = true;

    private readonly Debouncer<LampEffect> _redDeb;
    private readonly Debouncer<LampEffect> _amberDeb;
    private readonly Debouncer<LampEffect> _greenDeb;
    private string _contextLabel = "";

    private readonly ContextMenu _menu;
    private (MenuItem Item, string Mode)[] _modeItems = Array.Empty<(MenuItem, string)>();
    private (MenuItem Item, string Style)[] _trayStyleItems = Array.Empty<(MenuItem, string)>();
    private TrayIcon? _tray;

    // Green "pulse" (slow breathing fade) -- see working_effect in
    // BeaconConfig. Green's underlying commit state is only ever Off/Solid
    // (LampReducer never blinks green -- it's fed by "working", the
    // low-attention default-lit state); "pulse" is purely a rendering
    // choice for how "solid/lit" is drawn, layered on top via Opacity so it
    // doesn't disturb the Off/Solid/Blink effect model the other two lamps
    // use.
    private readonly DoubleAnimation _workingPulseAnimation = new(1.0, 0.35, TimeSpan.FromSeconds(1.4))
    {
        AutoReverse = true,
        RepeatBehavior = RepeatBehavior.Forever,
        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
    };
    private bool _workingPulsing;

    public MainWindow()
    {
        // First-run: write the full commented template if no config.json
        // exists yet, so a fresh install is self-documenting from the file
        // itself (see BeaconConfig.ConfigTemplateJson). No-op, and every key
        // reads back as the same in-memory default, if a config.json is
        // already present.
        BeaconConfig.EnsureConfigFileExists();
        _cfg = BeaconConfig.Load();
        try { Directory.CreateDirectory(BeaconConfig.SessionsDir); } catch { /* best-effort */ }

        Title = "Beacon";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Icon = LoadAppIcon();
        // Compact by default: sized to just the lamp row + padding -- no
        // inline label, since that's now a hover tooltip instead. NOT done
        // via SizeToContent (see SizeWindowToHousing() below for why).

        // Housing padding is deliberately tight (8,7 left/right, top/bottom)
        // to make room for slightly bigger lamp dots (see MakeDot below)
        // without changing the window's own measured pixel size: padding is
        // reduced by exactly the amount the dots grew, so the housing's
        // DesiredSize (and therefore the window's Width/Height, see
        // SizeWindowToHousing) stays 82x30 DIP.
        _housing = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 7, 8, 7),
        };

        var lampRow = new StackPanel { Orientation = Orientation.Horizontal };
        _redDot = MakeDot();
        _amberDot = MakeDot();
        _greenDot = MakeDot();
        // The last lamp carries no trailing gap; inter-lamp spacing comes from
        // the earlier dots' right margins, so the housing padding stays
        // symmetric left/right and the row hugs the 3 lamps exactly.
        _greenDot.Margin = new Thickness(0);
        lampRow.Children.Add(_redDot);
        lampRow.Children.Add(_amberDot);
        lampRow.Children.Add(_greenDot);

        _housing.Child = lampRow;
        Content = _housing;
        ApplyBackgroundOpacity();
        ApplyBorder();
        SizeWindowToHousing();

        // Draggable: left-click anywhere on the strip moves the window.
        // DragMove() blocks until the drag ends (mouse-up), so persisting
        // the position right after it returns is exactly "on drag-end" --
        // not on every intermediate mouse-move tick.
        MouseLeftButtonDown += (_, _) =>
        {
            try { DragMove(); } catch { /* best-effort */ }
            SavePosition();
        };

        // One-line context ("who — task") shown as a hover tooltip instead
        // of an inline label -- reveals on hover, never permanently widens
        // the window.
        ToolTip = "Beacon — idle";

        _menu = BuildSettingsMenu();
        ContextMenu = _menu;

        // The tray icon (TrayIcon.ShowMenuAtCursor) reuses this same shared
        // _menu instance, and sets its Placement/PlacementTarget/offsets to
        // an absolute tray-cursor point every time it opens -- those are
        // properties on the ContextMenu itself, so they persist after the
        // tray closes it. Reset them to the widget's own default (anchored
        // to this window, at the mouse point) immediately before every open
        // of the widget's own menu, so the widget never inherits leftover
        // placement state from the tray (or vice versa -- ShowMenuAtCursor
        // already re-sets its own values unconditionally on every open).
        // This makes the two surfaces order-independent: whichever opened
        // last, the next open on either surface always re-establishes its
        // own placement from scratch.
        ContextMenuOpening += (_, _) => ResetSharedMenuPlacement(_menu, this);

        var hold = TimeSpan.FromMilliseconds(Math.Max(0, _cfg.DebounceMs));
        _redDeb = new Debouncer<LampEffect>(LampEffect.Off, hold);
        _amberDeb = new Debouncer<LampEffect>(LampEffect.Off, hold);
        _greenDeb = new Debouncer<LampEffect>(LampEffect.Off, hold);

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(250, _cfg.PollIntervalMs)) };
        _pollTimer.Tick += (_, _) => Poll();

        _blinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(150, _cfg.BlinkIntervalMs)) };
        _blinkTimer.Tick += (_, _) => { _blinkPhaseOn = !_blinkPhaseOn; Render(); };

        // Startup work that must run regardless of mode (tray-only mode
        // never fires Loaded, since the window is never actually shown) --
        // wired to SourceInitialized instead, which fires once the hwnd
        // exists either way. Subscribed *before* EnsureHandle() below,
        // since EnsureHandle can raise SourceInitialized synchronously as
        // part of creating the hwnd -- subscribing after it would risk
        // missing the event entirely.
        SourceInitialized += (_, _) =>
        {
            PositionWindow();
            ApplyMode();
            Poll();
            _pollTimer.Start();
            _blinkTimer.Start();

            // Pin-to-all-desktops (config "pin_all_desktops", default
            // true): fire-and-forget, strictly after everything above --
            // the widget's own startup/positioning/mode/first-poll/timers
            // have zero dependency on this succeeding. See
            // VirtualDesktopPin.TryPin for the full isolation contract
            // (undocumented Windows COM, best-effort, never throws here).
            if (_cfg.PinAllDesktops)
            {
                VirtualDesktopPin.TryPin();
            }
        };

        // Re-position once real layout has happened, for the
        // floating-visible case (Loaded only fires when the window is
        // actually shown) -- needed because ActualWidth/Height (used by
        // both the corner-docking math and the saved-position clamp) are
        // still 0 at SourceInitialized.
        Loaded += (_, _) => PositionWindow();

        // Force the underlying Win32 window handle to exist up front,
        // regardless of mode: both the tray icon (message routing) and the
        // settings ContextMenu (needs a PresentationSource to place itself
        // against) require one, even in tray-only mode where this window
        // itself is never Show()n to the user. EnsureHandle() creates the
        // hwnd without displaying anything.
        new WindowInteropHelper(this).EnsureHandle();
    }

    // Loads beacon.ico (embedded as a WPF Resource -- see the csproj) for
    // the WPF Window.Icon property, which drives the title bar / Alt-Tab /
    // taskbar-thumbnail icon for the live window (separate from
    // ApplicationIcon in the csproj, which only sets the .exe file's own
    // icon resource). Best-effort: if the resource can't be loaded for any
    // reason, the window simply falls back to no icon rather than crashing
    // -- same "never crash the widget" contract as everywhere else here.
    private static ImageSource? LoadAppIcon()
    {
        try
        {
            return BitmapFrame.Create(new Uri("pack://application:,,,/beacon.ico", UriKind.Absolute));
        }
        catch
        {
            return null;
        }
    }

    // Housing background: a dark, slightly translucent backplate behind the
    // lamp row, at a caller-configurable alpha -- config key
    // "background_opacity" (0 = fully transparent backplate, so only the
    // border outline + the 3 lamp Ellipses are visible; 1 = fully opaque,
    // the original always-on look). Only the backplate's own alpha scales;
    // the base tint color (near-black, faint blue-black cast) is unchanged
    // at every opacity level, and the 3 lamp Ellipses (each with their own
    // opaque Fill) are separate child elements never affected by this at
    // all -- they stay fully solid regardless of how see-through the
    // backplate is. The Border itself always keeps a real Background brush
    // (never null, even at background_opacity 0 -- alpha 0 is still a real
    // brush) so the whole strip stays hit-testable for drag and right-click
    // everywhere on it, not just exactly on a lamp's pixels.
    //
    // Base color deepened (was 0x1E,0x1E,0x1E) and given a faint blue-black
    // cast, as part of the opaque-mode off-lamp/housing contrast fix:
    // without this depth, a tinted-off lamp (see BeaconConfig.Darken) and
    // this backplate sit at near-identical luminance, so an off lamp nearly
    // disappears into the housing. Pushing the housing darker (rather than
    // only brightening the tint) widens that gap from both ends -- paired
    // with the raised Darken factor (~40%, was ~28%) and each lamp's own
    // ring stroke (see
    // MakeDot). BaseAlpha (0xF2, not 0xFF) is the alpha at
    // background_opacity=1 -- the original design's backplate was already
    // very slightly translucent even at "opaque"; background_opacity scales
    // linearly down from there to 0.
    private const byte HousingBaseAlpha = 0xF2;
    private static readonly Color HousingColor = Color.FromRgb(0x14, 0x14, 0x16);

    private void ApplyBackgroundOpacity()
    {
        var factor = Math.Clamp(_cfg.BackgroundOpacity, 0.0, 1.0);
        var alpha = (byte)Math.Round(HousingBaseAlpha * factor);
        _housing.Background = new SolidColorBrush(Color.FromArgb(alpha, HousingColor.R, HousingColor.G, HousingColor.B));
    }

    // Housing outline -- config keys "border_thickness"/"border_color".
    // Deliberately independent of ApplyBackgroundOpacity(): the Border's
    // BorderBrush/BorderThickness are separate properties from its
    // Background, so the outline keeps rendering even when the backplate
    // itself goes fully transparent (config "background_opacity": 0) --
    // that's the whole point, a defined edge around the lamp cluster
    // against any wallpaper. "0" thickness means no border (BorderThickness
    // of 0 simply draws nothing).
    private static readonly SolidColorBrush DefaultBorderBrush = new(Color.FromRgb(0x33, 0x38, 0x3F));

    private void ApplyBorder()
    {
        _housing.BorderThickness = new Thickness(Math.Max(0, _cfg.BorderThickness));
        _housing.BorderBrush = ParseBrushOrDefault(_cfg.BorderColor, DefaultBorderBrush);
    }

    // Shared best-effort hex->Brush conversion with a caller-supplied
    // fallback -- same "never crash the widget over a malformed color"
    // contract as SetDot()'s inline try/catch, factored out here since
    // ApplyBorder() is the second call site that needs it.
    private static Brush ParseBrushOrDefault(string hex, Brush fallback)
    {
        try
        {
            return (Brush)new BrushConverter().ConvertFromString(hex)!;
        }
        catch
        {
            return fallback;
        }
    }

    // Subtle bezel ring around every lamp -- part of the opaque-mode
    // off-lamp/housing contrast fix (see HousingColor above and
    // BeaconConfig.Darken): a fixed mid-slate stroke gives each lamp a
    // defined edge against the dark housing regardless of fill color, so
    // even a dim tinted-off lamp reads as a distinct lens rather than
    // blending into the backplate. Same color family as the housing border
    // for a cohesive "traffic-light housing" look; present at every
    // background_opacity level for visual consistency rather than
    // conditionally applied.
    private static readonly SolidColorBrush LampRingBrush = new(Color.FromRgb(0x55, 0x5B, 0x66));

    // Dot size bumped 14->16 and the inter-lamp gap trimmed 10->9 (paired
    // with the housing padding reduction above, 10/8 -> 8/7) so the lamps
    // read as visibly bigger while the housing's own measured size -- and
    // therefore the window's Width/Height (see SizeWindowToHousing) --
    // stays exactly the same as before this change:
    //   width:  3 dots (16 each = 48) + 2 gaps (9 each = 18, the last dot's
    //           margin is still reset to 0 below) + padding L+R (8+8 = 16)
    //           = 82 DIP, matching the prior 3*14 + 2*10 + (10+10) = 82.
    //   height: 1 dot row (16) + padding T+B (7+7 = 14) = 30 DIP, matching
    //           the prior 14 + (8+8) = 30.
    private static Ellipse MakeDot() => new()
    {
        Width = 16,
        Height = 16,
        Margin = new Thickness(0, 0, 9, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Stroke = LampRingBrush,
        StrokeThickness = 1,
    };

    // Sizes the window explicitly from the housing's own measured content,
    // instead of relying on SizeToContent.WidthAndHeight.
    //
    // Root cause (confirmed via an instrumented PrintWindow capture + a
    // logged layout-tree dump, not guessed): on this exact window flavor --
    // WindowStyle.None + AllowsTransparency=true, PerMonitorV2 DPI-aware --
    // WPF's automatic SizeToContent computes a Window size that does not
    // match its own content's measured DesiredSize. The housing (_housing,
    // including its Padding) reliably measures to 82x30 DIP regardless of
    // monitor DPI scale, but SizeToContent.WidthAndHeight was observed
    // producing a ~133x38 DIP window (at 125% scale) -- i.e. Window's own
    // DesiredSize/RenderSize diverged from its child's DesiredSize, with no
    // corresponding divergence anywhere else in the visual tree. Every
    // descendant (the outer chrome Border, AdornerDecorator, ContentPresenter,
    // our _housing Border, the StackPanel) then stretches
    // (HorizontalAlignment defaults to Stretch) to fill that oversized
    // window, and since a horizontal StackPanel doesn't center its children,
    // 100% of the excess width lands after the last (green) lamp as dead
    // housing -- exactly the reported asymmetric empty band.
    //
    // Measuring _housing directly and setting Width/Height from that
    // DesiredSize sidesteps the broken auto-computation entirely. WPF
    // layout is always DIP-based (device-independent), so this is correct
    // at any DPI scale (100%/125%/150%/...) without needing a DpiChanged
    // recompute -- only the Window's own SizeToContent codepath introduced
    // the scale-dependent error; measuring a FrameworkElement never went
    // through it.
    private void SizeWindowToHousing()
    {
        _housing.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Width = _housing.DesiredSize.Width;
        Height = _housing.DesiredSize.Height;
    }

    // Restores the widget's position: the last dragged position from
    // config.json if one was ever saved, else the default dock corner. Call
    // this instead of DockToCorner() directly everywhere the window is
    // (re)positioned, so a saved drag position is always honored first.
    private void PositionWindow()
    {
        if (_cfg.WindowX.HasValue && _cfg.WindowY.HasValue)
        {
            var wa = SystemParameters.WorkArea;
            // ActualWidth/Height may still be 0 before the first layout pass
            // (e.g. at SourceInitialized) -- fall back to a sane guess so
            // the clamp below doesn't push a not-yet-measured window
            // off-screen; DockToCorner has the same "call again on Loaded"
            // pattern for the same reason.
            var w = ActualWidth > 0 ? ActualWidth : 80;
            var h = ActualHeight > 0 ? ActualHeight : 40;

            // Clamp onto the current primary work area -- a saved position
            // from a since-changed display configuration (e.g. an unplugged
            // second monitor, or a resolution change) must never leave the
            // widget permanently off-screen and unreachable.
            var x = Math.Max(wa.Left, Math.Min(_cfg.WindowX.Value, wa.Right - w));
            var y = Math.Max(wa.Top, Math.Min(_cfg.WindowY.Value, wa.Bottom - h));
            Left = x;
            Top = y;
        }
        else
        {
            DockToCorner();
        }
    }

    private void SavePosition()
    {
        try
        {
            _cfg.WindowX = Left;
            _cfg.WindowY = Top;
            BeaconConfig.SaveWindowPosition(Left, Top);
        }
        catch
        {
            // best-effort -- never crash the widget over a failed position save
        }
    }

    private void DockToCorner()
    {
        var wa = SystemParameters.WorkArea;
        // Evan found the previous 12px default too tight to the screen
        // edge -- bumped to a more comfortable margin. Only applies to the
        // first-run default dock; once the widget has been dragged even
        // once, PositionWindow() uses the saved position instead of this.
        const double margin = 36;
        switch (_cfg.DockCorner)
        {
            case "top-left":
                Left = wa.Left + margin; Top = wa.Top + margin;
                break;
            case "bottom-right":
                Left = wa.Right - ActualWidth - margin; Top = wa.Bottom - ActualHeight - margin;
                break;
            case "bottom-left":
                Left = wa.Left + margin; Top = wa.Bottom - ActualHeight - margin;
                break;
            default: // top-right
                Left = wa.Right - ActualWidth - margin; Top = wa.Top + margin;
                break;
        }
    }

    // ---- Settings menu (shared by the floating widget's right-click and
    // the tray icon's right-click -- see TrayIcon.cs) ----

    private ContextMenu BuildSettingsMenu()
    {
        var menu = new ContextMenu();

        var floatingItem = new MenuItem { Header = "Floating", IsCheckable = true };
        var trayItem = new MenuItem { Header = "Tray", IsCheckable = true };
        var bothItem = new MenuItem { Header = "Both", IsCheckable = true };
        _modeItems = new[] { (floatingItem, "floating"), (trayItem, "tray"), (bothItem, "both") };
        foreach (var (item, mode) in _modeItems)
        {
            item.Click += (_, _) => SetMode(mode);
        }
        RefreshModeChecks();

        var modeMenu = new MenuItem { Header = "Mode" };
        modeMenu.Items.Add(floatingItem);
        modeMenu.Items.Add(trayItem);
        modeMenu.Items.Add(bothItem);

        // Tray Style -- only meaningful when Mode is Tray or Both (see
        // TrayIcon.cs), but always available here rather than
        // enabled/disabled based on the current Mode, so it's one less bit
        // of state to keep in sync -- picking a style ahead of switching
        // into tray/both just works.
        var combinedItem = new MenuItem { Header = "Combined", IsCheckable = true };
        var separateItem = new MenuItem { Header = "Separate", IsCheckable = true };
        _trayStyleItems = new[] { (combinedItem, "combined"), (separateItem, "separate") };
        foreach (var (item, style) in _trayStyleItems)
        {
            item.Click += (_, _) => SetTrayStyle(style);
        }
        RefreshTrayStyleChecks();

        var trayStyleMenu = new MenuItem { Header = "Tray Style" };
        trayStyleMenu.Items.Add(combinedItem);
        trayStyleMenu.Items.Add(separateItem);

        var openConfigItem = new MenuItem { Header = "Open config…" };
        openConfigItem.Click += (_, _) => OpenConfig();

        var reloadConfigItem = new MenuItem { Header = "Reload config" };
        reloadConfigItem.Click += (_, _) => ReloadConfig();

        var quitItem = new MenuItem { Header = "Quit" };
        quitItem.Click += (_, _) =>
        {
            // Explicitly tear down the tray icon(s) first -- Shell_NotifyIcon
            // entries can otherwise linger as a "ghost" icon in the tray
            // until the user mouses over it, even after the owning process
            // has exited. TrayIcon.Dispose() tears down every installed
            // slot, regardless of tray_style (combined's one icon, or
            // separate's three).
            _tray?.Dispose();
            Application.Current.Shutdown();
        };

        menu.Items.Add(modeMenu);
        menu.Items.Add(trayStyleMenu);
        menu.Items.Add(openConfigItem);
        menu.Items.Add(reloadConfigItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(quitItem);
        return menu;
    }

    // Restores a shared settings ContextMenu's placement to the floating
    // widget's own default: MousePoint (opens with its corner at wherever
    // the widget was clicked), anchored to the widget window itself, with
    // no leftover offset. Extracted as a static, side-effect-free method
    // (rather than inlined in the ContextMenuOpening lambda above) so
    // Program.cs's --selftest-menu-placement can exercise the exact same
    // logic headlessly, without constructing a full MainWindow.
    internal static void ResetSharedMenuPlacement(ContextMenu menu, Window widgetWindow)
    {
        menu.Placement = PlacementMode.MousePoint;
        menu.PlacementTarget = widgetWindow;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 0;
    }

    private void RefreshModeChecks()
    {
        foreach (var (item, mode) in _modeItems)
        {
            item.IsChecked = string.Equals(mode, _cfg.Mode, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void SetMode(string mode)
    {
        _cfg.Mode = mode;
        BeaconConfig.SaveMode(mode);
        RefreshModeChecks();
        ApplyMode();
    }

    private void RefreshTrayStyleChecks()
    {
        foreach (var (item, style) in _trayStyleItems)
        {
            item.IsChecked = string.Equals(style, _cfg.TrayStyle, StringComparison.OrdinalIgnoreCase);
        }
    }

    // Applies live: persists to config.json, then re-renders through
    // ApplyMode() (same path SetMode uses) -- if the tray surface is
    // currently showing, _tray.UpdateState() picks up the new
    // cfg.TrayStyle immediately and rebuilds the tray icon(s) for it (see
    // TrayIcon.UpdateState); if the tray isn't currently showing, the new
    // style just takes effect next time it is.
    private void SetTrayStyle(string style)
    {
        _cfg.TrayStyle = style;
        BeaconConfig.SaveTrayStyle(style);
        RefreshTrayStyleChecks();
        ApplyMode();
    }

    private void OpenConfig()
    {
        try
        {
            // Same "write the full template, not an empty file" contract as
            // the first-run path (BeaconConfig.EnsureConfigFileExists) --
            // covers the rare case config.json was deleted after startup.
            BeaconConfig.EnsureConfigFileExists();
            Process.Start(new ProcessStartInfo(BeaconConfig.ConfigPath) { UseShellExecute = true });
        }
        catch
        {
            // best-effort -- never crash the widget over a failed "open config" click
        }
    }

    private void ReloadConfig()
    {
        _cfg = BeaconConfig.Load();

        var hold = TimeSpan.FromMilliseconds(Math.Max(0, _cfg.DebounceMs));
        _redDeb.Hold = hold;
        _amberDeb.Hold = hold;
        _greenDeb.Hold = hold;
        _pollTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(250, _cfg.PollIntervalMs));
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(150, _cfg.BlinkIntervalMs));

        ApplyBackgroundOpacity();
        ApplyBorder();
        RefreshModeChecks();
        RefreshTrayStyleChecks();
        ApplyMode();
        Poll();
    }

    // Applies _cfg.Mode: shows/hides the floating lamp window and the tray
    // icon independently, so "floating" | "tray" | "both" can be switched
    // live from the settings menu without a restart.
    private void ApplyMode()
    {
        var showFloating = _cfg.Mode is "floating" or "both";
        var showTray = _cfg.Mode is "tray" or "both";

        if (showFloating)
        {
            if (Visibility != Visibility.Visible)
            {
                Show();
                PositionWindow();
            }
        }
        else
        {
            Hide();
        }

        if (showTray)
        {
            _tray ??= new TrayIcon(this, _menu);
            _tray.UpdateState(_redDeb.Committed, _amberDeb.Committed, _greenDeb.Committed, _blinkPhaseOn, _cfg, ToolTip as string ?? "Beacon");
            _tray.Show();
        }
        else
        {
            _tray?.Hide();
        }
    }

    private void Poll()
    {
        var now = DateTimeOffset.UtcNow;
        var sessions = SessionStore.Load(BeaconConfig.SessionsDir, now, _cfg.DropMinutes, deleteExpired: true);
        var result = LampReducer.Reduce(sessions, now, _cfg);

        _redDeb.Update(result.Red, now);
        _amberDeb.Update(result.Amber, now);
        _greenDeb.Update(result.Green, now);

        // Context label tracks the raw (pre-debounce) priority pick; any
        // mismatch during a brief debounce hold is momentary and self-heals
        // within debounce_ms.
        _contextLabel = result.ContextLabel;

        Render();
    }

    private void Render()
    {
        SetDot(_redDot, _redDeb.Committed, _cfg.Colors.Red);
        SetDot(_amberDot, _amberDeb.Committed, _cfg.Colors.Amber);
        SetDot(_greenDot, _greenDeb.Committed, _cfg.Colors.Green);
        ApplyWorkingEffect();

        var tooltip = string.IsNullOrEmpty(_contextLabel) ? "Beacon — idle" : _contextLabel;
        ToolTip = tooltip;

        _tray?.UpdateState(_redDeb.Committed, _amberDeb.Committed, _greenDeb.Committed, _blinkPhaseOn, _cfg, tooltip);
    }

    // Governs the green ("working") lamp's solid|pulse rendering -- see
    // working_effect in BeaconConfig. Amber (now fed by "bg_done") never
    // takes a pulse option; its Off/Blink/Solid states are the whole story.
    private void ApplyWorkingEffect()
    {
        var greenLit = _greenDeb.Committed == LampEffect.Solid;
        var wantPulse = string.Equals(_cfg.WorkingEffect, "pulse", StringComparison.OrdinalIgnoreCase) && greenLit;

        if (wantPulse && !_workingPulsing)
        {
            _greenDot.BeginAnimation(UIElement.OpacityProperty, _workingPulseAnimation);
            _workingPulsing = true;
        }
        else if (!wantPulse && _workingPulsing)
        {
            _greenDot.BeginAnimation(UIElement.OpacityProperty, null);
            _greenDot.Opacity = 1;
            _workingPulsing = false;
        }
    }

    private void SetDot(Ellipse dot, LampEffect effect, string onHex)
    {
        var lit = effect switch
        {
            LampEffect.Off => false,
            LampEffect.Solid => true,
            LampEffect.Blink => _blinkPhaseOn,
            _ => false,
        };
        // off_style: "neutral" (default colors.off, unchanged behavior) or
        // "tinted" (a darkened version of this lamp's own lit color --
        // traffic-light-style unlit lens). See BeaconConfig.Darken.
        var offHex = string.Equals(_cfg.OffStyle, "tinted", StringComparison.OrdinalIgnoreCase)
            ? BeaconConfig.Darken(onHex)
            : _cfg.Colors.Off;
        var hex = lit ? onHex : offHex;
        try
        {
            dot.Fill = (Brush)new BrushConverter().ConvertFromString(hex)!;
        }
        catch
        {
            dot.Fill = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A));
        }
    }
}
