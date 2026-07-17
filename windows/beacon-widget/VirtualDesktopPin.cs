using System.IO;
using System.Runtime.InteropServices;

namespace Beacon;

// Best-effort "pin the floating widget to every virtual desktop" -- config
// key "pin_all_desktops" in BeaconConfig (default true). See
// docs/lamp-semantics.md "Pin to all virtual desktops" for the user-facing
// contract; this class is
// the whole implementation. Tray icons are already cross-desktop and are
// untouched by this file -- this is the floating lamp-strip window only.
//
// WHY THIS IS UNDOCUMENTED AND FRAGILE: Windows has no public, documented
// Win32/WinRT API for "show this window on every virtual desktop" -- the
// closest public API, IVirtualDesktopManager, only supports MOVING a window
// between desktops (see ShObjIdl_core.h), not pinning it to all of them.
// The only way to get pin-to-all-desktops behavior is through the Shell's
// internal, undocumented IVirtualDesktopPinnedApps service, reached via the
// Immersive Shell's IServiceProvider. Its CLSID/IID and method ordering are
// known only from community reverse-engineering (not from any Microsoft
// header or SDK), and Microsoft has changed this exact surface across
// Windows versions before with zero notice or deprecation path -- it WILL
// eventually break on some future Windows update. That is expected and
// handled: see the isolation contract below.
//
// DESIGN CHOICE -- appId-based pinning, not hwnd/view-based: this class
// deliberately avoids the two most build-fragile parts of this whole
// undocumented surface -- IVirtualDesktopManagerInternal (10+ methods,
// reordered across many Windows 10/11 builds) and IApplicationView (the
// single most notoriously unstable vtable in this API, requiring large
// per-Windows-build compatibility tables in every community
// virtual-desktop library that uses it). Instead:
//   1. Program.cs calls SetAppUserModelId() once at startup, before the
//      window is created -- a fully PUBLIC, documented Win32 API
//      (SetCurrentProcessExplicitAppUserModelID, shell32.dll) that gives
//      this process a known, fixed identity string, entirely independent
//      of the undocumented surface below.
//   2. TryPin() reaches only IVirtualDesktopPinnedApps -- a small,
//      3-method (IsAppPinned/PinApp/UnpinApp) interface that has stayed
//      far more stable across Windows releases than the view/hwnd route --
//      and calls PinApp() with that same fixed identity string.
// Since beacon-widget is single-window and single-instance (see Program.cs
// SingleInstanceMutexName), pinning the app's identity is behaviorally
// identical to pinning its one window, with meaningfully less undocumented
// surface than the IApplicationView/hwnd route would need.
//
// ISOLATION CONTRACT: every step below -- COM activation, every interface
// cast, the pin call itself -- runs inside ONE try/catch(Exception) that
// swallows anything, logs a single line to the widget's shared debug log,
// and returns false. The caller never needs to distinguish *why* it failed
// (unsupported OS surface, rotated CLSIDs on some future build, COM
// activation failure, ...) -- the contract is identical either way: the
// widget keeps running exactly as it did before this feature existed, just
// not pinned. Nothing here ever runs on the widget's construction/Show/
// poll/render path -- see MainWindow's SourceInitialized handler, which
// calls TryPin() as a fire-and-forget step strictly after its own startup
// sequence (positioning, mode, first poll, timers started), once the real
// hwnd already exists.
internal static class VirtualDesktopPin
{
    // Fixed app identity, set once at process startup (Program.cs) via the
    // public SetCurrentProcessExplicitAppUserModelID API, and reused here so
    // PinApp() always targets exactly this process's own identity -- never
    // re-derived/guessed from the exe path at pin time.
    internal const string AppId = "TVUNetworks.Beacon.Widget";

    // ---- Public API ----

