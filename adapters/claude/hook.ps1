<#
.SYNOPSIS
  Beacon hook -- native Windows Claude Code adapter.

.DESCRIPTION
  Same events, file format and never-raise contract as adapters/claude/hook.sh,
  with an earlier set of state rules -- see docs/event-schema.en.md "Hook variant
  parity"
  (see docs/event-schema.md "The per-session sid file (the contract)", and
  docs/lamp-semantics.md for the full state machine) -- but for Claude Code
  running NATIVELY on Windows (no WSL involved).

  This is the ONLY tool-aware file in this chain (together with hook.sh, its
  WSL counterpart, and this file's own system-injected-prompt detection --
  see adapters/claude/README.md for exactly what's Claude-specific here). Its
  whole job: read Claude Code's hook payload, translate it into the
  tool-agnostic normalized envelope adapters/_lib/beacon-adapter.ps1 expects,
  and hand it off via Invoke-BeaconAdapterEvent. All of the actual
  working/waiting/bg_done state machine, the sid-file read-merge-write, and
  the toast mechanism live in adapters/_lib/ -- see that directory for the
  shared spec and docs/lamp-semantics.md for the full state-machine
  documentation.

  v2 protocol additions: every sid record also carries "source" (the agent
  tool -- $env:BEACON_SOURCE, default "claude") and "host" (this machine's
  name -- see docs/architecture-v2.md).

  Bound to UserPromptSubmit / Notification / Stop / SubagentStart /
  SubagentStop / PreToolUse / PostToolUse / SessionEnd -- the same eight
  events hook.sh handles (the middle two of those are the v2 wrap-up Pass B
  keep-alive -- see "touch" in the $opMap below; SessionEnd is the
  session-close zombie fix -- see "session_end" in the shared lib).

  NEVER-RAISE CONTRACT: every step is best-effort. All file writes and the
  whole JSON parse/merge/write path are wrapped in try/catch; the script
  always exits 0. It must never block or break a Claude Code turn -- if
  anything below fails, this hook simply produces no status update / no
  toast for that event.

.NOTES
  Bound via adapters/claude/install.sh (or manually, per docs/install.md),
  which points Windows' own %USERPROFILE%\.claude\settings.json at this file
  with:
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<path>\hook.ps1"
#>

$ErrorActionPreference = "SilentlyContinue"

# --- state dir + debug log (best-effort, never fatal) -----------------------
$stateDir = Join-Path $env:TEMP "claude-beacon"
try { New-Item -ItemType Directory -Force -Path $stateDir | Out-Null } catch {}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$libDir = Join-Path (Split-Path -Parent $scriptDir) "_lib"
. (Join-Path $libDir "beacon-adapter.ps1")

$rawInput = ""
try { $rawInput = [Console]::In.ReadToEnd() } catch {}
Write-BeaconDebugLog $stateDir $rawInput

try {
    $payload = $null
    try { $payload = $rawInput | ConvertFrom-Json -ErrorAction Stop } catch { $payload = $null }
    if (-not $payload) { exit 0 }

    $eventName = [string]$payload.hook_event_name

    # Claude Code's 8 hook events -> the shared lib's ops. PreToolUse/
    # PostToolUse both map to the generic "touch" keep-alive op (v2 wrap-up
    # Pass B -- see adapters/_lib/beacon-adapter.ps1's own "touch" case and
    # adapters/claude/README.md "Keep-alive"): re-stamps `ts` on whatever
    # state is already on file, never fabricates a transition. SessionEnd
    # maps to "session_end" -- the closed-session zombie fix: deletes the
    # sid file and its bookkeeping so a closed session contributes to no
    # lamp at all.
    $opMap = @{
        "UserPromptSubmit" = "turn_start"
        "Notification"     = "notify"
        "Stop"              = "turn_end"
        "SubagentStart"     = "subagent_start"
        "SubagentStop"      = "subagent_stop"
        "PreToolUse"        = "touch"
        "PostToolUse"       = "touch"
        "SessionEnd"        = "session_end"
    }
    if (-not $opMap.ContainsKey($eventName)) { exit 0 }
    $op = $opMap[$eventName]

    $sid = [string]$payload.session_id
    if ([string]::IsNullOrWhiteSpace($sid)) { $sid = "default" }
    $cwd = [string]$payload.cwd
    if ($cwd) { $cwd = $cwd.TrimEnd('/', '\') }
    $proj = if ($cwd) { Split-Path $cwd -Leaf } else { "" }
    if ([string]::IsNullOrWhiteSpace($proj)) { $proj = "claude" }

    # --- `who`-label discriminator (before the shared lib appends #<sid tail>) --
    $agent = [string]$payload.agent_type
    if ($agent) { $agent = $agent.Trim() }
    $label = if ($agent) { $agent } else { $proj }

    # --- pid liveness (Linux/WSL-only for now) --------------------------------
    # adapters/claude/hook.sh (the WSL counterpart) also stamps `session_pid`/
    # `session_pid_start` onto the envelope by walking /proc, which
    # serve/beacon_serve.py's pid-liveness reaper uses to drop a `working`
    # record whose owning process died/was suspended (see
    # docs/event-schema.md "pid"/"pid_start"). There is no Windows
    # equivalent implemented here yet -- records this hook writes simply omit
    # `pid`/`pid_start`, so the reaper always passes them through unchanged
    # (safe, unchanged behavior; see docs/serve.md "Pid-liveness reaper").

    # --- source/host (v2 protocol additions) ---------------------------------
    $beaconSource = if ($env:BEACON_SOURCE) { $env:BEACON_SOURCE } else { "claude" }
    $beaconHost = $env:COMPUTERNAME
    if (-not $beaconHost) {
        try { $beaconHost = [System.Net.Dns]::GetHostName() } catch { $beaconHost = "unknown" }
    }
    if (-not $beaconHost) { $beaconHost = "unknown" }

    # --- system-injected / non-user prompt detection (Claude-only quirk) ----
    # Claude Code delivers certain harness-internal wakeups (e.g. background
    # task-completion notifications) as a UserPromptSubmit event whose
    # `prompt` is NOT something the user typed -- it's harness/system text
    # (confirmed example: it literally starts with
    # "<task-notification>\n<task-id>..."). Setting taskOpaque=$true tells
    # the shared lib to preserve whatever `task` is already on file instead
    # of overwriting it with this noise. See adapters/claude/README.md.
    $script:BeaconSystemPromptMarkers = @(
        "<task-notification",
        "<system-reminder",
        "[system notification",
        "<agent-message",
        "another claude session sent a message",
        "not user input"  # substring match, not a prefix -- see below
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

    # --- build the normalized envelope and hand off to the shared lib -------
    $envelope = @{
        op    = $op
        sid   = $sid
        cwd   = $cwd
        label = $label
    }

    switch ($op) {
        "turn_start" {
            $prompt = [string]$payload.prompt
            if ($prompt) { $prompt = $prompt.Trim() }
            $envelope["rawTask"] = $prompt
            $envelope["taskOpaque"] = Test-BeaconSystemPrompt $prompt
        }
        "notify" {
            $msg = [string]$payload.message
            # Claude Code's own default message text when the payload
            # doesn't carry one -- a Claude-specific default, so it's
            # applied here rather than in the tool-agnostic shared lib.
            if (-not $msg) { $msg = "Claude needs your input" }
            $envelope["notifyMsg"] = $msg
        }
        "turn_end" {
            $envelope["rawLastMsg"] = [string]$payload.last_assistant_message
        }
        "subagent_start" {
            $agentId = [string]$payload.agent_id
            if ($agentId) { $agentId = $agentId.Trim() }
            $envelope["agentId"] = $agentId
        }
        "subagent_stop" {
            $agentId = [string]$payload.agent_id
            if ($agentId) { $agentId = $agentId.Trim() }
            $envelope["agentId"] = $agentId
            $exitReason = [string]$payload.exit_reason
            if ($exitReason) { $exitReason = $exitReason.Trim().ToLower() }
            $envelope["exitReason"] = $exitReason
        }
    }

    Invoke-BeaconAdapterEvent -Envelope $envelope -SessionsDir $sessionsDir -ConfigPath $configPath -StateDir $stateDir -HostName $beaconHost -SourceName $beaconSource
} catch {
    Write-BeaconDebugLog $stateDir "beacon: unhandled error: $_"
}

exit 0
