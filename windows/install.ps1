<#
.SYNOPSIS
  Beacon widget installer -- creates a hidden login-startup shortcut for beacon-widget.exe.

.DESCRIPTION
  THIS SCRIPT IS PROVIDED BUT IS NOT RUN AS PART OF BUILDING BEACON.
  Run it yourself, deliberately, from an elevated-or-not PowerShell prompt
  (no admin rights required -- it only touches the current user's Startup
  folder), when you're ready for Beacon to launch automatically at login.

  Creates:
    %APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Beacon.lnk

  The shortcut launches beacon-widget.exe directly -- no PowerShell wrapper,
  no execution policy, since the widget is a compiled app (see
  docs/install.md "Build/install design decisions" for why). Prefers the
  Docker-built, self-contained artifact at
  windows\beacon-widget\publish\beacon-widget.exe (see docs/install.md
  "Widget side" -- build with ..\..\build-widget.sh); falls back to the
  local-build output at
  windows\beacon-widget\bin\Release\net8.0-windows\beacon-widget.exe if the
  publish folder isn't there. You must have already built it once (either
  path) -- this installer errors out with guidance if it can't find either
  exe rather than creating a shortcut to nothing.

  Safe to re-run: overwrites its own previous shortcut, does not stack entries.

.NOTES
  Run manually with:  powershell.exe -NoProfile -ExecutionPolicy Bypass -File install.ps1
  Uninstall with windows\uninstall.ps1 (also removes the hook binding, if
  any), or just delete the .lnk file from the Startup folder listed above.
#>

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$BeaconExePublish = Join-Path $ScriptDir "beacon-widget\publish\beacon-widget.exe"
$BeaconExeLocal = Join-Path $ScriptDir "beacon-widget\bin\Release\net8.0-windows\beacon-widget.exe"

if (Test-Path $BeaconExePublish) {
    $BeaconExe = $BeaconExePublish
} elseif (Test-Path $BeaconExeLocal) {
    $BeaconExe = $BeaconExeLocal
} else {
    Write-Error @"
beacon-widget.exe not found at either:
  $BeaconExePublish
  $BeaconExeLocal
Build it first (Docker, recommended -- no local .NET SDK needed):
  cd `"$(Split-Path -Parent $ScriptDir)`"
  ./build-widget.sh
...or locally (needs the .NET 8 SDK):
  cd `"$ScriptDir\beacon-widget`"
  dotnet build -c Release
Then re-run this installer.
"@
    exit 1
}

$StartupDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Startup"
if (-not (Test-Path $StartupDir)) {
    New-Item -ItemType Directory -Force -Path $StartupDir | Out-Null
}

$ShortcutPath = Join-Path $StartupDir "Beacon.lnk"

$WshShell = New-Object -ComObject WScript.Shell
$Shortcut = $WshShell.CreateShortcut($ShortcutPath)
$Shortcut.TargetPath = $BeaconExe
$Shortcut.WorkingDirectory = Split-Path -Parent $BeaconExe
$Shortcut.Description = "Beacon -- Claude Code session status widget"
$Shortcut.Save()

Write-Host "Startup shortcut created: $ShortcutPath"
Write-Host "Beacon will launch automatically at your next login."
Write-Host "To run it right now instead of waiting for next login:"
Write-Host "  `"$BeaconExe`""
Write-Host "To uninstall: run windows\uninstall.ps1, or just delete `"$ShortcutPath`""
