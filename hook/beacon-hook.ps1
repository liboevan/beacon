<#
.SYNOPSIS
  Beacon hook -- native Windows Claude Code -> per-session status file +
  optional Windows toast.

.DESCRIPTION
  Same behavior, schema, and never-raise contract as hook/beacon-hook.sh (see
  docs/event-schema.md "The per-session sid file (the contract)", and
  docs/lamp-semantics.md for the full state machine this implements) -- but
  for Claude Code running
  NATIVELY on Windows (no WSL involved). There is no cross-OS
  profile-resolution step here: state is written straight to the local
  %USERPROFILE%\.beacon\sessions\<sid>.json, and the toast fires in-process
  instead of being shelled out to from bash.

  Bound to UserPromptSubmit / Notification / Stop / SubagentStart /
  SubagentStop -- the same five events hook/beacon-hook.sh handles.

  Per MAIN session (keyed by session_id), this hook tracks two bits of
  internal state (never exposed to the widget directly, just used to decide
  what to write to the sid file):
    - main_turn: "working" after UserPromptSubmit, "ended" after Stop.
    - active subagent count: SubagentStart adds (by agent_id), SubagentStop
      removes. See "agents\<sid>.json" below.

  The sid file's "state" field is always exactly ONE of:
    - "working"  (widget renders green) -- main_turn=="working", OR
      active subagent count > 0.
    - "waiting"  (widget renders red)   -- main_turn=="ended" AND count==0
      (your turn to respond); also set on a Notification whenever
      main_turn=="working" (a genuine mid-turn input/permission request --
      see the Notification row below, this fires REGARDLESS of subagent
      count), or when main_turn=="ended" AND count==0 (an idle "waiting for
      input" nudge with nothing running).
    - "bg_done"  (widget renders amber) -- the moment the LAST subagent
      finishes (SubagentStop brings count to 0) while main_turn=="ended": a
      background completion. Persists until the next UserPromptSubmit
      (-> working) or staleness (widget-side cutoff) -- and, notably, is NOT
      cleared by an idle Notification (see the Notification row below).

  Transition table (identical to beacon-hook.sh):
    UserPromptSubmit -> working (clears any waiting/bg_done)
    Stop             -> working if count>0, else waiting
    Notification     -> if the sid file's CURRENT state is already bg_done,
                         left UNCHANGED (an idle "waiting for input"
                         Notification firing after a background completion
                         must not demote the more-informative amber signal
                         back down to red). Otherwise: if main_turn=="working"
                         (Claude is mid-turn and genuinely blocked on a
                         choice/permission from the user) -> waiting,
                         REGARDLESS of active-subagent count -- a genuine
                         input request always shows red, even with a
                         background subagent still running. Else
                         (main_turn=="ended", i.e. an idle "waiting for
                         input" nudge after the turn already ended, not a
                         real mid-turn ask) -> waiting if count==0, else
                         working (a subagent is still chugging away, so the
                         work isn't actually done yet -- green, not a false
                         red)
    SubagentStart     -> count++; state stays working
    SubagentStop      -> count--; bg_done if count==0 AND main ended, else
                         working. exit_reason=="error" is, for now, treated
                         the same as a normal completion (bg_done).

  bg_done persists through idle notifications: once a session reaches
  bg_done, Claude Code's own ~60s idle "waiting for input" Notification
  would otherwise fire and (via the count==0 -> waiting branch above)
  silently demote amber back to red, discarding "a background task
  completed" in favor of the less-informative "nothing is running" signal.
  The Notification handler checks the sid file's current state FIRST and
  short-circuits (no write at all) when it's bg_done. bg_done still clears
  normally on UserPromptSubmit/SubagentStart (-> working), Stop, or
  staleness (widget-side cutoff) -- only the idle-Notification demotion
  path is suppressed.

  NEVER-RAISE CONTRACT: every step is best-effort. All file writes and the
  whole JSON parse/merge/write path are wrapped in try/catch; the script
  always exits 0. It must never block or break a Claude Code turn -- if
  anything below fails, this hook simply produces no status update / no
  toast for that event.

.NOTES
  Bound via windows\install-hook.ps1, which points Windows' own
  %USERPROFILE%\.claude\settings.json at this file with:
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<path>\beacon-hook.ps1"
#>

$ErrorActionPreference = "SilentlyContinue"

# --- state dir + debug log (best-effort, never fatal) -----------------------
$stateDir = Join-Path $env:TEMP "claude-beacon"
try { New-Item -ItemType Directory -Force -Path $stateDir | Out-Null } catch {}

function Write-BeaconDebugLog([string]$line) {
    try {
        $ts = Get-Date -Format "HH:mm:ss"
        Add-Content -Path (Join-Path $stateDir "debug.log") -Value "$ts | $line" -ErrorAction SilentlyContinue
    } catch {}
}

$rawInput = ""
try { $rawInput = [Console]::In.ReadToEnd() } catch {}
Write-BeaconDebugLog $rawInput

try {
    $payload = $null
    try { $payload = $rawInput | ConvertFrom-Json -ErrorAction Stop } catch { $payload = $null }
    if (-not $payload) { exit 0 }

    $eventName = [string]$payload.hook_event_name
    $sid = [string]$payload.session_id
    if ([string]::IsNullOrWhiteSpace($sid)) { $sid = "default" }
    $cwd = [string]$payload.cwd
    if ($cwd) { $cwd = $cwd.TrimEnd('/', '\') }
    $proj = if ($cwd) { Split-Path $cwd -Leaf } else { "" }
    if ([string]::IsNullOrWhiteSpace($proj)) { $proj = "claude" }

    # --- `who` discriminator (mirrors beacon-hook.sh) -----------------------------
    $agent = [string]$payload.agent_type
    if ($agent) { $agent = $agent.Trim() }
    $label = if ($agent) { $agent } else { $proj }
    $sidTag = if ($sid -and $sid -ne "default" -and $sid.Length -ge 4) { $sid.Substring($sid.Length - 4) } else { "" }
    $who = if ($sidTag) { "$label #$sidTag" } else { $label }

    function Get-BeaconSnippet([string]$s, [int]$n = 110) {
        if (-not $s) { return "" }
        $s = ($s -split '\s+' | Where-Object { $_ -ne "" }) -join ' '
        if ($s.Length -gt $n) { return $s.Substring(0, $n - 1) + [char]0x2026 }
        return $s
    }

    # --- system-injected / non-user prompt detection (mirrors beacon-hook.sh) ---
    # Claude Code delivers certain harness-internal wakeups (e.g. background
    # task-completion notifications) as a UserPromptSubmit event whose
    # `prompt` is NOT something the user typed -- it's harness/system text
    # (confirmed example: it literally starts with
    # "<task-notification>\n<task-id>..."). If that's allowed to overwrite
    # `task`, the widget's tooltip shows noise like
    # "<task-notification> <task_id>" instead of the last real prompt.
    # Detect these and, if matched, leave `task` alone ($null tells
    # Write-BeaconSidFile to preserve whatever was already on file) -- state
    # still becomes "working" (the session genuinely is processing the
    # wake), just the label isn't polluted.
    #
    # Small, clearly-commented list so it's easy to extend as new
    # system-injected prompt shapes turn up. Kept identical to
    # SYSTEM_PROMPT_MARKERS in beacon-hook.sh.
    $script:BeaconSystemPromptMarkers = @(
        "<task-notification",
        "<system-reminder",
        "[system notification",
        "not user input"  # substring match, not a prefix -- see Test-BeaconSystemPrompt
    )

    function Test-BeaconSystemPrompt([string]$p) {
        if (-not $p) { return $false }
        $low = $p.TrimStart().ToLowerInvariant()
        foreach ($marker in $script:BeaconSystemPromptMarkers) {
            if ($marker -eq "not user input") {
                if ($low.Contains($marker)) { return $true }
            } elseif ($low.StartsWith($marker)) {
                return $true
            }
        }
        return $false
    }

    # --- config (toast level only -- everything else is the widget's job) ---
    $beaconRoot = Join-Path $env:USERPROFILE ".beacon"
    $sessionsDir = Join-Path $beaconRoot "sessions"
    $configPath = Join-Path $beaconRoot "config.json"
    try { New-Item -ItemType Directory -Force -Path $sessionsDir | Out-Null } catch {}

    # config.json ships (and the widget's first-run write produces) a fully
    # commented JSONC template -- see beacon.config.example.json /
    # BeaconConfig.ConfigTemplateJson -- so plain ConvertFrom-Json would
    # throw on the "//" comments and silently fall back to "red" via the
    # catch below, ignoring whatever toast level the user actually set until
    # something else (a drag, a Mode switch) strips the comments back out
    # via the widget's own read-modify-write. Stripping comments/trailing
    # commas here keeps this read in sync with the widget's tolerance so
    # "toast" is honored immediately even on an untouched first-run file.
    function Convert-BeaconJsoncToJson([string]$text) {
        $lines = $text -split "`n" | ForEach-Object {
            $idx = $_.IndexOf("//")
            if ($idx -ge 0) { $_.Substring(0, $idx) } else { $_ }
        }
        return ([string]::Join("`n", $lines)) -replace ',(\s*[}\]])', '$1'
    }

    $toastLevel = "red"
    if (Test-Path $configPath) {
        try {
            $raw = Get-Content $configPath -Raw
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

    # --- sid status file (the contract -- see docs/event-schema.md) ---
    $sidFile = Join-Path $sessionsDir "$sid.json"

    function Get-BeaconExistingRecord {
        if (-not (Test-Path $sidFile)) { return @{} }
        try {
            $j = Get-Content $sidFile -Raw | ConvertFrom-Json -ErrorAction Stop
            $h = @{}
            $j.PSObject.Properties | ForEach-Object { $h[$_.Name] = $_.Value }
            return $h
        } catch { return @{} }
    }

    # Read-merge-write the sid file. $task/$msg are nullable: $null means
    # "leave whatever's already on file alone" (defaulting to "" if the key
    # isn't present yet); an explicit value (including "") always overwrites.
    # $identity controls whether who/cwd are (re)written from this event's
    # payload -- SubagentStart/SubagentStop pass $false, since a subagent
    # event's own agent_type/cwd describe the SUBAGENT, not the parent
    # session, and must never clobber the parent session's identity.
    function Write-BeaconSidFile([string]$state, $task, $msg, [bool]$identity = $true) {
        try {
            $rec = Get-BeaconExistingRecord
            $rec["sid"] = $sid
            if ($identity) {
                $rec["who"] = $who
                $rec["cwd"] = $cwd
            } else {
                if (-not $rec.ContainsKey("who")) { $rec["who"] = $who }
                if (-not $rec.ContainsKey("cwd")) { $rec["cwd"] = $cwd }
            }
            $rec["state"] = $state
            $rec["ts"] = [int64]([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())
            if ($null -ne $task) { $rec["task"] = $task } elseif (-not $rec.ContainsKey("task")) { $rec["task"] = "" }
            if ($null -ne $msg) { $rec["msg"] = $msg } elseif (-not $rec.ContainsKey("msg")) { $rec["msg"] = "" }

            $json = ($rec | ConvertTo-Json -Compress)
            $tmp = "$sidFile.tmp"
            [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
            Move-Item -Path $tmp -Destination $sidFile -Force  # atomic rename on same volume, matches beacon-hook.sh
        } catch {
            Write-BeaconDebugLog "beacon: sid write failed: $_"
        }
    }

    function Send-BeaconToast([string]$title, [string]$body) {
        try {
            $body = ($body -split '\s+' | Where-Object { $_ -ne "" }) -join ' '
            [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime] | Out-Null
            [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom, ContentType=WindowsRuntime] | Out-Null
            $appId = "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe"
            $template = @"
<toast>
  <visual><binding template="ToastGeneric">
    <text>$title</text>
    <text>$body</text>
  </binding></visual>
</toast>
"@
            $xml = New-Object Windows.Data.Xml.Dom.XmlDocument
            $xml.LoadXml($template)
            $toast = New-Object Windows.UI.Notifications.ToastNotification $xml
            [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($appId).Show($toast)
        } catch {
            Write-BeaconDebugLog "beacon: toast failed: $_"
        }
    }

    # -------------------------------------------------------------------------
    # Internal per-main-session tracking (main_turn + active subagent count).
    # Lives entirely under $stateDir ("agents\<sid>.json"), separate from the
    # sid file written above -- this is hook-private bookkeeping, not part of
    # the widget's contract (mirrors beacon-hook.sh's
    # ${TMPDIR}/claude-beacon/agents/<sid>.json exactly, same shape).
    #
    # Guarded with a named, cross-process Mutex (the Windows-native
    # equivalent of beacon-hook.sh's flock on agents/<sid>.lock) so a burst
    # of concurrent SubagentStart/SubagentStop invocations can't lose an
    # increment/decrement to a race.
    # -------------------------------------------------------------------------
    $agentsDir = Join-Path $stateDir "agents"
    try { New-Item -ItemType Directory -Force -Path $agentsDir | Out-Null } catch {}

    function Get-BeaconAgentStatePath([string]$forSid) {
        # Sanitize -- session ids are expected to be simple tokens, but this
        # keeps a stray path-unsafe character from ever becoming a problem.
        $safe = ($forSid -replace '[^A-Za-z0-9_\-]', '_')
        if (-not $safe) { $safe = "default" }
        return (Join-Path $agentsDir "$safe.json")
    }

    function Get-BeaconAgentMutexName([string]$forSid) {
        $safe = ($forSid -replace '[^A-Za-z0-9_\-]', '_')
        if (-not $safe) { $safe = "default" }
        return "Global\BeaconAgentState_$safe"
    }

    function Get-BeaconAgentState([string]$path) {
        $default = @{ main_turn = "ended"; agents = @(); anon = 0 }
        if (-not $path -or -not (Test-Path $path)) { return $default }
        try {
            $raw = Get-Content $path -Raw -ErrorAction Stop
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

    function Save-BeaconAgentState([string]$path, $st) {
        try {
            $tmp = "$path.tmp"
            $json = (@{ main_turn = $st.main_turn; agents = @($st.agents); anon = $st.anon } | ConvertTo-Json -Compress)
            [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
            Move-Item -Path $tmp -Destination $path -Force
        } catch {
            Write-BeaconDebugLog "beacon: agent-state write failed: $_"
        }
    }

    # Load, lock (named Mutex), mutate($state)->$state, save, unlock. $mutate
    # must be pure/best-effort; any exception inside is swallowed
    # (never-raise contract) and the pre-mutation state is returned as-is.
    function Update-BeaconAgentState([string]$forSid, [scriptblock]$mutate) {
        $path = Get-BeaconAgentStatePath $forSid
        $mutexName = Get-BeaconAgentMutexName $forSid
        $mutex = $null
        $acquired = $false
        try {
            $mutex = New-Object System.Threading.Mutex($false, $mutexName)
            $acquired = $mutex.WaitOne(5000)
            $st = Get-BeaconAgentState $path
            $st = & $mutate $st
            Save-BeaconAgentState $path $st
            return $st
        } catch {
            Write-BeaconDebugLog "beacon: agent-state lock/mutate failed: $_"
            return (Get-BeaconAgentState $path)
        } finally {
            if ($mutex -ne $null) {
                try { if ($acquired) { $mutex.ReleaseMutex() } } catch {}
                try { $mutex.Dispose() } catch {}
            }
        }
    }

    function Get-BeaconActiveCount($st) {
        $n = 0
        if ($st.agents) { $n = @($st.agents).Count }
        $anon = 0
        if ($st.anon) { $anon = [Math]::Max(0, [int]$st.anon) }
        return $n + $anon
    }

    switch ($eventName) {
        "UserPromptSubmit" {
            $prompt = [string]$payload.prompt
            if ($prompt) { $prompt = $prompt.Trim() }
            $systemInjected = Test-BeaconSystemPrompt $prompt
            $task = $null
            if (-not $systemInjected) {
                $task = ($prompt -split '\s+' | Where-Object { $_ -ne "" }) -join ' '
                if ($task.Length -gt 40) { $task = $task.Substring(0, 40) }
            }

            Update-BeaconAgentState $sid { param($st) $st.main_turn = "working"; return $st } | Out-Null

            Write-BeaconSidFile "working" $task ""
            # UserPromptSubmit never toasts, at any level (matches beacon-hook.sh)
        }
        "Notification" {
            $msg = [string]$payload.message
            if (-not $msg) { $msg = "Claude needs your input" }
            # bg_done must never be demoted by an idle Notification: if the
            # sid file's CURRENT state is already bg_done (amber -- "come
            # look, a background task finished"), leave it completely
            # unchanged. Without this check, Claude Code's own ~60s idle
            # "waiting for input" Notification would fall through to the
            # count==0 -> waiting branch below and silently flip amber back
            # to red, discarding the more-informative "background
            # completion" signal.
            $existing = Get-BeaconExistingRecord
            $currentState = $null
            if ($existing.ContainsKey("state")) { $currentState = [string]$existing["state"] }
            if ($currentState -ne "bg_done") {
                # Read-only -- Notification doesn't touch main_turn or the
                # subagent set, only observes them.
                $agentStatePath = Get-BeaconAgentStatePath $sid
                $st = Get-BeaconAgentState $agentStatePath
                $count = Get-BeaconActiveCount $st
                $newState = $null
                if ($st.main_turn -eq "working") {
                    # A genuine mid-turn input/permission request -- Claude
                    # is still inside the main turn and is blocked on the
                    # user right now. Always red, regardless of whether a
                    # background subagent happens to be running at the same
                    # time: the subagent isn't what the user needs to look
                    # at, THIS is.
                    $newState = "waiting"
                } else {
                    # main_turn == "ended": this is an idle "waiting for
                    # input" nudge firing after the turn already ended, not
                    # a genuine mid-turn ask -- mirrors Stop's own count
                    # check. A subagent still running means the work is
                    # still in progress (green, not a false red); nothing
                    # running means it's genuinely your turn (red).
                    $newState = if ($count -eq 0) { "waiting" } else { "working" }
                }
                Write-BeaconSidFile $newState $null $null
            }
            if ($toastLevel -in @("red", "all")) {
                Send-BeaconToast "$([char]0x23F3) $who — input needed" $msg
            }
        }
        "Stop" {
            $last = Get-BeaconSnippet ([string]$payload.last_assistant_message)

            $st = Update-BeaconAgentState $sid { param($st) $st.main_turn = "ended"; return $st }
            $count = Get-BeaconActiveCount $st

            $newState = if ($count -gt 0) { "working" } else { "waiting" }
            Write-BeaconSidFile $newState $null $last  # keep existing task
            if ($toastLevel -eq "all") {
                $body = if ($last) { $last } else { "Task finished" }
                Send-BeaconToast "$([char]0x2705) $who — done" $body
            }
        }
        "SubagentStart" {
            $agentId = [string]$payload.agent_id
            if ($agentId) { $agentId = $agentId.Trim() }

            Update-BeaconAgentState $sid {
                param($st)
                if ($agentId) {
                    if (@($st.agents) -notcontains $agentId) { $st.agents = @($st.agents) + @($agentId) }
                } else {
                    $st.anon = [Math]::Max(0, [int]$st.anon) + 1
                }
                return $st
            } | Out-Null

            # count is now >=1 by construction -- state stays/becomes working.
            Write-BeaconSidFile "working" $null $null $false
        }
        "SubagentStop" {
            $agentId = [string]$payload.agent_id
            if ($agentId) { $agentId = $agentId.Trim() }
            # exit_reason is read for parity with beacon-hook.sh's payload
            # handling, but -- same as beacon-hook.sh -- is not currently
            # used to distinguish an error exit from a normal completion.
            $exitReason = [string]$payload.exit_reason
            if ($exitReason) { $exitReason = $exitReason.Trim().ToLower() }

            $st = Update-BeaconAgentState $sid {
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
                Write-BeaconSidFile "bg_done" $null $null $false
            } else {
                Write-BeaconSidFile "working" $null $null $false
            }
        }
        default {}
    }
} catch {
    Write-BeaconDebugLog "beacon: unhandled error: $_"
}

exit 0
