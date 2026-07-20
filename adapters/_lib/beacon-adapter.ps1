<#
.SYNOPSIS
  Beacon shared adapter library (PowerShell) -- the tool-agnostic core of the
  producer stack for native-Windows adapters.

.DESCRIPTION
  Dot-sourced by a tool adapter's hook.ps1 (e.g. adapters/claude/hook.ps1),
  never run directly. Per the v2 wrap-up layout principle, the ONLY
  tool-aware component is the adapter itself; this file knows nothing about
  any specific agent tool -- no "Claude", no event names, no
  "<task-notification>" marker list.

  A tool adapter's whole job is to:
    1. parse its own tool's event payload,
    2. build the normalized envelope hashtable below,
    3. call Invoke-BeaconAdapterEvent with it.

  Extracted (identical semantics, not identical literal code) from the
  former single-file hook/beacon-hook.ps1, which mixed Claude-specific event
  handling and this shared plumbing in one script. See
  adapters/claude/hook.ps1 for the Claude Code adapter that now dot-sources
  this, and adapters/TEMPLATE.md for how to write an adapter for a new tool.

  --- The normalized envelope (the contract between an adapter and this lib) -
  A hashtable built by the adapter and passed to Invoke-BeaconAdapterEvent:

    @{
      op            = "turn_start|notify|turn_end|subagent_start|subagent_stop|touch|session_end"
      sid           = "<session id>"
      cwd           = "<absolute working dir, or '' -- turn_start/notify/turn_end>"
      label         = "<who-label BEFORE the ' #<sid tail>' suffix -- turn_start/notify/turn_end>"
      rawTask       = "<UNTRUNCATED prompt/task text -- turn_start only>"
      taskOpaque    = $true/$false   # turn_start only: preserve existing task
      notifyMsg     = "<already-defaulted message text -- notify only>"
      rawLastMsg    = "<UNTRUNCATED last-assistant-message text -- turn_end only>"
      agentId       = "<subagent id, or '' -- subagent_start/subagent_stop only>"
      exitReason    = "<subagent exit reason, or '' -- subagent_stop only>"
    }

  `session_end` needs no extra fields beyond `sid` -- it deletes the sid file
  and this session's private bookkeeping (see the `session_end` case in
  Invoke-BeaconAdapterEvent below), it never writes a record.

  Field-length limits (task truncated to ~40 chars, msg to ~110 with an
  ellipsis) and the whole working/waiting/bg_done state machine live here,
  not in the adapter -- an adapter never truncates these itself, it just
  hands over the raw text.

  The record schema (what ends up in %USERPROFILE%\.beacon\sessions\<sid>.json)
  is: sid, source, host, who, task, state, reason, ts, cwd, msg -- see
  docs/event-schema.md "The per-session sid file (the contract)". `reason`
  qualifies a `waiting` record only ("permission" or "phase_done"); every
  other state clears it to "".

  NEVER-RAISE CONTRACT: every function below is best-effort; failures are
  caught and logged, never propagated to the calling adapter's `exit 0`.
#>

function Write-BeaconDebugLog([string]$StateDir, [string]$Line) {
    try {
        $ts = Get-Date -Format "HH:mm:ss"
        Add-Content -Path (Join-Path $StateDir "debug.log") -Value "$ts | $Line" -ErrorAction SilentlyContinue
    } catch {}
}

# config.json ships (and the widget's first-run write produces) a fully
# commented JSONC template, so plain ConvertFrom-Json would throw on the
# "//" comments and silently fall back to "red" via the caller's catch,
# ignoring whatever toast level the user actually set until something else
# strips the comments back out via the widget's own read-modify-write.
# Stripping comments/trailing commas here keeps this read in sync with the
# widget's tolerance so "toast" is honored immediately even on an untouched
# first-run file.
function Convert-BeaconJsoncToJson([string]$Text) {
    $lines = $Text -split "`n" | ForEach-Object {
        $idx = $_.IndexOf("//")
        if ($idx -ge 0) { $_.Substring(0, $idx) } else { $_ }
    }
    return ([string]::Join("`n", $lines)) -replace ',(\s*[}\]])', '$1'
}

