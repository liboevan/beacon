#!/usr/bin/env bash
# Beacon hook uninstaller (WSL) -- reverses hook/install.sh, and the widget's
# login-startup shortcut as a courtesy, for the WSL host in one step.
#
# THIS SCRIPT IS PROVIDED BUT IS NOT RUN AUTOMATICALLY. Run it yourself when
# you want to remove Beacon.
#
# What it does:
#   1. Backs up ~/.claude/settings.json before touching it (same
#      settings.json.beacon-backup-<ts> convention as install.sh).
#   2. Removes ONLY Beacon's command entries (matched by this repo's
#      hook/beacon-hook.sh absolute path) from the UserPromptSubmit / Notification
#      / Stop hook groups. Any other hook bound on those events is left
#      completely untouched, as is every other settings.json key. A
#      hook-group that only ever contained Beacon's entry is dropped
#      entirely; groups with other entries keep those entries; already-empty
#      groups are left as-is.
#   3. Best-effort removes the Windows login-startup shortcut
#      (%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Beacon.lnk)
#      via powershell.exe interop. This step never fails the script -- if
#      Windows interop isn't reachable, it's silently skipped.
#
# Reversible: re-run hook/install.sh (and windows/install.ps1 for the
# shortcut) to reinstate.

set -euo pipefail

SETTINGS_FILE="${CLAUDE_SETTINGS_FILE:-$HOME/.claude/settings.json}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BEACON_SH="$SCRIPT_DIR/beacon-hook.sh"

if [ ! -f "$SETTINGS_FILE" ]; then
  echo "no settings.json at $SETTINGS_FILE -- nothing to uninstall"
else
  ts="$(date +%Y%m%d%H%M%S)"
  backup="${SETTINGS_FILE}.beacon-backup-${ts}"
  cp "$SETTINGS_FILE" "$backup"
  echo "backed up settings.json -> $backup"

  PY_BIN="$(command -v python3 || echo /usr/bin/python3)"
  BEACON_SH_PATH="$BEACON_SH" "$PY_BIN" - "$SETTINGS_FILE" <<'PY'
import json, os, sys

path = sys.argv[1]
beacon_cmd = os.environ["BEACON_SH_PATH"]

with open(path) as f:
    cfg = json.load(f)

hooks = cfg.get("hooks", {})
removed_any = False

for event in ("UserPromptSubmit", "Notification", "Stop"):
    groups = hooks.get(event)
    if not isinstance(groups, list):
        continue
    new_groups = []
    for g in groups:
        hook_list = g.get("hooks", [])
        kept = [h for h in hook_list if h.get("command") != beacon_cmd]
        if len(kept) != len(hook_list):
            removed_any = True
        if kept:
            g = dict(g)
            g["hooks"] = kept
            new_groups.append(g)
        elif not hook_list:
            new_groups.append(g)
        # else: group only ever held Beacon's entry and is now empty -- drop it
    hooks[event] = new_groups

cfg["hooks"] = hooks

with open(path, "w") as f:
    json.dump(cfg, f, indent=2)
    f.write("\n")

print("Beacon hook binding removed." if removed_any else "Beacon was not bound -- nothing to remove.")
PY
fi

# Best-effort courtesy cleanup: remove the Windows startup shortcut too (the
# widget side of the install). Never fatal for this script either way.
powershell.exe -NoProfile -Command '
  $p = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Startup\Beacon.lnk"
  if (Test-Path $p) { Remove-Item -Force $p; Write-Host "removed startup shortcut: $p" }
  else { Write-Host "no startup shortcut found" }
' 2>/dev/null || echo "note: could not reach powershell.exe -- startup shortcut (if any) was not checked/removed"

echo "done."
