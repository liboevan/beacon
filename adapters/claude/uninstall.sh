#!/usr/bin/env bash
# Beacon Claude Code adapter uninstaller (WSL) -- reverses adapters/claude/install.sh.
#
# Same two modes as install.sh:
#   1. Production (default) -- run BY install/uninstall-adapter.sh claude.
#      Expects $BEACON_INSTALLED_ADAPTER_DIR (same generic contract as
#      install.sh -- see adapters/TEMPLATE.md) and unbinds ONLY
#      "$BEACON_INSTALLED_ADAPTER_DIR/hook.sh".
#   2. --dev -- unbinds this repo's own adapters/claude/hook.sh (bare
#      repo-path bind) -- the direct replacement for the old
#      hook/uninstall.sh dev-iteration path, including its courtesy cleanup
#      of the Windows login-startup shortcut (widget side of the install).
#
# THIS SCRIPT IS PROVIDED BUT IS NOT RUN AUTOMATICALLY.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEV_MODE=0
for arg in "$@"; do
  case "$arg" in
    --dev) DEV_MODE=1 ;;
    *)
      echo "unknown argument: $arg (only --dev is supported)" >&2
      exit 1
      ;;
  esac
done

CLAUDE_SETTINGS_FILE="${CLAUDE_SETTINGS_FILE:-$HOME/.claude/settings.json}"
PY_BIN="$(command -v python3 2>/dev/null || echo /usr/bin/python3)"

if [ "$DEV_MODE" = 1 ]; then
  BEACON_SH="$SCRIPT_DIR/hook.sh"
  BEACON_CMD="\"$BEACON_SH\""
else
  if [ -z "${BEACON_INSTALLED_ADAPTER_DIR:-}" ]; then
    echo "error: \$BEACON_INSTALLED_ADAPTER_DIR not set (expected to be run by install/uninstall-adapter.sh claude, or pass --dev)." >&2
    exit 1
  fi
  BEACON_SH="$BEACON_INSTALLED_ADAPTER_DIR/hook.sh"
  BEACON_HOME="${BEACON_HOME:-$HOME/.beacon}"
  SESSIONS_DIR="$BEACON_HOME/sessions"
  BEACON_CMD="BEACON_LOCAL_SESSIONS_DIR=\"$SESSIONS_DIR\" \"$BEACON_SH\""
fi

echo "== Beacon Claude adapter uninstall =="
echo "CLAUDE_SETTINGS_FILE: $CLAUDE_SETTINGS_FILE"
echo

if [ ! -f "$CLAUDE_SETTINGS_FILE" ]; then
  echo "no settings.json at $CLAUDE_SETTINGS_FILE -- nothing to unbind"
else
  ts="$(date +%Y%m%d%H%M%S)"
  backup="${CLAUDE_SETTINGS_FILE}.beacon-backup-${ts}"
  cp "$CLAUDE_SETTINGS_FILE" "$backup"
  echo "backed up settings.json -> $backup"

  BEACON_CMD="$BEACON_CMD" CLAUDE_SETTINGS_FILE="$CLAUDE_SETTINGS_FILE" "$PY_BIN" - <<'PY'
import json, os

path = os.environ["CLAUDE_SETTINGS_FILE"]
beacon_cmd = os.environ["BEACON_CMD"]

with open(path) as f:
    cfg = json.load(f)

hooks = cfg.get("hooks", {})
removed_any = False


def is_this_install(h):
    # The command binding, with or without the BEACON_INGEST_URL prefix that
    # `install.sh --relay` adds.
    cmd = h.get("command") if isinstance(h, dict) else None
    return isinstance(cmd, str) and (cmd == beacon_cmd or cmd.endswith(" " + beacon_cmd))


def is_http_binding(h):
    # What `install.sh --http` writes: an HTTP hook to beacon-serve's ingest.
    url = h.get("url") if isinstance(h, dict) else None
    return isinstance(h, dict) and h.get("type") == "http" and isinstance(url, str) and url.endswith("/event/claude")



for event in ("UserPromptSubmit", "Notification", "Stop", "SubagentStart", "SubagentStop", "PreToolUse", "PostToolUse", "SessionEnd"):
    groups = hooks.get(event)
    if not isinstance(groups, list):
        continue
    new_groups = []
    for g in groups:
        hook_list = g.get("hooks", [])
        kept = [h for h in hook_list if not is_this_install(h) and not is_http_binding(h)]
        if len(kept) != len(hook_list):
            removed_any = True
        if kept:
            g = dict(g)
            g["hooks"] = kept
            new_groups.append(g)
        elif not hook_list:
            new_groups.append(g)
        # else: group only ever held this binding -- drop it
    hooks[event] = new_groups

cfg["hooks"] = hooks

with open(path, "w") as f:
    json.dump(cfg, f, indent=2)
    f.write("\n")

print("Beacon hook binding removed." if removed_any else "Beacon was not bound at this path -- nothing to remove.")
PY
fi

if [ "$DEV_MODE" = 1 ]; then
  # Best-effort courtesy cleanup (dev-iteration convenience, mirrors the old
  # hook/uninstall.sh): remove the Windows login-startup shortcut too. Never
  # fatal for this script either way.
  powershell.exe -NoProfile -Command '
    $p = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Startup\Beacon.lnk"
    if (Test-Path $p) { Remove-Item -Force $p; Write-Host "removed startup shortcut: $p" }
    else { Write-Host "no startup shortcut found" }
  ' 2>/dev/null || echo "note: could not reach powershell.exe -- startup shortcut (if any) was not checked/removed"
fi

echo "done."
