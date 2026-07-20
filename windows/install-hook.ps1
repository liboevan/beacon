<#
.SYNOPSIS
  Beacon hook installer -- native Windows Claude Code (no WSL).

.DESCRIPTION
  THIS SCRIPT IS PROVIDED BUT IS NOT RUN AS PART OF BUILDING BEACON. Run it
  yourself, deliberately, when Claude Code runs NATIVELY on Windows and you
  want Beacon's per-session status hook wired up.

  MERGES Beacon's UserPromptSubmit / Notification / Stop / SubagentStart /
  SubagentStop / PreToolUse / PostToolUse / SessionEnd hook binding into
  %USERPROFILE%\.claude\settings.json -- mirrors adapters/claude/install.sh's
  merge behavior exactly (same guarantees: never clobbers the event,
  preserves any other hook already bound there, idempotent, backs up first),
  but targets Windows' own settings.json and binds
  ..\adapters\claude\hook.ps1 instead of adapters\claude\hook.sh. All 8
  events are the same set adapters/claude/hook.ps1 itself handles -- the
  middle two (PreToolUse/PostToolUse) are the v2 wrap-up Pass B keep-alive
  (see hook.ps1's $opMap "touch" mapping and adapters/claude/README.md
  "Keep-alive"); SessionEnd is the closed-session zombie fix (see hook.ps1's
  $opMap "session_end" mapping) -- fires when a Claude Code session
  closes/exits, deleting that session's sid file. This installer used to
  bind only the first 3, which left a native-Windows Claude install without
  the keep-alive fix that adapters/claude/install.sh already covers via its
  own --dev bind.

  What it does:
    1. Creates %USERPROFILE%\.claude (and, if missing, treats settings.json
       as empty) so a first-ever run has somewhere to write to.
    2. Backs up settings.json to settings.json.beacon-backup-<ts> -- only if
       the file already existed.
    3. For each of the 8 events above: APPENDS a new hook-group command
         powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<...\hook\beacon-hook.ps1>"
       UNLESS a command referencing that script's path is already bound on
       that event (idempotent -- no duplicate entries). Every pre-existing
       hook group/command, and every other settings.json key, is left
       completely untouched.
    4. Warns (does not touch) if any other existing (non-Beacon) hook
       binding is found on any of those 8 events.

.NOTES
  Run manually with:
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File install-hook.ps1
  Safe to re-run any number of times. Override the target settings.json with
  $env:CLAUDE_SETTINGS_FILE (handy for a dry-run against a scratch file).
#>

function Test-BeaconHookPrereqs {
    # This installer only needs a PowerShell recent enough to have reliable
    # ConvertFrom-Json/ConvertTo-Json (PS 3.0+); PS 5.1 (shipped with Windows
    # 10/11) is what Beacon is developed/tested against.
    $psMajor = $PSVersionTable.PSVersion.Major
    if ($psMajor -lt 3) {
        Write-Error @"
Beacon's hook installer requires PowerShell 3.0 or later (JSON cmdlets were
introduced there). Detected: $($PSVersionTable.PSVersion).
Guidance: Windows 10/11 ship Windows PowerShell 5.1 at
  C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe
Run this installer with that binary explicitly if an older 'powershell' is
first on your PATH.
"@
        return $false
    }
    return $true
}

if (-not (Test-BeaconHookPrereqs)) { exit 1 }

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$HookPs1 = Join-Path $RepoRoot "adapters\claude\hook.ps1"

if (-not (Test-Path $HookPs1)) {
    Write-Error "adapters\claude\hook.ps1 not found at $HookPs1"
    exit 1
}

$SettingsFile = if ($env:CLAUDE_SETTINGS_FILE) { $env:CLAUDE_SETTINGS_FILE } else { Join-Path $env:USERPROFILE ".claude\settings.json" }
$SettingsDir = Split-Path -Parent $SettingsFile
New-Item -ItemType Directory -Force -Path $SettingsDir | Out-Null

$beaconCmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$HookPs1`""

function ConvertTo-BeaconHashtable($obj) {
    if ($null -eq $obj) { return @{} }
    if ($obj -is [System.Collections.IDictionary]) { return $obj }
    $h = @{}
    $obj.PSObject.Properties | ForEach-Object { $h[$_.Name] = $_.Value }
    return $h
}

if (Test-Path $SettingsFile) {
    $ts = Get-Date -Format "yyyyMMddHHmmss"
    $backup = "$SettingsFile.beacon-backup-$ts"
    Copy-Item $SettingsFile $backup
    Write-Host "backed up settings.json -> $backup"
    $raw = Get-Content $SettingsFile -Raw
    $cfg = if ([string]::IsNullOrWhiteSpace($raw)) { @{} } else { ConvertTo-BeaconHashtable (ConvertFrom-Json $raw) }
} else {
    Write-Host "settings.json not found -- will create $SettingsFile"
    $cfg = @{}
}

$hooksHash = if ($cfg.ContainsKey("hooks")) { ConvertTo-BeaconHashtable $cfg["hooks"] } else { @{} }

$warned = @()

foreach ($eventName in @("UserPromptSubmit", "Notification", "Stop", "SubagentStart", "SubagentStop", "PreToolUse", "PostToolUse", "SessionEnd")) {
    $groups = @()
    if ($hooksHash.ContainsKey($eventName) -and $hooksHash[$eventName]) {
        $groups = @($hooksHash[$eventName])
    }

    $hasBeacon = $false
    $hasOther = $false
    foreach ($g in $groups) {
        $gh = ConvertTo-BeaconHashtable $g
        $hookList = if ($gh.ContainsKey("hooks") -and $gh["hooks"]) { @($gh["hooks"]) } else { @() }
        foreach ($h in $hookList) {
            $hh = ConvertTo-BeaconHashtable $h
            $cmd = [string]$hh["command"]
            if ($cmd -and $cmd.Contains($HookPs1)) { $hasBeacon = $true }
            elseif ($cmd) { $hasOther = $true }
        }
    }

    if ($hasOther) { $warned += $eventName }

    if ($hasBeacon) {
        Write-Host "${eventName}: Beacon already bound, skipping (idempotent)"
        $hooksHash[$eventName] = $groups
        continue
    }

    $newGroup = [ordered]@{
        hooks = @([ordered]@{ type = "command"; command = $beaconCmd })
    }
    $hooksHash[$eventName] = @($groups) + @($newGroup)
    Write-Host "${eventName}: Beacon binding appended"
}

$cfg["hooks"] = $hooksHash

$json = ($cfg | ConvertTo-Json -Depth 20)
[System.IO.File]::WriteAllText($SettingsFile, $json + "`n", (New-Object System.Text.UTF8Encoding($false)))

if ($warned.Count -gt 0) {
    Write-Host ""
    Write-Host "WARNING: an existing (non-Beacon) hook binding was found on: $($warned -join ', ')"
    Write-Host "If that hook also fires a notification/toast, you'll get one from each. It has"
    Write-Host "NOT been removed or modified -- to avoid double toasts, remove whichever binding"
    Write-Host "you don't want from those events yourself once you've confirmed Beacon is working"
    Write-Host "(see docs/install.md)."
}

Write-Host "done. Restart/reload Claude Code sessions to pick up the new hook binding."
