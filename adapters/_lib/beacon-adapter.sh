#!/usr/bin/env bash
# Beacon shared adapter library (bash) -- the tool-agnostic core of the
# producer stack, for an adapter written in bash. Meant to be `source`d by a
# tool adapter's hook.sh, never run directly. (The Claude Code adapter is
# written in Python and calls the engine in-process instead: see
# adapters/claude/hook.py and adapters/_lib/beacon_host.py, the Python twin of
# the helpers below.)
#
# Per the v2 wrap-up layout principle: the ONLY tool-aware component is the
# adapter (adapters/<tool>/hook.sh); this file and its sibling
# beacon_adapter_engine.py know nothing about any specific agent tool. A
# tool adapter's whole job is to:
#   1. parse its own tool's event payload,
#   2. translate it into the normalized envelope below,
#   3. call beacon_lib_process_event with that envelope, and fire a toast
#      with beacon_lib_fire_toast if it returns one.
#
# Extracted (identical semantics, not identical literal code) from the
# former single-file hook/beacon-hook.sh, which mixed Claude-specific event
# handling and this shared plumbing in one script. See adapters/TEMPLATE.md
# for how to write an adapter for a new tool.
#
# --- The normalized envelope (the contract between an adapter and this lib) -
# A single-line JSON object built by the adapter and passed as the first
# argument to beacon_lib_process_event:
#
#   {
#     "op": "turn_start|notify|turn_end|subagent_start|subagent_stop|touch|session_end",
#     "sid": "<session id>",
#     "cwd": "<absolute working dir, or "" -- turn_start/notify/turn_end>",
#     "label": "<who-label BEFORE the ' #<sid tail>' suffix -- turn_start/notify/turn_end>",
#     "raw_task": "<UNTRUNCATED prompt/task text -- turn_start only>",
#     "task_opaque": true|false,   # turn_start only: true = tool-internal/system-injected prompt, preserve existing task (see adapters/claude/README.md for Claude's own quirk here)
#     "notify_msg": "<already-defaulted message text -- notify only>",
#     "raw_last_msg": "<UNTRUNCATED last-assistant-message text -- turn_end only>",
#     "agent_id": "<subagent id, or "" -- subagent_start/subagent_stop only>",
#     "exit_reason": "<subagent exit reason, or "" -- subagent_stop only>"
#   }
#
# Optional keys; an adapter that cannot supply them keeps the older behaviour:
#   name, zellij_session, zellij_pane, distro   row name and jump target (any op)
#   notify_kind      "permission" | "idle" -- notify
#   running_agents   ids still running -- turn_end; replaces start/stop counting
#   running_other    count of other background tasks -- turn_end, subagent_stop
#   tool_phase       "pre" | "post", with tool_id and in_subagent -- touch
#   ask_user         question text, when the tool call itself asks the user -- touch
#
# `session_end` needs no extra fields beyond "sid" -- it deletes the sid file
# and this session's private bookkeeping (see beacon_adapter_engine.py's own
# "session_end" handler), it never writes a record.
#
# Field-length limits (task truncated to ~40 chars, msg to ~110 with an
# ellipsis) and the whole working/waiting/bg_done state machine are the
# shared engine's job (beacon_adapter_engine.py) -- an adapter never
# truncates these itself, it just hands over the raw text.
#
# --- The record schema (what ends up in ~/.beacon/sessions/<sid>.json) -----
# See docs/event-schema.en.md "The per-session sid file (the contract)" for
# every field.
#
# NEVER-RAISE CONTRACT: every function below is best-effort; failures are
# swallowed and never propagate to the calling adapter's `exit 0`.

# --- resolve the Windows profile dir (WSL only; cached) ---------------------
# Sets the global $BEACON_WIN_PROFILE_WSL (empty on failure -- callers
# degrade gracefully, e.g. the toast level falls back to its "red" default
# and, in windows-mount transport mode, the sid-file write is skipped).
beacon_lib_resolve_win_profile() {
  local state_dir="$1"
  local cache_file="$state_dir/winprofile.cache"
  BEACON_WIN_PROFILE_WSL=""
  if [ -s "$cache_file" ]; then
    BEACON_WIN_PROFILE_WSL="$(cat "$cache_file" 2>/dev/null)"
  fi
  if [ -z "$BEACON_WIN_PROFILE_WSL" ] || [ ! -d "$BEACON_WIN_PROFILE_WSL" ]; then
    local win_profile_raw
    win_profile_raw="$(cmd.exe /c "echo %USERPROFILE%" 2>/dev/null | tr -d '\r\n')"
    if [ -z "$win_profile_raw" ]; then
      win_profile_raw="$(powershell.exe -NoProfile -Command '$env:USERPROFILE' 2>/dev/null | tr -d '\r\n')"
    fi
    if [ -n "$win_profile_raw" ]; then
      BEACON_WIN_PROFILE_WSL="$(wslpath -u "$win_profile_raw" 2>/dev/null)"
    fi
    # cache whatever we resolved (even empty is fine -- we just re-resolve
    # next time)
    if [ -n "$BEACON_WIN_PROFILE_WSL" ]; then
      printf '%s' "$BEACON_WIN_PROFILE_WSL" >"$cache_file" 2>/dev/null
    fi
  fi
}

