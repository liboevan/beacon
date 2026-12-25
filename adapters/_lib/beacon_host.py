"""Host plumbing shared by the producers that run the engine in-process:
adapters/claude/hook.py (one process per event) and beacon-serve's ingest
listener. Tool-agnostic, like the engine beside it. The bash twin of these
helpers, for adapters written in bash, is adapters/_lib/beacon-adapter.sh.

NEVER-RAISE CONTRACT: every function here is best-effort and swallows its own
failures.
"""
import os
import time


def state_dir():
    """Private bookkeeping, locks and logs of this host's producers."""
    return os.path.join(os.environ.get("TMPDIR") or "/tmp", "claude-beacon")


# --- logs ---------------------------------------------------------------------
def cap_log(path, limit):
    """Keeps one previous generation once a log passes the limit (bytes)."""
    try:
        if os.path.getsize(path) > limit:
            os.replace(path, path + ".1")
    except Exception:
        pass


def debug_log(directory, line):
    """The raw payload of an event. Off by default: it holds whole prompts and
    tool inputs. Turn it on with BEACON_DEBUG=1 or by creating ~/.beacon/debug.
    Rotates once at 5 MB."""
    try:
        if os.environ.get("BEACON_DEBUG", "0") != "1" and not os.path.exists(os.path.expanduser("~/.beacon/debug")):
            return
        path = os.path.join(directory, "debug.log")
        cap_log(path, 5242880)
        with open(path, "a", encoding="utf-8", errors="replace") as f:
            f.write(f"{time.strftime('%H:%M:%S')} | {line}\n")
    except Exception:
        pass


# --- the Windows side (WSL only) ----------------------------------------------
def _windows_exe(name, fallback):
    import shutil
    return shutil.which(name) or (fallback if os.path.exists(fallback) else None)


def _windows_cwd():
    # cmd.exe cannot start in a WSL (UNC) directory and says so on its output.
    return "/mnt/c" if os.path.isdir("/mnt/c") else None


def win_profile(directory):
    """The Windows user profile as a WSL path, or "" (not WSL, no interop).
    Asking Windows costs a process start, so the answer is cached in
    <directory>/winprofile.cache."""
    cache = os.path.join(directory, "winprofile.cache")
    try:
        with open(cache) as f:
            cached = f.read().strip()
        if cached and os.path.isdir(cached):
            return cached
    except Exception:
        pass
    try:
        import subprocess
        raw = ""
        for name, fallback, args in (
            ("cmd.exe", "/mnt/c/Windows/System32/cmd.exe", ["/c", "echo %USERPROFILE%"]),
            ("powershell.exe", "/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe",
             ["-NoProfile", "-Command", "$env:USERPROFILE"]),
        ):
            exe = _windows_exe(name, fallback)
            if not exe:
                continue
            try:
                out = subprocess.run([exe] + args, capture_output=True, timeout=10, cwd=_windows_cwd()).stdout
                raw = out.decode("utf-8", "replace").replace("\r", "").replace("\n", "").strip()
            except Exception:
                raw = ""
            if raw:
                break
        if not raw:
            return ""
        path = subprocess.run(["wslpath", "-u", raw], capture_output=True, timeout=10).stdout.decode().strip()
        if path:
            with open(cache, "w") as f:
                f.write(path)
        return path
    except Exception:
        return ""


def sessions_dir(directory):
    """Where sid files are written. Default ("local"): a directory on this
    host, $BEACON_LOCAL_SESSIONS_DIR or ~/.beacon/sessions, which beacon-serve
    reads. BEACON_TRANSPORT=windows-mount writes into the Windows profile
    instead, for a widget in file mode (docs/event-schema.md "sid-file write
    location"). Returns "" when the place cannot be resolved; the event then
    writes nothing."""
    if os.environ.get("BEACON_TRANSPORT", "local") == "windows-mount":
        profile = win_profile(directory)
        path = os.path.join(profile, ".beacon", "sessions") if profile else ""
    else:
        path = os.environ.get("BEACON_LOCAL_SESSIONS_DIR") or os.path.expanduser("~/.beacon/sessions")
    if path:
        try:
            os.makedirs(path, exist_ok=True)
        except Exception:
            pass
    return path


def config_path(directory):
    """The widget's config.json, read only for the "toast" level. It lives on
    the Windows side whatever the transport."""
    profile = win_profile(directory)
    return os.path.join(profile, ".beacon", "config.json") if profile else ""


_TOAST_PS = r'''
[Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime] | Out-Null;
[Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom, ContentType=WindowsRuntime] | Out-Null;
$appId = "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe";
$template = @"
<toast>
  <visual><binding template="ToastGeneric">
    <text>$env:CC_TITLE</text>
    <text>$env:CC_BODY</text>
  </binding></visual>
</toast>
"@;
$xml = New-Object Windows.Data.Xml.Dom.XmlDocument;
$xml.LoadXml($template);
$toast = New-Object Windows.UI.Notifications.ToastNotification $xml;
[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show($toast);
'''


def fire_toast(title, body, directory):
    """A Windows toast (WinRT via powershell.exe). Runs to completion: a tool's
    harness reaps a hook's detached children the moment the hook returns, so a
    backgrounded toast can be killed before Show() runs. A long-lived caller
    runs this on a thread of its own."""
    try:
        import subprocess
        exe = _windows_exe("powershell.exe", "/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe")
        if not exe:
            return
        env = dict(os.environ, CC_TITLE=title, CC_BODY=body, WSLENV="CC_TITLE:CC_BODY")
        with open(os.path.join(directory, "ps.log"), "ab") as log:
            subprocess.run([exe, "-NoProfile", "-WindowStyle", "Hidden", "-Command", _TOAST_PS],
                           env=env, stdin=subprocess.DEVNULL, stdout=log, stderr=log, timeout=60, cwd=_windows_cwd())
    except Exception:
        pass
