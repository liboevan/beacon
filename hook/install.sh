#!/usr/bin/env bash
# Beacon hook installer (WSL) -- MERGES Beacon's UserPromptSubmit /
# Notification / Stop hook binding into ~/.claude/settings.json. Never
# clobbers the event binding: any other hook already bound on those events
# is left completely untouched, as is every other settings.json key.
#
# THIS SCRIPT IS PROVIDED BUT IS NOT RUN AS PART OF BUILDING BEACON. Run it
# yourself, deliberately, when you're ready to add Beacon.
#
# What it does:
#   1. Creates ~/.claude (and, if missing, an empty settings.json) so a
#      first-ever run has somewhere to write to.
#   2. Backs up ~/.claude/settings.json to settings.json.beacon-backup-<ts>
#      -- only if the file already existed (nothing to back up otherwise).
#   3. For each of UserPromptSubmit / Notification / Stop: APPENDS a new
#      hook-group binding this repo's hook/beacon-hook.sh (absolute path) UNLESS
#      that exact command is already bound somewhere on that event, in which
#      case it's a no-op for that event -- idempotent, never stacks
#      duplicate entries. Every pre-existing hook group/command on those
#      events, and every other settings.json key, is left completely
#      untouched.
#   4. If an existing (non-Beacon) binding is detected on any of those
#      three events, prints a warning. It does NOT remove or modify it --
#      that's your call, see docs/install.md "Toasts and other hooks on
#      these events".
#
# Safe to re-run any number of times.

set -euo pipefail

SETTINGS_FILE="${CLAUDE_SETTINGS_FILE:-$HOME/.claude/settings.json}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BEACON_SH="$SCRIPT_DIR/beacon-hook.sh"

if [ ! -x "$BEACON_SH" ]; then
  echo "error: $BEACON_SH not found or not executable" >&2
  exit 1
fi

mkdir -p "$(dirname "$SETTINGS_FILE")"

if [ -f "$SETTINGS_FILE" ]; then
  ts="$(date +%Y%m%d%H%M%S)"
  backup="${SETTINGS_FILE}.beacon-backup-${ts}"
  cp "$SETTINGS_FILE" "$backup"
  echo "backed up settings.json -> $backup"
else
  echo "{}" >"$SETTINGS_FILE"
  echo "created new settings.json at $SETTINGS_FILE"
fi

PY_BIN="$(command -v python3 || echo /usr/bin/python3)"

BEACON_SH_PATH="$BEACON_SH" "$PY_BIN" - "$SETTINGS_FILE" <<'PY'
import json, os, sys

path = sys.argv[1]
beacon_cmd = os.environ["BEACON_SH_PATH"]

with open(path) as f:
    raw = f.read().strip()
cfg = json.loads(raw) if raw else {}

cfg.setdefault("hooks", {})


def has_beacon(groups):
    for g in groups:
        for h in g.get("hooks", []):
            if h.get("command") == beacon_cmd:
                return True
    return False


def has_other(groups):
    for g in groups:
        for h in g.get("hooks", []):
            cmd = h.get("command", "")
            if cmd and cmd != beacon_cmd:
                return True
    return False


warned = []
for event in ("UserPromptSubmit", "Notification", "Stop"):
    groups = cfg["hooks"].get(event)
    if not isinstance(groups, list):
        groups = []

    if has_other(groups):
        warned.append(event)

    if has_beacon(groups):
        print(f"{event}: Beacon already bound, skipping (idempotent)")
        cfg["hooks"][event] = groups
        continue

    groups.append({"hooks": [{"type": "command", "command": beacon_cmd}]})
    cfg["hooks"][event] = groups
    print(f"{event}: Beacon binding appended")

with open(path, "w") as f:
    json.dump(cfg, f, indent=2)
    f.write("\n")

if warned:
    print("")
    print("WARNING: an existing (non-Beacon) hook binding was found on: " + ", ".join(warned))
    print("If that hook also fires a notification/toast, you'll get one from each. It has")
    print("NOT been removed or modified -- to avoid double toasts, remove whichever binding")
    print("you don't want from those events yourself once you've confirmed Beacon is working")
    print("(see docs/install.md).")
PY

echo "done. Restart/reload Claude Code sessions to pick up the new hook binding."
