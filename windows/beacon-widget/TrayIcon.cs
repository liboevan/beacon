using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Beacon;

// System-tray (notification area) surface: either one mini 3-lamp icon
// ("combined", the original/default look) or three independent, full-size
// single-lamp icons ("separate" -- see "tray_style" in BeaconConfig and
// docs/lamp-semantics.md "Tray style: combined / separate"), kept
// live-updated to mirror the floating widget's
// lamp state. Implemented directly against Shell_NotifyIcon (raw Win32
// P/Invoke) rather than System.Windows.Forms.NotifyIcon, specifically to
// avoid adding <UseWindowsForms> to the csproj -- that SDK toggle
// auto-generates a `global using System.Windows.Forms;` alongside this
// project's existing `global using System.Windows;` (from UseWPF), and both
// namespaces define an `Application` type, which would make every existing
// unqualified `Application` reference in Program.cs/MainWindow.cs an
// ambiguous-symbol build error. Staying WPF + Win32-interop only avoids that
// class of regression entirely.
//
// The right-click menu is the *same* WPF ContextMenu instance the floating
// widget uses (see MainWindow's BuildSettingsMenu) -- shown here via
// PlacementMode.AbsolutePoint at the current cursor position rather than
// attached to a visible element, since a tray icon has no WPF visual of its
// own to anchor a ContextMenu to. Every icon this class manages (whether
// just one, in "combined" style, or three, in "separate" style) shares the
// same hwnd and the same WM_TRAYICON callback message, so right-clicking
// *any* of them routes through the identical WndProc -> ShowMenuAtCursor
// path below -- which of the (possibly several) icons was actually clicked
// never matters: a right-click opens the one shared menu at the cursor, a
// left-click opens the attention queue.
public sealed class TrayIcon : IDisposable
{
    private const int WM_TRAYICON = 0x8000 + 1; // WM_APP + 1, our custom callback message
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_CONTEXTMENU = 0x007B;

    private const int NIM_ADD = 0x00000000;
    private const int NIM_MODIFY = 0x00000001;
    private const int NIM_DELETE = 0x00000002;

    private const int NIF_MESSAGE = 0x00000001;
    private const int NIF_ICON = 0x00000002;
    private const int NIF_TIP = 0x00000004;
    private const int NIF_GUID = 0x00000020;

    // Fixed icon-slot ids. Styles are mutually exclusive at any given
    // moment (see UpdateState), so ID_COMBINED and ID_RED intentionally
    // share the value 1 -- only one of them is ever actually installed via
    // Shell_NotifyIcon at a time, and a style switch always NIM_DELETEs the
    // old slot(s) before the new slot(s) with a reused id are NIM_ADDed
    // (see TeardownSlots), so there is never a moment where two different
    // logical icons contend for the same Shell-visible id. These ids are
    // now only used for the struct's uID field and FindSlot() lookups --
    // Shell-visible *identity* is the fixed GUIDs below (see NIF_GUID).
    private const int ID_COMBINED = 1;
    private const int ID_RED = 1;
    private const int ID_AMBER = 2;
    private const int ID_GREEN = 3;

