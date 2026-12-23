using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Beacon;

// Brings the terminal holding a session to the front and focuses its zellij
// pane. The widget runs the command itself through wsl.exe, so beacon-serve
// stays read-only.
//
// Records arrive over HTTP and are treated as untrusted: the command line is
// fixed, only a session, a pane number and a distro name are filled in, each
// must match a strict pattern, and only records from this machine qualify.
public static class PaneJumper
{
    private static readonly Regex SafeName = new(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex SafePane = new(@"^[0-9]{1,6}\z", RegexOptions.CultureInvariant);

    public static bool CanJump(SessionRecord s, string machineName) =>
        string.Equals(s.Host, machineName, StringComparison.OrdinalIgnoreCase)
        && SafeName.IsMatch(s.Distro ?? "")
        && SafeName.IsMatch(s.ZellijSession ?? "")
        && SafePane.IsMatch(s.ZellijPane ?? "");

    public static async Task<bool> JumpAsync(SessionRecord s)
    {
        if (!CanJump(s, Environment.MachineName)) return false;
        // First, while the click still entitles this process to hand over focus.
        ActivateTerminal(s.ZellijSession);
        return await FocusPaneAsync(s).ConfigureAwait(false);
    }

    public static async Task<bool> FocusPaneAsync(SessionRecord s)
    {
        if (!CanJump(s, Environment.MachineName)) return false;
        // wsl.exe occasionally hangs instead of starting; the script is
        // idempotent, so a stuck first attempt is killed and tried once more.
        return await RunFocusAsync(s).ConfigureAwait(false) ?? await RunFocusAsync(s).ConfigureAwait(false) ?? false;
    }

    // null = timed out.
    private static async Task<bool?> RunFocusAsync(SessionRecord s)
    {
        try
        {
            var psi = new ProcessStartInfo("wsl.exe") { UseShellExecute = false, CreateNoWindow = true };
            // A login shell, because zellij usually lives in ~/.local/bin.
            foreach (var a in new[] { "-d", s.Distro, "-e", "bash", "-lc",
                         $"exec ~/.beacon/bin/adapters/_lib/focus-pane.sh {s.ZellijSession} {s.ZellijPane}" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { try { p.Kill(); } catch { } return null; }
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    // zellij sets the terminal title to the session name (optionally followed
    // by the pane title). Falls back to the only terminal window when no title
    // matches; with several and no match, guessing would raise the wrong one.
    private static void ActivateTerminal(string session)
    {
        try
        {
            var pids = Process.GetProcessesByName("WindowsTerminal").Select(p => (uint)p.Id).ToHashSet();
            var windows = new List<(IntPtr Hwnd, string Title)>();
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out var pid);
                if (pids.Contains(pid) && IsWindowVisible(h))
                {
                    var sb = new StringBuilder(512);
                    GetWindowText(h, sb, sb.Capacity);
                    if (sb.Length > 0) windows.Add((h, sb.ToString()));
                }
                return true;
            }, IntPtr.Zero);
            var hit = windows.FirstOrDefault(w => w.Title == session || w.Title.StartsWith(session + " ", StringComparison.Ordinal));
            var hwnd = hit.Hwnd != IntPtr.Zero ? hit.Hwnd : windows.Count == 1 ? windows[0].Hwnd : IntPtr.Zero;
            if (hwnd == IntPtr.Zero) return;
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9 /* SW_RESTORE */);
            SetForegroundWindow(hwnd);
        }
        catch { /* best-effort: the pane still gets focused */ }
    }

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
}