    // Attempts to pin AppId to every virtual desktop. Returns true only if
    // every step below completed without throwing; false for ANY failure.
    //
    // simulateFailure exists solely to prove the isolation contract above
    // without needing an actually-broken Windows build to test against --
    // see Program.cs's --selftest-pin and docs/install.md's "Manual testing". It
    // throws from inside the very same try block a real COM failure would
    // occur in, so it exercises the identical catch/log/return path a
    // genuine future-Windows-update breakage would take.
    public static bool TryPin(bool simulateFailure = false)
    {
        object? shell = null;
        object? serviceObj = null;
        try
        {
            if (simulateFailure)
            {
                throw new InvalidOperationException(
                    "VirtualDesktopPin: simulated activation failure (--selftest-pin / forced-failure proof)");
            }

            var shellType = Type.GetTypeFromCLSID(ClsidImmersiveShell)
                ?? throw new COMException("CLSID_ImmersiveShell not resolvable on this Windows build");
            shell = Activator.CreateInstance(shellType)
                ?? throw new COMException("CoCreateInstance(CLSID_ImmersiveShell) returned null");

            if (shell is not IServiceProvider11 sp)
                throw new InvalidCastException("Immersive Shell does not expose IServiceProvider on this build");

            var sid = SidVirtualDesktopPinnedApps;
            var iid = IidVirtualDesktopPinnedApps;
            sp.QueryService(ref sid, ref iid, out var pinnedAppsPtr);
            if (pinnedAppsPtr == IntPtr.Zero)
                throw new COMException("QueryService(SID_VirtualDesktopPinnedApps) returned a null pointer");

            try
            {
                serviceObj = Marshal.GetObjectForIUnknown(pinnedAppsPtr);
            }
            finally
            {
                // GetObjectForIUnknown takes its own reference for the RCW;
                // release the one QueryService handed us regardless of
                // whether the wrap above succeeded.
                Marshal.Release(pinnedAppsPtr);
            }

            if (serviceObj is not IVirtualDesktopPinnedApps pinnedApps)
                throw new InvalidCastException("QueryService result does not expose IVirtualDesktopPinnedApps on this build");

            pinnedApps.PinApp(AppId);
            return true;
        }
        catch (Exception ex)
        {
            WriteDebugLog($"beacon-widget: pin-all-desktops failed, widget continues unpinned on its current desktop: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            // Best-effort COM cleanup -- never allowed to throw out of this
            // method. A leaked RCW/interface reference here is harmless
            // (this is a single, short-lived call, not a hot loop); the
            // point of TryPin was never "release cleanly", it was "never
            // crash the widget".
            try { if (serviceObj is not null && Marshal.IsComObject(serviceObj)) Marshal.ReleaseComObject(serviceObj); } catch { /* best-effort */ }
            try { if (shell is not null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell); } catch { /* best-effort */ }
        }
    }

    // Gives this process a fixed, known AppUserModelID so TryPin()'s
    // PinApp(AppId) call always targets exactly this app's own identity --
    // called once from Program.cs, before the window is created (per
    // Microsoft's own documented requirement for this API: it must run
    // before any window is shown/before the taskbar button is created).
    // This is the one piece of this whole file that is a fully public,
    // documented Win32 API (shell32.dll) -- still wrapped in try/catch for
    // the same "never break the widget" contract as everything else here,
    // since a failure here would otherwise just mean AppId falls back to
    // Windows' own generated identity for this exe (harmless either way --
    // TryPin's PinApp call would then just silently not correlate with this
    // process, same net effect as any other TryPin failure: unpinned, not
    // crashed).
    public static void SetAppUserModelId()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(AppId);
        }
        catch (Exception ex)
        {
            WriteDebugLog($"beacon-widget: SetCurrentProcessExplicitAppUserModelID failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ---- Shared debug log ----

    // Same file the hook already writes to (see adapters/claude/hook.ps1's
    // Write-BeaconDebugLog and docs/event-schema.md's "Hook variant parity"
    // table, "Debug log" row) -- appended in
    // the identical "HH:mm:ss | <line>" format, so a pin failure shows up
    // in the one place Evan already checks when something in Beacon
    // misbehaves, rather than a new, separate log file nobody would think
    // to look at. Best-effort: this must never itself throw back into
    // TryPin's/SetAppUserModelId's own catch blocks.
    private static void WriteDebugLog(string line)
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "claude-beacon");
            Directory.CreateDirectory(dir);
            var ts = DateTime.Now.ToString("HH:mm:ss");
            File.AppendAllText(Path.Combine(dir, "debug.log"), $"{ts} | {line}{Environment.NewLine}");
        }
        catch
        {
            // best-effort -- never let a logging failure escape
        }
    }

    // ---- Undocumented COM surface (see class remarks above) ----

    private static readonly Guid ClsidImmersiveShell = new("C2F03A33-21F5-47FA-B4BB-156362A2F239");
    private static readonly Guid SidVirtualDesktopPinnedApps = new("B5A399E7-1C87-46B8-88E9-FC5747B171BD");
    private static readonly Guid IidVirtualDesktopPinnedApps = new("4CE81583-1E4C-4632-A621-07A53543148F");

    [ComImport]
    [Guid("6D5140C1-7436-11CE-8034-00AA006009FA")] // classic OLE IServiceProvider -- stable since COM's earliest days, not part of the fragile virtual-desktop-specific surface
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider11
    {
        void QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
    }

    [ComImport]
    [Guid("4CE81583-1E4C-4632-A621-07A53543148F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopPinnedApps
    {
        [return: MarshalAs(UnmanagedType.Bool)]
        bool IsAppPinned([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void PinApp([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void UnpinApp([MarshalAs(UnmanagedType.LPWStr)] string appId);
    }

    // Fully public/documented (shell32.dll) -- see SetAppUserModelId above.
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);
}
