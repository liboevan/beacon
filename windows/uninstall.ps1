<#
.SYNOPSIS
  Beacon uninstaller -- native Windows host. Reverses windows/install-hook.ps1
  AND windows/install.ps1 in one step (one uninstaller per host, per design).

.DESCRIPTION
  THIS SCRIPT IS PROVIDED BUT IS NOT RUN AUTOMATICALLY. Run it yourself when
  you want to fully remove Beacon from a native-Windows Claude Code host.

  What it does:
    1. Backs up %USERPROFILE%\.claude\settings.json before touching it (same
       settings.json.beacon-backup-<ts> convention as install-hook.ps1).
    2. Removes ONLY Beacon's command entries (matched by
       ..\adapters\claude\hook.ps1's absolute path) from the
       UserPromptSubmit / Notification / Stop / SubagentStart /
       SubagentStop / PreToolUse / PostToolUse / SessionEnd hook
       groups -- the same 8 events install-hook.ps1 binds. Any other hook
       bound on those events is left completely untouched, as is every
       other settings.json key. A hook-group that only ever contained
       Beacon's entry is dropped entirely; groups with other entries keep
       those entries; already-empty groups are left as-is.
    3. Deletes the login-startup shortcut
       (%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Beacon.lnk)
       if present.

  Reversible: re-run windows/install-hook.ps1 and windows/install.ps1 to
  reinstate.

.NOTES
  Run manually with:
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File uninstall.ps1
  Override the target settings.json with $env:CLAUDE_SETTINGS_FILE.
#>

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot = Split-Path -Parent $ScriptDir
$HookPs1 = Join-Path $RepoRoot "adapters\claude\hook.ps1"

$SettingsFile = if ($env:CLAUDE_SETTINGS_FILE) { $env:CLAUDE_SETTINGS_FILE } else { Join-Path $env:USERPROFILE ".claude\settings.json" }

function ConvertTo-BeaconHashtable($obj) {
    if ($null -eq $obj) { return @{} }
    if ($obj -is [System.Collections.IDictionary]) { return $obj }
    $h = @{}
    $obj.PSObject.Properties | ForEach-Object { $h[$_.Name] = $_.Value }
    return $h
}

if (-not (Test-Path $SettingsFile)) {
    Write-Host "no settings.json at $SettingsFile -- nothing to uninstall"
} else {
    $ts = Get-Date -Format "yyyyMMddHHmmss"
    $backup = "$SettingsFile.beacon-backup-$ts"
    Copy-Item $SettingsFile $backup
    Write-Host "backed up settings.json -> $backup"

    $raw = Get-Content $SettingsFile -Raw
    $cfg = if ([string]::IsNullOrWhiteSpace($raw)) { @{} } else { ConvertTo-BeaconHashtable (ConvertFrom-Json $raw) }
    $hooksHash = if ($cfg.ContainsKey("hooks")) { ConvertTo-BeaconHashtable $cfg["hooks"] } else { @{} }

    $removedAny = $false

    foreach ($eventName in @("UserPromptSubmit", "Notification", "Stop", "SubagentStart", "SubagentStop", "PreToolUse", "PostToolUse", "SessionEnd")) {
        if (-not $hooksHash.ContainsKey($eventName)) { continue }
        $groups = @($hooksHash[$eventName])
        $newGroups = @()
        foreach ($g in $groups) {
            $gh = ConvertTo-BeaconHashtable $g
            $hookList = if ($gh.ContainsKey("hooks") -and $gh["hooks"]) { @($gh["hooks"]) } else { @() }
            $kept = @($hookList | Where-Object {
                $hh = ConvertTo-BeaconHashtable $_
                -not ([string]$hh["command"]).Contains($HookPs1)
            })
            if ($kept.Count -ne $hookList.Count) { $removedAny = $true }
            if ($kept.Count -gt 0) {
                $gh["hooks"] = $kept
                $newGroups += , $gh
            } elseif ($hookList.Count -eq 0) {
                $newGroups += , $gh
            }
            # else: group only ever held Beacon's entry and is now empty -- drop it
        }
        $hooksHash[$eventName] = $newGroups
    }

    $cfg["hooks"] = $hooksHash
    $json = ($cfg | ConvertTo-Json -Depth 20)
    [System.IO.File]::WriteAllText($SettingsFile, $json + "`n", (New-Object System.Text.UTF8Encoding($false)))

    if ($removedAny) { Write-Host "Beacon hook binding removed." } else { Write-Host "Beacon was not bound -- nothing to remove." }
}

$StartupDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Startup"
$ShortcutPath = Join-Path $StartupDir "Beacon.lnk"
if (Test-Path $ShortcutPath) {
    Remove-Item -Force $ShortcutPath
    Write-Host "removed startup shortcut: $ShortcutPath"
} else {
    Write-Host "no startup shortcut found at $ShortcutPath"
}

Write-Host "done."