    // Fixed, hardcoded per-icon GUIDs -- Shell_NotifyIcon's stable-identity
    // mechanism (NIF_GUID / guidItem), used instead of the default
    // (hwnd, uID) identity. (hwnd, uID) breaks across restarts because this
    // app's hwnd is a brand-new, unpredictable value every launch
    // (WindowInteropHelper creates a fresh top-level window each run), so
    // without a fixed identity, Windows Explorer sees every restart's
    // icon(s) as entirely new and re-places them from scratch -- shuffling
    // red/amber/green order and position in the tray each time. A
    // hardcoded GUID instead tells Explorer "this is the same icon as last
    // time", which is what
    // lets it preserve that icon's taskbar position across restarts. One
    // constant per logical icon (3 for "separate", 1 for "combined" -- see
    // BuildSlots()); never reused across logical icons, and never changed
    // once shipped (changing a GUID here would just reset that one icon's
    // remembered position, same as if the feature were brand new). Per
    // NIF_GUID's documented semantics, this identity is also bound to the
    // exe's file path -- stable here since Beacon's installed exe lives at
    // a fixed path (see docs/lamp-semantics.md "Widget rendering — design
    // decisions"). This only stops the
    // *involuntary* restart shuffle; a user who manually drags an icon to a
    // different tray position keeps making that choice themselves.
    private static readonly Guid GUID_RED = new("d6a1f0d2-3b6d-4b8b-9f2a-7c9a1b2c3d01");
    private static readonly Guid GUID_AMBER = new("d6a1f0d2-3b6d-4b8b-9f2a-7c9a1b2c3d02");
    private static readonly Guid GUID_GREEN = new("d6a1f0d2-3b6d-4b8b-9f2a-7c9a1b2c3d03");
    private static readonly Guid GUID_COMBINED = new("d6a1f0d2-3b6d-4b8b-9f2a-7c9a1b2c3d00");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(
        byte[] pbIconBits, int cbIconBits, bool fIcon, int dwVersion,
        int cxDesired, int cyDesired, int uFlags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    // One tray-visible icon this class manages: its Shell_NotifyIcon id,
    // its currently-installed HICON (owned -- must be DestroyIcon'd when
    // replaced or torn down), whether NIM_ADD has actually been called for
    // it yet (vs. only rendered-and-pending, e.g. before the first Show()),
    // and the signature of what's currently rendered (to skip redundant
    // redraws/NIM_MODIFY calls).
    private sealed class Slot
    {
        public int Id;
        public Guid Guid;
        public IntPtr HIcon;
        public bool Added;
        public object? LastSignature;
    }

    private readonly Window _owner;
    private readonly ContextMenu _menu;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private readonly Action<Point> _onLeftClick;

    // Empty until the first UpdateState() call builds the slot list for
    // whatever style is current -- see BuildSlots(). Show()/Hide() only
    // add/remove whatever's already in this list; they never decide how
    // many slots should exist.
    private List<Slot> _slots = new();
    private string _style = ""; // deliberately not a valid style -- forces BuildSlots() on the very first UpdateState() call

    public TrayIcon(Window owner, ContextMenu menu, Action<Point> onLeftClick)
    {
        _onLeftClick = onLeftClick;
        _owner = owner;
        _menu = menu;

        // Requires owner to already have a live Win32 handle (MainWindow
        // guarantees this via WindowInteropHelper.EnsureHandle() before
        // constructing a TrayIcon, in every mode -- including tray-only,
        // where the window itself is never shown).
        _hwnd = new WindowInteropHelper(owner).Handle;
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_TRAYICON) return IntPtr.Zero;

        // wParam carries which icon id fired this -- deliberately unused:
        // every icon this class manages behaves the same,
        // so which one was clicked never changes the outcome.
        var mouseMsg = lParam.ToInt32();
        if (mouseMsg == WM_RBUTTONUP || mouseMsg == WM_CONTEXTMENU)
        {
            ShowMenuAtCursor();
            handled = true;
        }
        else if (mouseMsg == WM_LBUTTONUP)
        {
            if (CursorInDips() is { } p) _onLeftClick(p);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ShowMenuAtCursor()
    {
        try { SetForegroundWindow(_hwnd); } catch { /* best-effort */ }
        if (CursorInDips() is not { } dipPoint) return;

        _menu.Placement = PlacementMode.AbsolutePoint;
        _menu.PlacementTarget = _owner;
        _menu.HorizontalOffset = dipPoint.X;
        _menu.VerticalOffset = dipPoint.Y;
        _menu.IsOpen = true;
    }

    private Point? CursorInDips() => CursorInDips(_hwndSource);

    internal static Point? CursorInDips(Window w) => CursorInDips(PresentationSource.FromVisual(w));

    private static Point? CursorInDips(PresentationSource? source)
    {
        if (!GetCursorPos(out var pt)) return null;

        // GetCursorPos returns physical screen pixels, but Popup
        // HorizontalOffset/VerticalOffset for AbsolutePoint are interpreted
        // in device-independent units (DIPs). At 100% DPI those are the same
        // number, which is why this worked before -- at any other scale
        // (e.g. 125%/150%) feeding raw physical pixels in directly places
        // the menu off by the scale factor, which can push it far enough
        // off-screen that WPF's own on-screen clamping makes it always land
        // in the same corner instead of at the cursor. Convert through the
        // owning HwndSource's device->DIP transform (per-monitor, so this
        // stays correct if the widget is ever on a non-primary monitor with
        // a different scale) before handing the point to the Popup.
        var dipPoint = new Point(pt.X, pt.Y);
        if (source?.CompositionTarget is { } target)
        {
            try { dipPoint = target.TransformFromDevice.Transform(dipPoint); }
            catch { /* best-effort -- fall back to raw pixel coords */ }
        }
        return dipPoint;
    }

    // uFlags always carries NIF_GUID as its base -- every add/modify/delete
    // this class issues identifies its icon by the fixed guid, not (hwnd,
    // uID); see the GUID constants above. Callers OR in whatever additional
    // flags that specific call needs (NIF_ICON/NIF_MESSAGE/NIF_TIP etc.)
    // rather than overwriting uFlags outright.
    private NOTIFYICONDATA NewData(int id, Guid guid) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = id,
        uFlags = NIF_GUID,
        guidItem = guid,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
    };

    // Adds (NIM_ADD) every slot in the current list that isn't already
    // installed. Safe to call repeatedly -- MainWindow.ApplyMode() calls
    // this on every mode switch; already-added slots are skipped.
    public void Show()
    {
        foreach (var slot in _slots)
        {
            if (slot.Added) continue;
            var data = NewData(slot.Id, slot.Guid);
            data.uFlags |= NIF_ICON | NIF_MESSAGE | NIF_TIP;
            data.uCallbackMessage = WM_TRAYICON;
            data.hIcon = slot.HIcon;
            data.szTip = "Beacon";

            bool added;
            try { added = Shell_NotifyIcon(NIM_ADD, ref data); } catch { added = false; }

            if (!added)
            {
                // Stale-GUID retry: NIM_ADD fails if this guid is already
                // registered with the shell -- which happens if a prior
                // Beacon instance died (crash/kill) without reaching
                // Dispose()/TeardownSlots() to NIM_DELETE it first. Since
                // the guid is fixed and hardcoded (see the GUID constants
                // above), that leftover registration would otherwise block
                // this instance from ever adding its own icon under the
                // same identity. Explicitly delete whatever's registered
                // under this guid (harmless no-op via NIM_DELETE if there
                // was nothing to delete) and retry NIM_ADD exactly once. If
                // it still fails, give up silently -- same best-effort
                // posture as every other Shell_NotifyIcon call in this
                // class -- rather than looping or surfacing an error.
                try
                {
                    var deleteData = NewData(slot.Id, slot.Guid);
                    Shell_NotifyIcon(NIM_DELETE, ref deleteData);
                }
                catch { /* best-effort */ }

                try { added = Shell_NotifyIcon(NIM_ADD, ref data); } catch { added = false; }
            }

            slot.Added = added;
        }
    }

    // Removes (NIM_DELETE) every currently-installed slot, without
    // discarding the slot list or destroying its icons -- used when hiding
    // the tray surface (mode switched away from tray/both). The icons
    // themselves stay cached so switching back to tray/both re-shows the
    // exact last-rendered state immediately, before the next poll tick.
    public void Hide()
    {
        foreach (var slot in _slots)
        {
            if (!slot.Added) continue;
            var data = NewData(slot.Id, slot.Guid);
            try { Shell_NotifyIcon(NIM_DELETE, ref data); } catch { /* best-effort */ }
            slot.Added = false;
        }
    }

    // Redraws the tray surface only when something actually changed
    // (color/effect/blink-phase/tooltip/style), and rebuilds the slot list
    // whenever cfg.TrayStyle differs from what's currently installed --
    // tearing down (NIM_DELETE + DestroyIcon) every old slot first, so
    // switching combined<->separate live (from the settings menu, or a
    // config reload) never leaks a tray icon. The caller (MainWindow) always
    // calls Show() again right after this, which re-adds whatever slots this
    // just (re)built -- see ApplyMode()/Render().
    // redEscalated (v2 polish -- see docs/lamp-semantics.md
    // "Red-escalation"): the red lamp's "on" phase renders brighter
    // (BeaconConfig.Brighten) once the currently-waiting session has been
    // red for at least red_escalate_minutes. Defaults to false so any other
    // (hypothetical future) caller not passing it renders exactly as
    // before this feature existed.
    public void UpdateState(LampEffect red, LampEffect amber, LampEffect green, bool blinkPhaseOn, BeaconConfig cfg, string tooltip, bool redEscalated = false)
    {
        var style = cfg.TrayStyle == "separate" ? "separate" : "combined";
        if (!string.Equals(style, _style, StringComparison.Ordinal))
        {
            TeardownSlots();
            _style = style;
            _slots = BuildSlots(style);
        }

        var redOnHex = redEscalated ? BeaconConfig.Brighten(cfg.Colors.Red) : cfg.Colors.Red;

        if (style == "separate")
        {
            UpdateSlot(FindSlot(ID_RED), red, blinkPhaseOn, redOnHex, ResolveSeparateOffHex(cfg, cfg.Colors.Red), tooltip);
            UpdateSlot(FindSlot(ID_AMBER), amber, blinkPhaseOn, cfg.Colors.Amber, ResolveSeparateOffHex(cfg, cfg.Colors.Amber), tooltip);
            UpdateSlot(FindSlot(ID_GREEN), green, blinkPhaseOn, cfg.Colors.Green, ResolveSeparateOffHex(cfg, cfg.Colors.Green), tooltip);
        }
        else
        {
            UpdateCombinedSlot(FindSlot(ID_COMBINED), red, amber, green, blinkPhaseOn, cfg, tooltip, redOnHex);
        }
    }

    // Separate-tray-only off-tint brighten -- the same shape of fix as
    // ResolveCombinedOffHex below, for a different root cause. The shared
    // tinted-off factor (BeaconConfig.Darken's default 0.40, used by the
    // floating widget) was tuned against a lamp rendered directly at its
    // own DIP size (MainWindow.SetDot). The "separate" style's lamp still
    // keeps its own backing plate (see RenderSingleLampPng/HousingBrush --
    // it does NOT have combined's backing-loss problem, so this is not the
    // same fix as ResolveCombinedOffHex), but it is rendered into a 32x32
    // HICON that Windows itself then downscales again to the small size it
    // actually displays notification-area icons at (commonly 16x16) -- a
    // second, tray-specific compression step neither the widget nor a
    // side-by-side dump at native 32px size goes through. At the default
    // 0.40 factor, dark red (~#5C1E18) and dark amber (~#613E07) are close
    // enough in RGB (similar red channel, low shared luminance) that this
    // extra downscale reads them as near-identical muddy brown once they
    // hit that final small size, even though each is still a distinct
    // (if dim) hue at 32px. A brighter factor keeps each hue legible after
    // that downscale without changing what "off" means anywhere else, and
    // without diverging from the widget's own off *look* -- same hue
    // family per lamp, just brighter enough to survive being displayed
    // small. Verified via a Pillow-based swatch dump (dot + backing +
    // ring, rendered at 32px and then downscaled to 16px, red vs. amber
    // vs. green compared side by side) rather than guessed -- see the
    // fix's PR/commit notes for the actual comparison. Lands on the same
    // factor already tuned for the combined icon (0.55) -- coincidence of
    // two independently-tuned legibility floors landing in the same place,
    // not a reused constant -- kept as its own named constant/method so a
    // future change to one is never accidentally coupled to the other.
    // Scoped to the separate tray style only -- the floating widget and
    // the combined icon are untouched.
    private const double SeparateOffDarkenFactor = 0.55;

    private static string ResolveSeparateOffHex(BeaconConfig cfg, string onHex) =>
        string.Equals(cfg.OffStyle, "tinted", StringComparison.OrdinalIgnoreCase)
            ? BeaconConfig.Darken(onHex, SeparateOffDarkenFactor)
            : cfg.Colors.Off;

    // "separate" style's list order is also the NIM_ADD order (see Show()),
    // so it's deliberately Red, Amber, Green -- matching the floating
    // widget's left-to-right lamp order and the "combined" mini-icon's own
    // draw order (see RenderCombinedPng). This guarantees the *add* order
    // only: Windows lets a user manually drag-reorder separate tray icons
    // afterward, which this class has no way to observe or prevent.
    private static List<Slot> BuildSlots(string style) => style == "separate"
        ? new List<Slot> { new() { Id = ID_RED, Guid = GUID_RED }, new() { Id = ID_AMBER, Guid = GUID_AMBER }, new() { Id = ID_GREEN, Guid = GUID_GREEN } }
        : new List<Slot> { new() { Id = ID_COMBINED, Guid = GUID_COMBINED } };

    private Slot FindSlot(int id) => _slots.First(s => s.Id == id);

    // Tears down every slot currently in the list: NIM_DELETE if installed,
    // then DestroyIcon on its HICON if one was ever rendered, then clears
    // the list. Called on every style switch (before rebuilding for the new
    // style) and from Dispose() (quit / mode change away from tray
    // entirely) -- the one chokepoint that guarantees no tray icon or GDI
    // icon handle is ever left dangling.
    private void TeardownSlots()
    {
        foreach (var slot in _slots)
        {
            if (slot.Added)
            {
                var data = NewData(slot.Id, slot.Guid);
                try { Shell_NotifyIcon(NIM_DELETE, ref data); } catch { /* best-effort */ }
                slot.Added = false;
            }
            if (slot.HIcon != IntPtr.Zero)
            {
                try { DestroyIcon(slot.HIcon); } catch { /* best-effort */ }
                slot.HIcon = IntPtr.Zero;
            }
        }
        _slots.Clear();
    }

    private void UpdateCombinedSlot(Slot slot, LampEffect red, LampEffect amber, LampEffect green, bool blinkPhaseOn, BeaconConfig cfg, string tooltip, string redOnHex)
    {
        var signature = (red, amber, green, blinkPhaseOn, redOnHex, cfg.Colors.Amber, cfg.Colors.Green, cfg.Colors.Off, cfg.OffStyle, tooltip);
        if (slot.Added && signature.Equals(slot.LastSignature)) return;
        slot.LastSignature = signature;

        byte[] png;
        try { png = RenderCombinedPng(cfg, red, amber, green, blinkPhaseOn, redOnHex); }
        catch { return; } // best-effort -- keep whatever icon is currently installed

        InstallIcon(slot, png, tooltip);
    }

    private void UpdateSlot(Slot slot, LampEffect effect, bool blinkPhaseOn, string onHex, string offHex, string tooltip)
    {
        var signature = (effect, blinkPhaseOn, onHex, offHex, tooltip);
        if (slot.Added && signature.Equals(slot.LastSignature)) return;
        slot.LastSignature = signature;

        byte[] png;
        try { png = RenderSingleLampPng(effect, blinkPhaseOn, onHex, offHex); }
        catch { return; } // best-effort -- keep whatever icon is currently installed

        InstallIcon(slot, png, tooltip);
    }

    // Shared install path for both combined and separate slots: creates
    // the HICON from the freshly rendered PNG, NIM_MODIFYs it in if the
    // slot's already on the tray, then destroys whatever icon it replaced
    // -- never leaks a GDI icon handle across a redraw.
    private void InstallIcon(Slot slot, byte[] png, string tooltip)
    {
        var newIcon = CreateIconFromResourceEx(png, png.Length, true, 0x00030000, 32, 32, 0);
        if (newIcon == IntPtr.Zero) return;

        var oldIcon = slot.HIcon;
        slot.HIcon = newIcon;

        if (slot.Added)
        {
            var data = NewData(slot.Id, slot.Guid);
            data.uFlags |= NIF_ICON | NIF_TIP;
            data.hIcon = slot.HIcon;
            data.szTip = tooltip.Length > 127 ? tooltip[..127] : tooltip;
            try { Shell_NotifyIcon(NIM_MODIFY, ref data); } catch { /* best-effort */ }
        }

        if (oldIcon != IntPtr.Zero)
        {
            try { DestroyIcon(oldIcon); } catch { /* best-effort */ }
        }
    }

    // Tray-off-lamp contrast fix: on the floating widget, a tinted-off lamp
    // (dark red/amber) sits on the housing's own near-black backplate and
    // has a bezel ring (MainWindow.MakeDot's Stroke), so it stays legible.
    // Without this fix, the tray icon has neither -- it renders its dots
    // directly on the 32px canvas's transparent background, which Windows
    // then composites straight onto the taskbar. On a dark taskbar (the
    // common case), a dark tinted-off red/amber dot all but vanishes into it.
    // Green was never a problem since "lit" is always bright.
    //
    // Fix, mirroring the widget's own two-part contrast fix (HousingBrush +
    // LampRingBrush in MainWindow.cs): paint a small dark rounded "housing"
    // backing behind the lamp(s) first, then give every lamp the same
    // bezel-ring stroke the widget uses. That gives the tray surface a
    // defined background of its own -- independent of whatever's behind the
    // taskbar icon tray -- so the off-tint's hue reads instead of blending
    // into an arbitrary taskbar color.
    //
    // "separate" style (RenderSingleLampPng) still uses this exact backing +
    // ring fix unchanged -- one lamp per 32px icon has plenty of room for a
    // full backing disc, and it reads well there. (Its off-tint *color* has
    // since been separately tuned -- see ResolveSeparateOffHex above -- but
    // that's an unrelated fix for an unrelated problem: small-icon downscale
    // muddying, not backing loss.) "combined" (RenderCombinedPng)
    // skips this shared backing rect: with 3 mini lamps packed into the
    // same 32px canvas, a full backing plate leaves too little breathing
    // room and reads as cramped/muddy. The combined icon keeps only the
    // per-lamp bezel ring (LampRingPen, via DrawDot) for definition, and
    // compensates for the lost backing-contrast with a brighter combined-only
    // off-tint (see ResolveCombinedOffHex below) instead.
    private static readonly SolidColorBrush HousingBrush = new(Color.FromArgb(0xF2, 0x14, 0x14, 0x16));
    private static readonly SolidColorBrush LampRingBrush = new(Color.FromRgb(0x55, 0x5B, 0x66));
    private static readonly Pen LampRingPen = MakeFrozenPen(LampRingBrush, 1.0);

    // Combined-icon-only off-tint brighten. The shared tinted-off factor
    // (BeaconConfig.Darken's default 0.40, used by the floating widget) was
    // tuned against a lamp sitting on its own solid dark backing. Because
    // the combined icon skips that shared backing rect (see the comment
    // above), a same-factor tinted-off dot there sits directly on
    // the tray's own background with only the thin bezel ring for contrast,
    // and can under-read against a dark taskbar. A slightly brighter factor
    // keeps it legible without reintroducing the backing plate. Scoped to
    // the combined icon only -- the floating widget is untouched, and still
    // renders every off lamp at the shared 0.40 factor. The "separate" tray
    // style keeps its own backing plate (so it never had this exact
    // backing-loss problem) but has since gained its own brighter,
    // independently-tuned off-tint for a different reason -- see
    // ResolveSeparateOffHex above.
    private const double CombinedOffDarkenFactor = 0.55;

    private static string ResolveCombinedOffHex(BeaconConfig cfg, string onHex) =>
        string.Equals(cfg.OffStyle, "tinted", StringComparison.OrdinalIgnoreCase)
            ? BeaconConfig.Darken(onHex, CombinedOffDarkenFactor)
            : cfg.Colors.Off;

    private static Pen MakeFrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }

    private static byte[] RenderCombinedPng(BeaconConfig cfg, LampEffect red, LampEffect amber, LampEffect green, bool blinkPhaseOn, string redOnHex)
    {
        const int size = 32;
        const double dotSize = 8;
        const double gap = 2;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var totalW = dotSize * 3 + gap * 2;
            var startX = (size - totalW) / 2;
            var y = (size - dotSize) / 2;

            // No shared housing backing rect here (removed -- see the
            // HousingBrush comment above): at 32px, a full backing plate
            // behind all 3 mini lamps read as cramped/muddy. Each dot still
            // gets its own bezel ring below (DrawDot's LampRingPen), which is
            // sufficient definition at this size without a backing plate;
            // the off-tint is brightened (ResolveCombinedOffHex) to keep an
            // off lamp legible against an arbitrary taskbar color without it.

            DrawDot(dc, startX, y, dotSize, ResolveBrush(red, blinkPhaseOn, redOnHex, ResolveCombinedOffHex(cfg, cfg.Colors.Red)));
            DrawDot(dc, startX + dotSize + gap, y, dotSize, ResolveBrush(amber, blinkPhaseOn, cfg.Colors.Amber, ResolveCombinedOffHex(cfg, cfg.Colors.Amber)));
            DrawDot(dc, startX + 2 * (dotSize + gap), y, dotSize, ResolveBrush(green, blinkPhaseOn, cfg.Colors.Green, ResolveCombinedOffHex(cfg, cfg.Colors.Green)));
        }

