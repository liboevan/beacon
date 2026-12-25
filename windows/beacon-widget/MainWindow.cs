using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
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
// right-click settings menu (Mode / Tray Style / Size / Sources / Open config
// / Reload config / Quit) -- see "mode"/"tray_style"/"scale"/"sources" in
// BeaconConfig and TrayIcon.cs.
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
    private SessionRecord? _pick;
    private readonly StripTip _tip = new();

    // Plain text, for the tray icon's system tooltip.
    private string TrayText => string.IsNullOrEmpty(_contextLabel) ? Loc.T("Beacon — idle") : _contextLabel;

    private readonly ContextMenu _menu;
    private (MenuItem Item, string Mode)[] _modeItems = Array.Empty<(MenuItem, string)>();
    private (MenuItem Item, string Style)[] _trayStyleItems = Array.Empty<(MenuItem, string)>();
    // "Size" submenu (config "scale" -- see ApplyScale): a fixed set of
    // multiplier presets, same fixed-item/refresh-the-checkmarks shape as
    // Mode/Tray Style above. _scaleCustomItem is a single DISABLED row added
    // only while the active scale matches no preset (a hand-edited
    // config.json value like 3.5) so the menu still shows what's in effect
    // instead of silently looking like 1x -- see RefreshScaleChecks.
    private MenuItem _scaleMenu = new() { Header = "Size" };
    private (MenuItem Item, double Scale)[] _scaleItems = Array.Empty<(MenuItem, double)>();
    private MenuItem? _scaleCustomItem;
    // "Sources" submenu (v2 Phase 2): one checkable item per configured
    // `sources` entry, rebuilt whenever the source LIST itself changes
    // (startup, and ReloadConfig -- see RefreshSourcesMenu) since, unlike
    // Mode/Tray Style, the number of items here isn't fixed.
    private MenuItem _sourcesMenu = new() { Header = "Sources" };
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

    // v2 polish lamp effects (see docs/lamp-semantics.md and
    // LampEffectsState.cs): per-session history (green-pulse ts-delta,
    // red-escalation clock) lives in this one instance for the widget's
    // whole lifetime -- it's deliberately NOT recreated per poll.
    private readonly LampEffectsState _effects = new();

    // Whether the currently-lit red lamp has crossed red_escalate_minutes
    // -- refreshed once per poll tick (PollAsync), consumed by Render()'s
    // SetDot call and by the tray (TrayIcon.UpdateState).
    private bool _redEscalated;

    // Green "ack pulse" -- the shared brief (~3x) pulse animation behind
    // BOTH green-pulse (a working session's ts advanced without changing
    // the lamp color) and entry-pulse (green just turned on). While this is
    // playing, ApplyWorkingEffect() steps aside so the two animations never
    // fight over the green dot's Opacity -- see TriggerGreenAckPulse.
    private bool _greenAckPulsing;

    // Idle-heartbeat -- see ApplyIdleHeartbeat(). Tracks whether the
    // faint/slow breathing animation is currently applied to all 3 dots, so
    // it's only started/stopped on an actual transition, not re-applied
    // every render tick.
    private bool _idleHeartbeatActive;

    // Widget border health (v2 wrap-up Pass C -- see
    // docs/lamp-semantics.md "Widget border health" and
    // BorderHealthState.cs): one instance lives for the widget's whole
    // lifetime, same "accumulates history across polls" shape as _effects
    // above. _borderTreatment/_anyHealthySource are refreshed once per poll
    // tick (PollAsync) and consumed by Render() (ApplyBorderHealth) and
    // ApplyIdleHeartbeat() respectively.
    private readonly BorderHealthState _borderHealth = new();
    private BorderTreatment _borderTreatment = BorderTreatment.Healthy;
    private bool _anyHealthySource = true;
    // The COMMITTED (currently-applied) border treatment -- only
    // (re)applied on an actual transition, not every render tick, same
    // "start/stop, don't restart" contract as _idleHeartbeatActive above.
    private BorderTreatment _committedBorderTreatment = BorderTreatment.Healthy;
    // Persistent, animatable brush wired into _housing.BorderBrush once (in
    // the constructor) and never replaced -- ApplyBorder()/ApplyBorderHealth()
    // both mutate/animate THIS instance's Color rather than assigning a new
    // Brush, so a border-health color pulse (BeginAnimation) and a plain
    // config-driven color (direct Color set) never fight over two different
    // Brush objects.
    private readonly SolidColorBrush _borderBrush = new(DefaultBorderBrush.Color);
    // "Sources" submenu health glyphs (v2 wrap-up Pass C): url -> its
    // MenuItem, rebuilt whenever RefreshSourcesMenu() rebuilds the submenu
    // itself, so UpdateSourcesMenuHealth() can update headers in place on
    // every poll tick without re-touching IsChecked/click handlers.
    private readonly Dictionary<string, MenuItem> _sourceMenuItemsByUrl = new();

    public MainWindow()
    {
        // First-run: write the full commented template if no config.json
        // exists yet, so a fresh install is self-documenting from the file
        // itself (see BeaconConfig.ConfigTemplateJson). No-op, and every key
        // reads back as the same in-memory default, if a config.json is
        // already present.
        BeaconConfig.EnsureConfigFileExists();
        _cfg = BeaconConfig.Load();
        Loc.Set(_cfg.Language);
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
        // Sizes the window (and applies config "scale" if it isn't 1) --
        // supersedes the bare SizeWindowToHousing() call this replaces; at
        // scale 1.0 the two are equivalent by construction (see ApplyScale).
        ApplyScale();

        // Draggable: press and drag anywhere on the strip to move the window.
        // DragMove() blocks until the drag ends (mouse-up), so persisting
        // the position right after it returns is exactly "on drag-end" --
        // not on every intermediate mouse-move tick.
        MouseLeftButtonDown += (_, _) =>
        {
            // A press that did not move the window is a click: open the queue.
            var (x, y) = (Left, Top);
            try { DragMove(); } catch { /* best-effort */ }
            if (Left == x && Top == y) ToggleQueue(null);
            else SavePosition();
        };

        // One-line context ("who — task") shown as a hover tooltip instead
        // of an inline label -- reveals on hover, never permanently widens
        // the window.
        ToolTip = _tip.Tip;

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
        _pollTimer.Tick += async (_, _) => await PollAsync();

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
            _ = PollAsync(); // fire-and-forget: PollAsync never throws (see its own contract)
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

    // Applies the plain, configured border look: static color
    // (border_color), no animation. Called at startup and on every config
    // reload, AND used by ApplyBorderHealth() to restore the "Healthy"
    // treatment -- so it always wins over any in-progress border-health
    // pulse (an explicit reload/Healthy transition stops the animation
    // first, then sets the static color on the SAME brush instance -- see
    // _borderBrush's own field comment for why it's one persistent
    // instance rather than a fresh Brush per call).
    private void ApplyBorder()
    {
        _housing.BorderThickness = new Thickness(Math.Max(0, _cfg.BorderThickness));
        _housing.BorderBrush = _borderBrush; // idempotent -- always the same instance
        _borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, null); // stop any border-health pulse -- config always wins on an explicit call
        _borderBrush.Color = ParseColorOrDefault(_cfg.BorderColor, DefaultBorderBrush.Color);
        // A config reload can happen while a non-Healthy treatment is
        // showing; resetting this here means the very next poll's
        // ApplyBorderHealth call sees a genuine transition (rather than
        // "unchanged, skip") and correctly restarts the pulse if the
        // underlying health hasn't actually changed.
        _committedBorderTreatment = BorderTreatment.Healthy;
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

    // Same best-effort contract as ParseBrushOrDefault, but returns a raw
    // Color (not a Brush) -- ApplyBorderHealth()'s ColorAnimation endpoints
    // need Color values, not Brush instances.
    private static Color ParseColorOrDefault(string hex, Color fallback)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex)!;
        }
        catch
        {
            return fallback;
        }
    }

    // Widget border health (v2 wrap-up Pass C -- see
    // docs/lamp-semantics.md "Widget border health"): the housing border is
    // an aggregate reachability channel, ORTHOGONAL to the 3 lamps --
    // healthy renders the plain configured look (ApplyBorder(), unchanged
    // from before this feature existed), degraded/blackout pulse the
    // border's color between two NEUTRAL tones (never red/amber, so this
    // can never be confused with a red/waiting or amber/bg_done lamp -- see
    // BeaconConfig.BorderDegradedColor/BorderBlackoutColor). Only
    // (re)applied on an actual treatment transition (mirrors
    // ApplyIdleHeartbeat's own "start/stop, don't restart" pattern) so a
    // steady-state animation is never interrupted/restarted every poll
    // tick.
    private static readonly TimeSpan DegradedPulsePeriod = TimeSpan.FromSeconds(1.6);
    private static readonly TimeSpan BlackoutPulsePeriod = TimeSpan.FromSeconds(0.8);
    private static readonly Color BlackoutBaseColor = Color.FromRgb(0x20, 0x22, 0x26);

    private void ApplyBorderHealth(BorderTreatment treatment)
    {
        if (treatment == _committedBorderTreatment) return;
        _committedBorderTreatment = treatment;

        switch (treatment)
        {
            case BorderTreatment.Healthy:
                ApplyBorder(); // restores the static configured color + stops any pulse (also resets _committedBorderTreatment, harmlessly re-setting the value just assigned above)
                break;

            case BorderTreatment.Degraded:
            {
                var baseColor = ParseColorOrDefault(_cfg.BorderColor, DefaultBorderBrush.Color);
                var degradedColor = ParseColorOrDefault(_cfg.BorderDegradedColor, DefaultDegradedColor);
                var anim = new ColorAnimation(baseColor, degradedColor, DegradedPulsePeriod)
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                };
                _borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
                break;
            }

            case BorderTreatment.Blackout:
            {
                var blackoutColor = ParseColorOrDefault(_cfg.BorderBlackoutColor, DefaultBlackoutColor);
                var anim = new ColorAnimation(BlackoutBaseColor, blackoutColor, BlackoutPulsePeriod)
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                };
                _borderBrush.BeginAnimation(SolidColorBrush.ColorProperty, anim);
                break;
            }
        }
    }

    private static readonly Color DefaultDegradedColor = Color.FromRgb(0x5B, 0x7A, 0x99);
    private static readonly Color DefaultBlackoutColor = Color.FromRgb(0xC9, 0xCD, 0xD3);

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
    //
    // Scale (config "scale", default 1.0) multiplies that measured base size
    // rather than adding a second, independent sizing model: the housing gets
    // a ScaleTransform as its LayoutTransform (so every lamp, gap, padding
    // and border DIP grows together, with no per-element tuning), and this
    // method sets the window to base * scale.
    //
    // The base is deliberately measured with the transform temporarily forced
    // to Transform.Identity, and only then re-measured with the real
    // transform restored. Reason: whether a FrameworkElement's DesiredSize
    // already includes its own LayoutTransform is exactly the kind of
    // assumption this window flavor has already burned us on once -- the
    // SizeToContent divergence documented above proves Window-level auto
    // sizing can't be trusted here, so the fix must not lean on a second,
    // untested layout assumption to compute the scaled size. Measuring the
    // base under Identity makes the arithmetic explicit and deterministic
    // (82x30 * scale), independent of that detail, and keeps scale 1.0
    // byte-identical to the pre-scale behavior: Identity in both passes, so
    // Width/Height come straight from DesiredSize exactly as before.
    private void SizeWindowToHousing()
    {
        var scaled = _housing.LayoutTransform;

        _housing.LayoutTransform = Transform.Identity;
        _housing.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var baseSize = _housing.DesiredSize; // 82x30 DIP -- see MakeDot/Padding above

        // Restore the real transform and re-measure, so the element is left
        // with layout state consistent with what actually renders (never the
        // temporary Identity pass used for the arithmetic above).
        _housing.LayoutTransform = scaled;
        _housing.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        var target = ScaledWindowSize(baseSize, _cfg.Scale);
        Width = target.Width;
        Height = target.Height;
    }

    // The window-size arithmetic behind SizeWindowToHousing, as a pure
    // function of (base measured housing size, raw scale): normalizes the
    // scale through the same BeaconConfig.NormalizeScale the loader and the
    // Size submenu use, then multiplies both axes. Extracted as an internal
    // static (same precedent as ResetSharedMenuPlacement) so
    // Program.cs's --selftest-scale can verify 82x30 -> 164x60 at 2x /
    // 820x300 at 10x headlessly, with no window or Dispatcher involved.
    internal static Size ScaledWindowSize(Size baseSize, double scale)
    {
        var s = BeaconConfig.NormalizeScale(scale);
        return new Size(baseSize.Width * s, baseSize.Height * s);
    }

    // Applies config "scale" to the floating widget: identity transform at
    // 1.0 (so the default path allocates/animates nothing new), a uniform
    // ScaleTransform otherwise, then re-runs the explicit window sizing.
    // PositionWindow() afterwards is not cosmetic -- a widget that just grew
    // (e.g. 1x -> 10x) from a saved position near a screen edge would
    // otherwise hang off the work area; PositionWindow re-clamps it back on,
    // reusing the exact same clamp that protects a saved position after a
    // display-configuration change.
    private void ApplyScale()
    {
        var s = BeaconConfig.NormalizeScale(_cfg.Scale);
        _housing.LayoutTransform = s == 1.0 ? Transform.Identity : new ScaleTransform(s, s);
        SizeWindowToHousing();
        PositionWindow();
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
        MenuTheme.Apply(menu);
        FillSettingsMenu(menu);
        return menu;
    }

    // Also refills the same ContextMenu (the tray icon shares the instance)
    // after a language change.
    private void FillSettingsMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        _scaleCustomItem = null;

        var guideItem = new MenuItem { Header = Loc.T("Lamp guide") };
        // Queued, so the closing menu cannot take focus from the window and
        // dismiss it again.
        guideItem.Click += (_, _) => Dispatcher.BeginInvoke(ShowGuide, DispatcherPriority.ApplicationIdle);

        var floatingItem = new MenuItem { Header = Loc.T("Floating"), IsCheckable = true };
        var trayItem = new MenuItem { Header = Loc.T("Tray"), IsCheckable = true };
        var bothItem = new MenuItem { Header = Loc.T("Both"), IsCheckable = true };
        _modeItems = new[] { (floatingItem, "floating"), (trayItem, "tray"), (bothItem, "both") };
        foreach (var (item, mode) in _modeItems)
        {
            item.Click += (_, _) => SetMode(mode);
        }
        RefreshModeChecks();

        var modeMenu = new MenuItem { Header = Loc.T("Mode") };
        modeMenu.Items.Add(floatingItem);
        modeMenu.Items.Add(trayItem);
        modeMenu.Items.Add(bothItem);

        // Tray Style -- only meaningful when Mode is Tray or Both (see
        // TrayIcon.cs), but always available here rather than
        // enabled/disabled based on the current Mode, so it's one less bit
        // of state to keep in sync -- picking a style ahead of switching
        // into tray/both just works.
        var combinedItem = new MenuItem { Header = Loc.T("Combined"), IsCheckable = true };
        var separateItem = new MenuItem { Header = Loc.T("Separate"), IsCheckable = true };
        _trayStyleItems = new[] { (combinedItem, "combined"), (separateItem, "separate") };
        foreach (var (item, style) in _trayStyleItems)
        {
            item.Click += (_, _) => SetTrayStyle(style);
        }
        RefreshTrayStyleChecks();

        var trayStyleMenu = new MenuItem { Header = Loc.T("Tray Style") };
        trayStyleMenu.Items.Add(combinedItem);
        trayStyleMenu.Items.Add(separateItem);

        // Size -- floating-widget size multiplier (config "scale"). Same
        // fixed-items + refresh-the-checkmarks shape as Tray Style above; the
        // presets are the only values offered here, while config.json itself
        // accepts anything in BeaconConfig.MinScale..MaxScale (a non-preset
        // value shows up as ONE EXTRA checked entry appended below the presets
        // -- see RefreshScaleChecks).
        _scaleMenu = new MenuItem { Header = Loc.T("Size") };
        _scaleItems = ScalePresets
            .Select(preset => (Item: new MenuItem { Header = FormatScaleLabel(preset), IsCheckable = true }, Scale: preset))
            .ToArray();
        foreach (var (item, scale) in _scaleItems)
        {
            item.Click += (_, _) => SetScale(scale);
            _scaleMenu.Items.Add(item);
        }
        RefreshScaleChecks();

        // Width of the session panel. A hand-edited width matches no preset
        // and is listed as one more, checked entry.
        var widthMenu = new MenuItem { Header = Loc.T("Panel width") };
        foreach (var w in QueueWidthPresets.Append(_cfg.QueueWidth).Distinct().OrderBy(w => w))
        {
            var label = w.ToString("0.##", CultureInfo.InvariantCulture)
                + (w == BeaconConfig.DefaultQueueWidth ? " " + Loc.T("(default)") : "");
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = w == _cfg.QueueWidth };
            item.Click += (_, _) =>
            {
                _cfg.QueueWidth = w;
                BeaconConfig.SaveQueueWidth(w);
                foreach (MenuItem other in widthMenu.Items) other.IsChecked = ReferenceEquals(other, item);
                // Queued, so the closing menu cannot dismiss the panel: it opens
                // to show the new width.
                Dispatcher.BeginInvoke(() => OpenQueue(IsVisible ? null : TrayIcon.CursorInDips(this), guide: false), DispatcherPriority.ApplicationIdle);
            };
            widthMenu.Items.Add(item);
        }

        // "Sources" submenu (v2 Phase 2 -- see docs/architecture-v2.md
        // "挂件:多源消费者"): built here once, then rebuilt in place (same
        // MenuItem instance, Items cleared/repopulated) whenever the source
        // list itself changes -- see RefreshSourcesMenu().
        _sourcesMenu = new MenuItem { Header = Loc.T("Sources") };
        RefreshSourcesMenu();

        var languageMenu = new MenuItem { Header = Loc.T("Language · 语言") };
        foreach (var (code, label) in new[] { ("auto", Loc.T("Follow Windows")), ("zh", "中文"), ("en", "English") })
        {
            var current = _cfg.Language is "zh" or "en" ? _cfg.Language : "auto";
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = code == current };
            item.Click += (_, _) => SetLanguage(code);
            languageMenu.Items.Add(item);
        }

        var openConfigItem = new MenuItem { Header = Loc.T("Open config…") };
        openConfigItem.Click += (_, _) => OpenConfig();

        var reloadConfigItem = new MenuItem { Header = Loc.T("Reload config") };
        reloadConfigItem.Click += (_, _) => ReloadConfig();

        var quitItem = new MenuItem { Header = Loc.T("Quit") };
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

        menu.Items.Add(guideItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(modeMenu);
        menu.Items.Add(trayStyleMenu);
        menu.Items.Add(_scaleMenu);
        menu.Items.Add(widthMenu);
        menu.Items.Add(_sourcesMenu);
        menu.Items.Add(languageMenu);
        menu.Items.Add(openConfigItem);
        menu.Items.Add(reloadConfigItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(quitItem);
        menu.Items.Add(new MenuItem { Header = $"Beacon {AppVersion}", IsEnabled = false });
    }

    private static string AppVersion => System.Reflection.CustomAttributeExtensions
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(MainWindow).Assembly)?.InformationalVersion ?? "";

    private void SetLanguage(string language)
    {
        _cfg.Language = language;
        BeaconConfig.SaveLanguage(language);
        Loc.Set(language);
        // Queued: the clicked item is still inside the menu being refilled.
        Dispatcher.BeginInvoke(() => FillSettingsMenu(_menu), DispatcherPriority.ApplicationIdle);
        Render();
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

    // The size multipliers the settings menu's Size submenu offers, in menu
    // order. Deliberately a short, coarse ladder (1x for the default compact
    // strip, 2x for a comfortably visible one, 5x/10x for "glanceable from
    // across the room" / a secondary display) rather than a fine-grained
    // slider -- an ambient indicator has a handful of useful sizes, not a
    // continuum. config.json still accepts any value in
    // BeaconConfig.MinScale..MaxScale for anyone who wants an in-between one.
    // internal (not private) so Program.cs's --selftest-scale can assert this
    // exact list, same precedent as ResetSharedMenuPlacement.
    internal static readonly double[] ScalePresets = { 1.0, 2.0, 5.0, 10.0 };
    private static readonly double[] QueueWidthPresets = { 300, 340, 380, BeaconConfig.DefaultQueueWidth };

    // Preset-match tolerance: a scale coming from config.json is a
    // JSON-parsed double, so an exact == against a literal preset is fragile
    // in principle (a hand-typed 2.0000000001 should still read as "2x")
    // even though a plainly-written 2 or 2.0 does compare exactly.
    private const double ScaleMatchEpsilon = 1e-9;

    // Menu label for a scale value: "1x (default)" for the default, "2x" /
    // "10x" otherwise (and "3.5x" for a hand-edited in-between value).
    // Invariant culture so the decimal separator is a "." in every locale,
    // matching how the value is written in config.json.
    private static string FormatScaleLabel(double scale) =>
        scale == 1.0
            ? "1x " + Loc.T("(default)")
            : $"{scale.ToString("0.##", CultureInfo.InvariantCulture)}x";

    // Checks whichever preset matches the active scale -- and, when none does
    // (a hand-edited config.json value like 3.5), appends ONE EXTRA entry for
    // that value, "3.5x (custom)", and checks THAT instead. So the submenu
    // always shows exactly one checkmark, on the value actually in effect: a
    // custom scale reads as a real (if temporary) fifth choice rather than as
    // "nothing is selected". It's checkable and enabled like the presets, but
    // clicking it is a deliberate no-op beyond restoring its own checkmark
    // (WPF toggles IsChecked on click) -- it's already the active value, so
    // there is nothing to apply and no reason to rewrite config.json.
    //
    // The extra entry is added/updated/removed here rather than at build time,
    // because "Reload config" can move the scale between a preset and a
    // custom value in either direction (same reason RefreshSourcesMenu
    // rebuilds instead of only re-checking).
    private void RefreshScaleChecks()
    {
        var active = BeaconConfig.NormalizeScale(_cfg.Scale);
        var matchedPreset = false;
        foreach (var (item, preset) in _scaleItems)
        {
            var isMatch = Math.Abs(preset - active) < ScaleMatchEpsilon;
            item.IsChecked = isMatch;
            matchedPreset |= isMatch;
        }

        if (matchedPreset)
        {
            if (_scaleCustomItem is not null)
            {
                _scaleMenu.Items.Remove(_scaleCustomItem);
                _scaleCustomItem = null;
            }
            return;
        }

        if (_scaleCustomItem is null)
        {
            _scaleCustomItem = new MenuItem { IsCheckable = true };
            // Re-assert the checkmark WPF just toggled off; the active scale is
            // unchanged, so nothing is applied or persisted (see this method's
            // comment). Guarded against re-entrancy by construction: the click
            // handler only ever calls back into RefreshScaleChecks, which
            // raises no events of its own.
            _scaleCustomItem.Click += (_, _) => RefreshScaleChecks();
            _scaleMenu.Items.Add(_scaleCustomItem);
        }
        _scaleCustomItem.Header = $"{FormatScaleLabel(active)} {Loc.T("(custom)")}";
        _scaleCustomItem.IsChecked = true;
    }

    // Applies live: normalizes (so a preset can never write an out-of-range
    // value), persists to config.json, refreshes the checkmarks, then
    // re-renders through ApplyScale() -- same
    // mutate-_cfg / Save* / Refresh* / Apply* shape as SetMode/SetTrayStyle.
    private void SetScale(double scale)
    {
        var s = BeaconConfig.NormalizeScale(scale);
        _cfg.Scale = s;
        BeaconConfig.SaveScale(s);
        RefreshScaleChecks();
        ApplyScale();
    }

    // Rebuilds the "Sources" submenu's items from scratch against the
    // CURRENT _cfg.Sources list (called at startup and from ReloadConfig,
    // since -- unlike Mode/Tray Style -- the number of sources isn't fixed,
    // so a config reload can add/remove entries the menu must reflect, not
    // just flip a fixed set of checkmarks). Each item's label is the
    // source's "name" (falling back to its "url" if name is blank -- see
    // SourceLabel), checkable, checked = currently enabled. A click toggles
    // Enabled in place on the SAME SourceConfig instance _cfg.Sources
    // holds -- so the very next poll tick already honors it (see
    // PollAsync/HttpSourcePoller) -- persists it via
    // BeaconConfig.SaveSourceEnabled, and fires an immediate poll for
    // faster visual feedback (same fire-and-forget contract as
    // ReloadConfig's own trailing poll).
    private void RefreshSourcesMenu()
    {
        _sourcesMenu.Items.Clear();
        _sourceMenuItemsByUrl.Clear();

        if (_cfg.Sources.Count == 0)
        {
            _sourcesMenu.Items.Add(new MenuItem { Header = Loc.T("No sources configured"), IsEnabled = false });
            return;
        }

        foreach (var src in _cfg.Sources)
        {
            var item = new MenuItem { Header = SourceLabel(src), IsCheckable = true, IsChecked = src.Enabled };
            item.Click += (_, _) => ToggleSource(src, item);
            _sourcesMenu.Items.Add(item);
            // Keyed by url (see BorderHealthState/SourceHealthInput.Key --
            // url is the same reliable join key BeaconConfig.
            // SaveSourceEnabled already uses, since it's the one field
            // HttpSourcePoller actually requires to be non-empty) so
            // UpdateSourcesMenuHealth can find this item again on every
            // poll tick without rebuilding the whole submenu.
            if (!string.IsNullOrWhiteSpace(src.Url)) _sourceMenuItemsByUrl[src.Url] = item;
        }
    }

    // Updates each Sources submenu item's header with a per-source health
    // glyph (v2 wrap-up Pass C -- see docs/lamp-semantics.md "Widget border
    // health"): ✓ reachable, ⏱ timing out (failing, not yet past the
    // debounce threshold), ✗ down (debounced/committed), plus a
    // last-success age. A disabled source gets no glyph at all (see
    // BorderHealthState -- a disabled source is never "down"). Called every
    // poll tick in multi-source (HTTP) mode only -- see PollAsync; local-dir
    // mode has no `sources` list, so there's nothing here to update (the
    // border itself is that mode's single-implicit-source health signal --
    // see docs/lamp-semantics.md for that documented trade-off).
    private void UpdateSourcesMenuHealth(IReadOnlyList<SourceHealthSnapshot> perSource)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var snap in perSource)
        {
            if (!_sourceMenuItemsByUrl.TryGetValue(snap.Key, out var item)) continue;
            var src = _cfg.Sources.FirstOrDefault(s => string.Equals(s.Url, snap.Key, StringComparison.Ordinal));
            if (src is null) continue;

            var glyph = !snap.Enabled ? "" : snap.CommittedDown ? "✗ " : snap.TimingOut ? "⏱ " : "✓ ";
            var ageSuffix = snap.LastSuccess.HasValue ? $" ({FormatAge(now - snap.LastSuccess.Value)}{(Loc.Chinese ? "" : " ")}{Loc.T("ago")})" : "";
            item.Header = $"{glyph}{SourceLabel(src)}{ageSuffix}";
        }
    }

    // Compact "3s"/"2m"/"1h" age formatter for the Sources submenu's
    // last-success suffix -- never needs sub-second precision (polls are
    // seconds apart at the fastest configured poll_interval_ms), so this
    // stays a simple 3-bucket formatter rather than pulling in a
    // full duration-formatting dependency for one menu label.
    private static string FormatAge(TimeSpan age)
    {
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        if (age.TotalMinutes < 1) return $"{(int)age.TotalSeconds}{Loc.T("s")}";
        if (age.TotalHours < 1) return $"{(int)age.TotalMinutes}{Loc.T("m")}";
        return $"{(int)age.TotalHours}{Loc.T("h")}";
    }

    private static string SourceLabel(SourceConfig src)
    {
        if (!string.IsNullOrWhiteSpace(src.Name)) return src.Name;
        return string.IsNullOrWhiteSpace(src.Url) ? Loc.T("(unnamed source)") : src.Url;
    }

    private void ToggleSource(SourceConfig src, MenuItem item)
    {
        src.Enabled = !src.Enabled;
        item.IsChecked = src.Enabled;
        BeaconConfig.SaveSourceEnabled(src.Url, src.Enabled);
        _ = PollAsync(); // fire-and-forget: PollAsync never throws (see its own contract)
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
        Loc.Set(_cfg.Language);

        var hold = TimeSpan.FromMilliseconds(Math.Max(0, _cfg.DebounceMs));
        _redDeb.Hold = hold;
        _amberDeb.Hold = hold;
        _greenDeb.Hold = hold;
        _pollTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(250, _cfg.PollIntervalMs));
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(150, _cfg.BlinkIntervalMs));

        ApplyBackgroundOpacity();
        ApplyBorder();
        // Picks up a hand-edited "scale" on reload (and re-clamps the window
        // onto the work area if it grew) -- see ApplyScale.
        ApplyScale();
        // Checks, sources and language all come from _cfg; queued as in SetLanguage.
        Dispatcher.BeginInvoke(() => FillSettingsMenu(_menu), DispatcherPriority.ApplicationIdle);
        ApplyMode();
        _ = PollAsync(); // fire-and-forget: PollAsync never throws (see its own contract)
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
            _tray ??= new TrayIcon(this, _menu, p => ToggleQueue(p));
            _tray.UpdateState(_redDeb.Committed, _amberDeb.Committed, _greenDeb.Committed, _blinkPhaseOn, _cfg, TrayText);
            _tray.Show();
        }
        else
        {
            _tray?.Hide();
        }
    }

    // Re-entrancy guard: an HTTP-sources poll (PollAsync's "await
    // HttpSourcePoller.FetchAllAsync" branch) can, in principle, take longer
    // than poll_interval_ms (a slow/hanging source, before its own
    // HttpClient.Timeout trips) -- without this guard, the DispatcherTimer
    // could fire a second overlapping PollAsync while the first is still
    // awaiting a source. Local-dir mode never awaits anything, so this is a
    // no-op there in practice, but the guard is unconditional/cheap either way.
    private bool _polling;

    // v2 Phase 1 (see docs/architecture-v2.md): if `sources` is configured,
    // poll every HTTP source and merge (multi-source mode); otherwise fall
    // back to the original local-dir read (SessionStore.Load against
    // BeaconConfig.SessionsDir) -- completely unchanged from v1. This is the
    // "local-dir source mode is a still-supported fallback" contract.
    private async Task PollAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var now = DateTimeOffset.UtcNow;
            List<SessionRecord> sessions;
            var multiSource = _cfg.Sources.Count > 0;
            List<SourceHealthInput> healthInputs;

            if (multiSource)
            {
                var fetchResults = await HttpSourcePoller.FetchAllAsync(_cfg.Sources).ConfigureAwait(true);
                var merged = HttpSourcePoller.Merge(fetchResults);
                // Same drop_minutes cutoff as local-dir mode, but WITHOUT
                // deletion -- an HTTP source's underlying files are never
                // this widget's to clean up (see SessionStore.FilterFresh).
                sessions = SessionStore.FilterFresh(merged, now, _cfg);
                // Border-health input (v2 wrap-up Pass C): one entry per
                // configured source, keyed by url -- see
                // BorderHealthState.Update and SourceFetchResult's own
                // per-source degrade contract (Ok=false, never throws).
                healthInputs = fetchResults
                    .Select(r => new SourceHealthInput
                    {
                        Key = r.Url,
                        Name = string.IsNullOrWhiteSpace(r.Name) ? r.Url : r.Name,
                        Enabled = r.Enabled,
                        Ok = r.Ok,
                    })
                    .ToList();
            }
            else
            {
                sessions = SessionStore.Load(BeaconConfig.SessionsDir, now, _cfg, deleteExpired: true, out var localOk);
                // Local-dir mode has no `sources` list -- the single
                // implicit local source's health is the directory read's
                // own success/failure (see SessionStore.Load's `out ok`
                // and docs/lamp-semantics.md "Widget border health").
                healthInputs = new List<SourceHealthInput>
                {
                    new() { Key = BorderHealthState.LocalSourceKey, Name = "local session directory", Enabled = true, Ok = localOk },
                };
            }

            var borderResult = _borderHealth.Update(healthInputs, now, _cfg);
            _borderTreatment = borderResult.Treatment;
            _anyHealthySource = borderResult.AnyHealthySource;
            if (multiSource) UpdateSourcesMenuHealth(borderResult.Sources);

            var result = LampReducer.Reduce(sessions, now, _cfg,
                // The prefix only helps when some session is elsewhere.
                tagHostSource: multiSource && sessions.Any(s => !string.Equals(s.Host, Environment.MachineName, StringComparison.OrdinalIgnoreCase)));

            // Snapshot the COMMITTED (rendered) lamp state from before this
            // poll's debounce update -- LampEffectsState needs both sides of
            // the transition to tell "just turned on" (entry-pulse) apart
            // from "already was on" (green-pulse's own guard) -- see
            // LampEffectsState.Update.
            var previousSnapshot = new LampsSnapshot(_redDeb.Committed, _amberDeb.Committed, _greenDeb.Committed);

            _redDeb.Update(result.Red, now);
            _amberDeb.Update(result.Amber, now);
            _greenDeb.Update(result.Green, now);

            var currentSnapshot = new LampsSnapshot(_redDeb.Committed, _amberDeb.Committed, _greenDeb.Committed);
            var effects = _effects.Update(sessions, previousSnapshot, currentSnapshot, now, _cfg);
            _redEscalated = effects.RedEscalated;
            if (effects.GreenPulse || effects.EntryPulseGreen) TriggerGreenAckPulse();

            // Context label tracks the raw (pre-debounce) priority pick; any
            // mismatch during a brief debounce hold is momentary and self-heals
            // within debounce_ms.
            _contextLabel = result.ContextLabel;
            _pick = result.Pick;
            _sessions = sessions;
            if (_queue?.IsVisible == true) RefreshQueue();

            Render();
        }
        finally
        {
            _polling = false;
        }
    }

    private QueueWindow? _queue;
    private List<SessionRecord> _sessions = new();

    // anchor: a screen point in DIPs (the tray click), or null for the strip.
    internal void ToggleQueue(Point? anchor)
    {
        if (_queue?.IsVisible == true) { _queue.Dismiss(); return; }
        if (_queue is not null && (DateTime.UtcNow - _queue.HiddenAt).TotalMilliseconds < 400) return;
        OpenQueue(anchor, guide: false);
    }

    // The menu's "Lamp guide": the same window with the guide unfolded. With
    // no strip on screen it opens at the cursor.
    private void ShowGuide() => OpenQueue(IsVisible ? null : TrayIcon.CursorInDips(this), guide: true);

    private void OpenQueue(Point? anchor, bool guide)
    {
        try
        {
            _queue ??= new QueueWindow(rec =>
            {
                _ = PaneJumper.JumpAsync(rec); // never throws
                _queue?.Dismiss();
            });
            _queue.Width = _cfg.QueueWidth;
            RefreshQueue();
            _queue.SetGuide(guide, _cfg);
            var wa = SystemParameters.WorkArea;
            var x = anchor?.X ?? Left;
            var y = anchor?.Y ?? Top + Height + 6;
            _queue.OpensUpward = y + _queue.Height > wa.Bottom;
            if (_queue.OpensUpward) y = (anchor?.Y ?? Top) - _queue.Height - 6;
            _queue.Left = Math.Max(wa.Left, Math.Min(x, wa.Right - _queue.Width));
            _queue.Top = Math.Max(wa.Top, y);
            _queue.Show();
            _queue.Activate();
        }
        catch { /* never crash the widget over the queue */ }
    }

    private void RefreshQueue() =>
        _queue?.SetRows(AttentionQueue.Build(_sessions, DateTimeOffset.UtcNow, Environment.MachineName), _cfg);

    private void Render()
    {
        SetDot(_redDot, _redDeb.Committed, _cfg.Colors.Red, _redEscalated);
        SetDot(_amberDot, _amberDeb.Committed, _cfg.Colors.Amber);
        SetDot(_greenDot, _greenDeb.Committed, _cfg.Colors.Green);
        ApplyWorkingEffect();
        ApplyIdleHeartbeat();
        ApplyBorderHealth(_borderTreatment);

        _tip.Update(_pick, _sessions.Count);

        _tray?.UpdateState(_redDeb.Committed, _amberDeb.Committed, _greenDeb.Committed, _blinkPhaseOn, _cfg, TrayText, _redEscalated);
    }

    // Governs the green ("working") lamp's solid|pulse rendering -- see
    // working_effect in BeaconConfig. Amber (now fed by "bg_done") never
    // takes a pulse option; its Off/Blink/Solid states are the whole story.
    private void ApplyWorkingEffect()
    {
        // While a green ack-pulse (green-pulse / entry-pulse -- see
        // TriggerGreenAckPulse) is playing, it owns the green dot's Opacity;
        // stepping aside here means the two never fight over the same
        // DependencyProperty. The ack pulse's own Completed handler calls
        // this method again once it's done, to (re)apply whatever steady
        // state (solid or continuous breathing) actually belongs now.
        if (_greenAckPulsing) return;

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

    // Shared brief (~3x) pulse animation behind BOTH green-pulse (config
    // green_pulse_on_update -- a working session's ts advanced without
    // changing the lamp color) and entry-pulse (config entry_pulse -- green
    // just turned on): see docs/lamp-semantics.md "Green-pulse" /
    // "Entry-pulse". A fresh animation instance every call (rather than one
    // shared/static instance) since Completed handlers are attached
    // per-call and would otherwise accumulate across repeated triggers.
    // Re-entrant-safe: a trigger that arrives while one is already playing
    // is dropped rather than restarting/stacking a second pulse (subtle,
    // non-distracting per the design brief -- restacking would just look
    // like flickering).
    private static DoubleAnimation NewGreenAckPulseAnimation() => new(1.0, 0.3, TimeSpan.FromMilliseconds(220))
    {
        AutoReverse = true,
        RepeatBehavior = new RepeatBehavior(3),
        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
    };

    private void TriggerGreenAckPulse()
    {
        if (_greenAckPulsing) return;
        _greenAckPulsing = true;

        // BeginAnimation on the same DependencyProperty always wins with
        // the most recent call, so this would get silently replaced anyway
        // -- stopping the continuous working_effect="pulse" animation
        // explicitly first just keeps intent clear at the call site.
        _greenDot.BeginAnimation(UIElement.OpacityProperty, null);

        var anim = NewGreenAckPulseAnimation();
        anim.Completed += (_, _) =>
        {
            _greenAckPulsing = false;
            _greenDot.BeginAnimation(UIElement.OpacityProperty, null);
            _greenDot.Opacity = 1;
            ApplyWorkingEffect(); // resume solid, or the continuous breathing pulse, whichever cfg wants now
        };
        _greenDot.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    // Idle-heartbeat (config idle_heartbeat, default true -- see
    // docs/lamp-semantics.md "Idle heartbeat"): when every lamp is off, a
    // faint/slow breathing animation across all 3 (off-colored) dots shows
    // the widget itself is alive, not frozen/crashed. Deliberately fainter
    // (1.0 -> 0.65, vs working_effect="pulse"'s 1.0 -> 0.35) and slower (4s
    // per half-cycle, vs 1.4s) than any real lamp effect, so it's never
    // mistaken for activity. Floating widget only -- see BeaconConfig's
    // IdleHeartbeat field comment for why the tray doesn't get this too.
    // Mutually exclusive with ApplyWorkingEffect()/TriggerGreenAckPulse() by
    // construction: this only ever applies when green is Off, and those
    // only ever apply when green is lit.
    private static DoubleAnimation NewIdleHeartbeatAnimation() => new(1.0, 0.65, TimeSpan.FromSeconds(4.0))
    {
        AutoReverse = true,
        RepeatBehavior = RepeatBehavior.Forever,
        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
    };

    private void ApplyIdleHeartbeat()
    {
        var current = new LampsSnapshot(_redDeb.Committed, _amberDeb.Committed, _greenDeb.Committed);
        // v2 wrap-up Pass C idle-heartbeat coupling fix: gated on
        // _anyHealthySource (refreshed once per poll -- see PollAsync) so
        // an all-enabled-sources-down widget never gets this reassuring
        // "all calm" pulse, even though every lamp being off looks
        // identical either way -- see LampEffectsState.ShouldShowIdleHeartbeat.
        var want = LampEffectsState.ShouldShowIdleHeartbeat(current, _cfg, _anyHealthySource);

        if (want && !_idleHeartbeatActive)
        {
            _idleHeartbeatActive = true;
            foreach (var dot in new[] { _redDot, _amberDot, _greenDot })
            {
                dot.BeginAnimation(UIElement.OpacityProperty, NewIdleHeartbeatAnimation());
            }
        }
        else if (!want && _idleHeartbeatActive)
        {
            _idleHeartbeatActive = false;
            foreach (var dot in new[] { _redDot, _amberDot, _greenDot })
            {
                dot.BeginAnimation(UIElement.OpacityProperty, null);
                dot.Opacity = 1;
            }
        }
    }

    private void SetDot(Ellipse dot, LampEffect effect, string onHex, bool escalated = false)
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
        // Red-escalation (config red_escalate_minutes -- see
        // docs/lamp-semantics.md "Red-escalation"): the "on" phase of an
        // escalated lamp renders brighter than its configured color; the
        // "off" phase (and every other lamp) is unaffected.
        var effectiveOnHex = escalated ? BeaconConfig.Brighten(onHex) : onHex;
        var hex = lit ? effectiveOnHex : offHex;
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