function Get-BeaconToastLevel([string]$ConfigPath) {
    $toastLevel = "red"
    if ($ConfigPath -and (Test-Path $ConfigPath)) {
        try {
            $raw = Get-Content $ConfigPath -Raw
            $cfg = Convert-BeaconJsoncToJson $raw | ConvertFrom-Json -ErrorAction Stop
            if ($cfg.toast) {
                $lvl = ([string]$cfg.toast).Trim().ToLower()
                if ($lvl -in @("red", "all", "off")) { $toastLevel = $lvl }
            }
        } catch {}
    }
    $envToast = $env:BEACON_TOAST
    if ($envToast) {
        $lvl = $envToast.Trim().ToLower()
        if ($lvl -in @("red", "all", "off")) { $toastLevel = $lvl }
    }
    return $toastLevel
}

function Get-BeaconSnippet([string]$s, [int]$n = 110) {
    if (-not $s) { return "" }
    $s = ($s -split '\s+' | Where-Object { $_ -ne "" }) -join ' '
    if ($s.Length -gt $n) { return $s.Substring(0, $n - 1) + [char]0x2026 }
    return $s
}

function Send-BeaconToast([string]$Title, [string]$Body) {
    try {
        $Body = ($Body -split '\s+' | Where-Object { $_ -ne "" }) -join ' '
        [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime] | Out-Null
        [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom, ContentType=WindowsRuntime] | Out-Null
        $appId = "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe"
        $template = @"
<toast>
  <visual><binding template="ToastGeneric">
    <text>$Title</text>
    <text>$Body</text>
  </binding></visual>
</toast>
"@
        $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
        $xml.LoadXml($template)
        $toast = New-Object Windows.UI.Notifications.ToastNotification $xml
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show($toast)
    } catch {
        Write-BeaconDebugLog $script:BeaconStateDir "beacon: toast failed: $_"
    }
}

# --- sid status file (the contract) ------------------------------------------
function Get-BeaconExistingRecord([string]$SidFile) {
    if (-not (Test-Path $SidFile)) { return @{} }
    try {
        $j = Get-Content $SidFile -Raw | ConvertFrom-Json -ErrorAction Stop
        $h = @{}
        $j.PSObject.Properties | ForEach-Object { $h[$_.Name] = $_.Value }
        return $h
    } catch { return @{} }
}