        return EncodePng(visual, size);
    }

    // "separate" style: one lamp per icon, deliberately ~3x the dot
    // diameter used in the combined mini-icon (8px -> 24px, same 32x32
    // canvas) -- bigger and more noticeable in the tray, per the request
    // that motivated this style. Off/solid/blink resolve through the exact
    // same ResolveBrush() the combined icon uses, so a "separate" icon's
    // dim/off look, lit color, and blink swap are pixel-for-pixel
    // consistent with what that same lamp looks like inside the combined
    // icon -- only the size, and the fact that it's alone in its own icon,
    // differ.
    private static byte[] RenderSingleLampPng(LampEffect effect, bool blinkPhaseOn, string onHex, string offHex)
    {
        const int size = 32;
        const double dotSize = 24;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var x = (size - dotSize) / 2;
            var y = (size - dotSize) / 2;

            // Tray-off-lamp contrast fix (see the HousingBrush comment
            // above), sized for one lamp instead of three: a circular
            // housing backing just larger than the lamp itself, centered on
            // the same point the dot is drawn on. Unlike the combined icon
            // (RenderCombinedPng), this style keeps the backing -- one lamp
            // per 32px icon has plenty of room for it.
            const double backingMargin = 1;
            var backingDiameter = size - backingMargin * 2;
            dc.DrawEllipse(HousingBrush, null, new Point(size / 2.0, size / 2.0), backingDiameter / 2, backingDiameter / 2);

            DrawDot(dc, x, y, dotSize, ResolveBrush(effect, blinkPhaseOn, onHex, offHex));
        }

        return EncodePng(visual, size);
    }

    private static byte[] EncodePng(DrawingVisual visual, int size)
    {
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    // Bezel ring on every dot (fill + LampRingPen stroke) -- part of the
    // tray-off-lamp contrast fix, see RenderCombinedPng's comment. Same
    // stroke color/thickness the floating widget uses on its own lamps
    // (MainWindow.MakeDot), so a lamp's edge reads identically on both
    // surfaces regardless of fill color or lit/off state.
    private static void DrawDot(DrawingContext dc, double x, double y, double d, Brush brush) =>
        dc.DrawEllipse(brush, LampRingPen, new Point(x + d / 2, y + d / 2), d / 2, d / 2);

    private static Brush ResolveBrush(LampEffect effect, bool blinkPhaseOn, string onHex, string offHex)
    {
        var lit = effect switch
        {
            LampEffect.Off => false,
            LampEffect.Solid => true,
            LampEffect.Blink => blinkPhaseOn,
            _ => false,
        };
        var hex = lit ? onHex : offHex;
        try
        {
            return (Brush)new BrushConverter().ConvertFromString(hex)!;
        }
        catch
        {
            return new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A));
        }
    }

    public void Dispose()
    {
        TeardownSlots();
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }
}