# --- resolve sessions_dir / config_path for this invocation ------------------
# Reads $BEACON_TRANSPORT (default "local") and $BEACON_LOCAL_SESSIONS_DIR
# (default $HOME/.beacon/sessions), same v2 Phase 1 semantics as before (see
# docs/event-schema.md "sid 文件写入位置"/"sid-file write location"). Sets
# globals $BEACON_SESSIONS_DIR_RESOLVED, $BEACON_CONFIG_PATH_RESOLVED.
beacon_lib_setup_transport() {
  local state_dir="$1"
  local transport_mode="${BEACON_TRANSPORT:-local}"
  beacon_lib_resolve_win_profile "$state_dir"

  # config_path (the widget's config.json, read only for the "toast" level)
  # still lives on the Windows side regardless of transport_mode.
  BEACON_CONFIG_PATH_RESOLVED=""
  if [ -n "$BEACON_WIN_PROFILE_WSL" ]; then
    BEACON_CONFIG_PATH_RESOLVED="$BEACON_WIN_PROFILE_WSL/.beacon/config.json"
  fi

  BEACON_SESSIONS_DIR_RESOLVED=""
  if [ "$transport_mode" = "windows-mount" ]; then
    if [ -n "$BEACON_WIN_PROFILE_WSL" ]; then
      BEACON_SESSIONS_DIR_RESOLVED="$BEACON_WIN_PROFILE_WSL/.beacon/sessions"
    fi
  else
    BEACON_SESSIONS_DIR_RESOLVED="${BEACON_LOCAL_SESSIONS_DIR:-$HOME/.beacon/sessions}"
  fi
  if [ -n "$BEACON_SESSIONS_DIR_RESOLVED" ]; then
    mkdir -p "$BEACON_SESSIONS_DIR_RESOLVED" 2>/dev/null
  fi
}

# --- logs (best-effort, never fatal) -----------------------------------------
# Keeps one previous generation once a log passes the limit (bytes).
beacon_lib_cap_log() {
  local size
  size="$(stat -c %s "$1" 2>/dev/null || echo 0)"
  [ "$size" -gt "$2" ] && mv -f "$1" "$1.1" 2>/dev/null
  return 0
}

# Off by default: the payload holds whole prompts and tool inputs. Turn it on
# with BEACON_DEBUG=1 or by creating $HOME/.beacon/debug. The file is private
# to the user and rotates once at 5 MB.
beacon_lib_debug_log() {
  local state_dir="$1" line="$2"
  [ "${BEACON_DEBUG:-0}" = 1 ] || [ -e "$HOME/.beacon/debug" ] || return 0
  beacon_lib_cap_log "$state_dir/debug.log" 5242880
  {
    printf '%s | ' "$(date '+%H:%M:%S' 2>/dev/null)"
    printf '%s\n' "$line"
  } >>"$state_dir/debug.log" 2>/dev/null
}

# --- run the shared engine ----------------------------------------------------
# Args: envelope_json state_dir sessions_dir config_path host source
# Prints "TITLE<TAB>BODY" on stdout when a toast should fire (empty => no
# toast). Always returns 0 -- the caller never needs to check.
beacon_lib_process_event() {
  local envelope="$1" state_dir="$2" sessions_dir="$3" config_path="$4" host="$5" source="$6"
  local lib_dir
  lib_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
  local py_bin
  py_bin="$(command -v python3 2>/dev/null || echo /usr/bin/python3)"
  CC_ENVELOPE="$envelope" \
  BEACON_SESSIONS_DIR="$sessions_dir" \
  BEACON_CONFIG_PATH="$config_path" \
  BEACON_STATE_DIR="$state_dir" \
  BEACON_HOST_NAME="$host" \
  BEACON_SOURCE_NAME="$source" \
  "$py_bin" "$lib_dir/beacon_adapter_engine.py" 2>>"$state_dir/error.log"
  return 0
}

# --- fire a Windows toast (WinRT via powershell.exe) -------------------------
# Args: title body state_dir. Run in the foreground (not backgrounded):
# Claude Code (and, presumably, any other tool's harness) reaps a hook's
# detached children the instant the hook returns, so a backgrounded toast
# can get killed before Show() runs.
beacon_lib_fire_toast() {
  local title="$1" body="$2" state_dir="$3"
  CC_TITLE="$title" CC_BODY="$body" WSLENV="CC_TITLE:CC_BODY" \
  powershell.exe -NoProfile -WindowStyle Hidden -Command '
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
  ' >>"$state_dir/ps.log" 2>&1
  return 0
}