# Read-merge-write the sid file. $Task/$Msg are nullable: $null means "leave
# whatever's already on file alone" (defaulting to "" if the key isn't
# present yet); an explicit value (including "") always overwrites.
# $Identity controls whether who/cwd are (re)written from this event.
# Only turn_start (a real user prompt carrying agent_type + cwd) is
# AUTHORITATIVE and passes $true; every other op passes $false and preserves
# the existing who/cwd (fill-if-absent). Two reasons the others must never
# clobber: subagent_start/subagent_stop's own label/cwd describe the SUBAGENT,
# not the parent session; and notify/turn_end/touch may arrive without a
# reliable agent_type/cwd (partial payload, or adapter wired mid-session),
# where letting a basename/"claude" fallback + empty cwd overwrite
# turn_start's good identity would silently corrupt the widget's context
# label. Mirrors adapters/_lib/beacon_adapter_engine.py (bash-side parity).
function Write-BeaconSidFile {
    param(
        [string]$SidFile,
        [string]$Sid,
        [string]$Who,
        [string]$Cwd,
        [string]$Source,
        [string]$Host_,
        [string]$State,
        $Task,
        $Msg,
        [bool]$Identity = $true,
        $Reason
    )
    try {
        $rec = Get-BeaconExistingRecord $SidFile
        $rec["sid"] = $Sid
        # source/host: invariant per adapter process, always (re)written
        # regardless of the identity flag below.
        $rec["source"] = $Source
        $rec["host"] = $Host_
        if ($Identity) {
            $rec["who"] = $Who
            $rec["cwd"] = $Cwd
        } else {
            if (-not $rec.ContainsKey("who")) { $rec["who"] = $Who }
            if (-not $rec.ContainsKey("cwd")) { $rec["cwd"] = $Cwd }
        }
        $rec["state"] = $State
        $rec["ts"] = [int64]([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())
        if ($null -ne $Task) { $rec["task"] = $Task } elseif (-not $rec.ContainsKey("task")) { $rec["task"] = "" }
        if ($null -ne $Msg) { $rec["msg"] = $Msg } elseif (-not $rec.ContainsKey("msg")) { $rec["msg"] = "" }
        # `reason` qualifies a `waiting` record only -- "permission" or
        # "phase_done" (see docs/event-schema.md "reason"). $null means
        # "leave whatever's already on file alone" (used by `touch`, which
        # never changes state either); every op that decides a state passes
        # $Reason explicitly ("" clears it for a non-waiting state -- same
        # convention as $Task/$Msg). Mirrors beacon_adapter_engine.py.
        if ($null -ne $Reason) { $rec["reason"] = $Reason } elseif (-not $rec.ContainsKey("reason")) { $rec["reason"] = "" }

        $json = ($rec | ConvertTo-Json -Compress)
        $tmp = "$SidFile.tmp"
        [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
        Move-Item -Path $tmp -Destination $SidFile -Force  # atomic rename on same volume
    } catch {
        Write-BeaconDebugLog $script:BeaconStateDir "beacon: sid write failed: $_"
    }
}

# ---------------------------------------------------------------------------
# Internal per-main-session tracking (main_turn + active subagent count).
# Lives entirely under $StateDir ("agents\<sid>.json"), separate from the
# sid file -- this is adapter-private bookkeeping, not part of the widget's
# contract. Guarded with a named, cross-process Mutex so a burst of
# concurrent subagent_start/subagent_stop invocations can't lose an
# increment/decrement to a race.
# ---------------------------------------------------------------------------
function Get-BeaconAgentStatePath([string]$AgentsDir, [string]$ForSid) {
    $safe = ($ForSid -replace '[^A-Za-z0-9_\-]', '_')
    if (-not $safe) { $safe = "default" }
    return (Join-Path $AgentsDir "$safe.json")
}

function Get-BeaconAgentMutexName([string]$ForSid) {
    $safe = ($ForSid -replace '[^A-Za-z0-9_\-]', '_')
    if (-not $safe) { $safe = "default" }
    return "Global\BeaconAgentState_$safe"
}

function Get-BeaconAgentState([string]$Path) {
    $default = @{ main_turn = "ended"; agents = @(); anon = 0 }
    if (-not $Path -or -not (Test-Path $Path)) { return $default }
    try {
        $raw = Get-Content $Path -Raw -ErrorAction Stop
        if ([string]::IsNullOrWhiteSpace($raw)) { return $default }
        $j = $raw | ConvertFrom-Json -ErrorAction Stop
        $st = @{
            main_turn = if ($j.main_turn) { [string]$j.main_turn } else { "ended" }
            agents    = @()
            anon      = 0
        }
        if ($j.agents) { $st.agents = @($j.agents | ForEach-Object { [string]$_ }) }
        if ($null -ne $j.anon) {
            $n = 0
            if ([int]::TryParse([string]$j.anon, [ref]$n) -and $n -ge 0) { $st.anon = $n }
        }
        return $st
    } catch {
        return $default
    }
}

function Save-BeaconAgentState([string]$Path, $St) {
    try {
        $tmp = "$Path.tmp"
        $json = (@{ main_turn = $St.main_turn; agents = @($St.agents); anon = $St.anon } | ConvertTo-Json -Compress)
        [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
        Move-Item -Path $tmp -Destination $Path -Force
    } catch {
        Write-BeaconDebugLog $script:BeaconStateDir "beacon: agent-state write failed: $_"
    }
}

# Load, lock (named Mutex), mutate($state)->$state, save, unlock. $Mutate
# must be pure/best-effort; any exception inside is swallowed (never-raise
# contract) and the pre-mutation state is returned as-is.
function Update-BeaconAgentState([string]$AgentsDir, [string]$ForSid, [scriptblock]$Mutate) {
    $path = Get-BeaconAgentStatePath $AgentsDir $ForSid
    $mutexName = Get-BeaconAgentMutexName $ForSid
    $mutex = $null
    $acquired = $false
    try {
        $mutex = New-Object System.Threading.Mutex($false, $mutexName)
        $acquired = $mutex.WaitOne(5000)
        $st = Get-BeaconAgentState $path
        $st = & $Mutate $st
        Save-BeaconAgentState $path $st
        return $st
    } catch {
        Write-BeaconDebugLog $script:BeaconStateDir "beacon: agent-state lock/mutate failed: $_"
        return (Get-BeaconAgentState $path)
    } finally {
        if ($mutex -ne $null) {
            try { if ($acquired) { $mutex.ReleaseMutex() } } catch {}
            try { $mutex.Dispose() } catch {}
        }
    }
}

function Get-BeaconActiveCount($St) {
    $n = 0
    if ($St.agents) { $n = @($St.agents).Count }
    $anon = 0
    if ($St.anon) { $anon = [Math]::Max(0, [int]$St.anon) }
    return $n + $anon
}

# ---------------------------------------------------------------------------
# Invoke-BeaconAdapterEvent -- the single entry point an adapter calls per
# event, after building the normalized envelope. Performs the sid-file
# write, the working/waiting/bg_done state machine, and fires a toast when
# warranted. Returns nothing; never raises.
# ---------------------------------------------------------------------------
function Invoke-BeaconAdapterEvent {
    param(
        [hashtable]$Envelope,
        [string]$SessionsDir,
        [string]$ConfigPath,
        [string]$StateDir,
        [string]$HostName,
        [string]$SourceName
    )
    $script:BeaconStateDir = $StateDir
    try {
        $agentsDir = Join-Path $StateDir "agents"
        try { New-Item -ItemType Directory -Force -Path $agentsDir | Out-Null } catch {}
        try { New-Item -ItemType Directory -Force -Path $SessionsDir | Out-Null } catch {}

        $sid = if ($Envelope.ContainsKey("sid")) { [string]$Envelope["sid"] } else { "default" }
        $cwd = [string]$Envelope["cwd"]
        $label = [string]$Envelope["label"]
        $sidTag = if ($sid -and $sid -ne "default" -and $sid.Length -ge 4) { $sid.Substring($sid.Length - 4) } else { "" }
        $who = if ($sidTag) { "$label #$sidTag" } else { $label }

        $sidFile = Join-Path $SessionsDir "$sid.json"
        $toastLevel = Get-BeaconToastLevel $ConfigPath

        switch ($Envelope["op"]) {
            "turn_start" {
                $rawTask = [string]$Envelope["rawTask"]
                $taskOpaque = [bool]$Envelope["taskOpaque"]
                $task = $null
                if (-not $taskOpaque) {
                    $task = ($rawTask -split '\s+' | Where-Object { $_ -ne "" }) -join ' '
                    if ($task.Length -gt 40) { $task = $task.Substring(0, 40) }
                }
                Update-BeaconAgentState $agentsDir $sid { param($st) $st.main_turn = "working"; return $st } | Out-Null
                Write-BeaconSidFile -SidFile $sidFile -Sid $sid -Who $who -Cwd $cwd -Source $SourceName -Host_ $HostName -State "working" -Task $task -Msg "" -Reason ""
                # turn_start never toasts
            }
            "notify" {
                $msg = [string]$Envelope["notifyMsg"]
                $existing = Get-BeaconExistingRecord $sidFile
                $currentState = $null
                if ($existing.ContainsKey("state")) { $currentState = [string]$existing["state"] }
                if ($currentState -ne "bg_done") {
                    $agentStatePath = Get-BeaconAgentStatePath $agentsDir $sid
                    $st = Get-BeaconAgentState $agentStatePath
                    $count = Get-BeaconActiveCount $st
                    $newState = $null
                    $newReason = ""
                    if ($st.main_turn -eq "working") {
                        # Genuine mid-turn ask -- always red, regardless of
                        # subagent count.
                        $newState = "waiting"
                        $newReason = "permission"
                    } else {
                        $newState = if ($count -eq 0) { "waiting" } else { "working" }
                        # Idle nudge after the turn already ended: red only
                        # when nothing's running (phase_done).
                        $newReason = if ($newState -eq "waiting") { "phase_done" } else { "" }
                    }
                    Write-BeaconSidFile -SidFile $sidFile -Sid $sid -Who $who -Cwd $cwd -Source $SourceName -Host_ $HostName -State $newState -Task $null -Msg $null -Identity $false -Reason $newReason
                }
                if ($toastLevel -in @("red", "all")) {
                    Send-BeaconToast "$([char]0x23F3) $who — input needed" $msg
                }
            }
            "turn_end" {
                $rawLastMsg = [string]$Envelope["rawLastMsg"]
                $last = Get-BeaconSnippet $rawLastMsg

                $st = Update-BeaconAgentState $agentsDir $sid { param($st) $st.main_turn = "ended"; return $st }
                $count = Get-BeaconActiveCount $st

                $newState = if ($count -gt 0) { "working" } else { "waiting" }
                # Stop with nothing left running is the "phase_done" red --
                # the turn itself just ended, not a mid-turn permission ask.
                $newReason = if ($newState -eq "waiting") { "phase_done" } else { "" }
                Write-BeaconSidFile -SidFile $sidFile -Sid $sid -Who $who -Cwd $cwd -Source $SourceName -Host_ $HostName -State $newState -Task $null -Msg $last -Identity $false -Reason $newReason
                if ($toastLevel -eq "all") {
                    $body = if ($last) { $last } else { "Task finished" }
                    Send-BeaconToast "$([char]0x2705) $who — done" $body
                }
            }
            "subagent_start" {
                $agentId = [string]$Envelope["agentId"]
                Update-BeaconAgentState $agentsDir $sid {
                    param($st)
                    if ($agentId) {
                        if (@($st.agents) -notcontains $agentId) { $st.agents = @($st.agents) + @($agentId) }
                    } else {
                        $st.anon = [Math]::Max(0, [int]$st.anon) + 1
                    }
                    return $st
                } | Out-Null
                # count is now >=1 by construction -- state stays/becomes working.
                Write-BeaconSidFile -SidFile $sidFile -Sid $sid -Who $who -Cwd $cwd -Source $SourceName -Host_ $HostName -State "working" -Task $null -Msg $null -Identity $false -Reason ""
            }
            "subagent_stop" {
                $agentId = [string]$Envelope["agentId"]
                # exitReason is accepted for parity/future use -- not
                # currently used to distinguish an error exit from a normal
                # completion (mirrors legacy behavior).
                $exitReason = [string]$Envelope["exitReason"]

                $st = Update-BeaconAgentState $agentsDir $sid {
                    param($st)
                    if ($agentId -and (@($st.agents) -contains $agentId)) {
                        $st.agents = @($st.agents | Where-Object { $_ -ne $agentId })
                    } elseif ($st.anon -and [int]$st.anon -gt 0) {
                        $st.anon = [int]$st.anon - 1
                    }
                    return $st
                }
                $count = Get-BeaconActiveCount $st
                $mainTurn = $st.main_turn

                if ($count -eq 0 -and $mainTurn -eq "ended") {
                    Write-BeaconSidFile -SidFile $sidFile -Sid $sid -Who $who -Cwd $cwd -Source $SourceName -Host_ $HostName -State "bg_done" -Task $null -Msg $null -Identity $false -Reason ""
                } else {
                    Write-BeaconSidFile -SidFile $sidFile -Sid $sid -Who $who -Cwd $cwd -Source $SourceName -Host_ $HostName -State "working" -Task $null -Msg $null -Identity $false -Reason ""
                }
            }
            "touch" {
                # Keep-alive (v2 wrap-up Pass B -- see docs/lamp-semantics.md
                # "State-aware staleness" / adapters/claude/README.md
                # "Keep-alive"): re-stamp `ts` on the EXISTING session
                # record without changing its state or any other field.
                # Bound to PreToolUse/PostToolUse -- a long "working" turn is
                # long because it's calling tools, so this keeps `ts` fresh
                # across those tool calls without any background process.
                #
                # Never creates a new record and never fabricates/changes
                # state: if no session file exists yet (e.g. this event
                # somehow arrives before turn_start ever wrote one), there is
                # nothing to keep alive, so this is a silent no-op rather
                # than inventing a state turn_start never set. touch never
                # toasts.
                $existing = Get-BeaconExistingRecord $sidFile
                if ($existing.ContainsKey("state") -and $existing["state"]) {
                    Write-BeaconSidFile -SidFile $sidFile -Sid $sid -Who $who -Cwd $cwd -Source $SourceName -Host_ $HostName -State ([string]$existing["state"]) -Task $null -Msg $null -Identity $false
                }
            }
            "session_end" {
                # Closed-session zombie fix: a session that no longer exists
                # should contribute to NO lamp at all -- not stay "working"
                # until working_max_minutes, not linger red/amber until
                # stale/drop. Delete the sid file (the widget's contract) AND
                # this adapter's own private per-session bookkeeping file
                # (main_turn + active-subagent set), so a later session_id
                # reuse starts from a clean slate.
                #
                # Best-effort, never-raise: SessionEnd can fire on a
                # perfectly normal exit, and the sid file/bookkeeping may
                # already be gone -- a missing file is a silent no-op, not an
                # error. Never toasts.
                try { Remove-Item -Path $sidFile -Force -ErrorAction SilentlyContinue } catch {}
                $agentStatePath = Get-BeaconAgentStatePath $agentsDir $sid
                try { Remove-Item -Path $agentStatePath -Force -ErrorAction SilentlyContinue } catch {}
            }
            default {
                # Unknown/unmapped op -- silently ignored (never-raise contract).
            }
        }
    } catch {
        Write-BeaconDebugLog $StateDir "beacon: unhandled error in Invoke-BeaconAdapterEvent: $_"
    }
}
