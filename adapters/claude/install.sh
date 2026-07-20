#!/usr/bin/env bash
# Beacon Claude Code adapter installer (WSL) -- the CLAUDE-SPECIFIC half of
# binding this adapter into Claude Code's settings.json. The generic,
# tool-agnostic half (copying adapters/_lib/* and adapters/claude/hook.* into
# $BEACON_HOME/bin/) is install/install-adapter.sh's job -- see
# docs/install.md "Producer install" and install/install-adapter.sh's own
# header.
#
# Two modes:
#
#   1. Production (default) -- run BY install/install-adapter.sh claude,
#      never directly. Expects $BEACON_INSTALLED_ADAPTER_DIR (the directory
#      install-adapter.sh just copied hook.sh/hook.ps1 into -- the generic
#      contract every adapter's install.sh follows, see adapters/TEMPLATE.md)
#      and binds "$BEACON_INSTALLED_ADAPTER_DIR/hook.sh", with
#      BEACON_LOCAL_SESSIONS_DIR pinned to this install's sessions dir (see
#      install/install-adapter.sh). Merges/replaces any existing Beacon
#      binding (old repo-path, a previous install's path, or the pre-v2
#      hook/beacon-hook.sh path) the same way install-producer.sh always
#      has: idempotent, never clobbers another hook's binding, backs up
#      settings.json first, warns (doesn't touch) an unrelated existing
#      binding.
#
#   2. --dev -- quick local-iteration bind straight to THIS REPO's own
#      adapters/claude/hook.sh (no install/copy step at all). This is the
#      direct replacement for the old hook/install.sh "dev-iteration
#      quick-bind" path (see docs/install.md) -- same idempotent/merge/backup
#      guarantees, same absolute-repo-path binding, just retargeted at the
#      new file. Binds all 8 events (UserPromptSubmit / Notification / Stop
#      / SubagentStart / SubagentStop / PreToolUse / PostToolUse /
#      SessionEnd) -- the OLD hook/install.sh only ever bound 3 (it predates
#      SubagentStart/SubagentStop's addition to the hook and was never
#      updated); --dev now covers the full set the adapter actually handles,
#      matching production's --dev-less path. PreToolUse/PostToolUse are the
#      v2 wrap-up Pass B keep-alive (see hook.sh's OP_MAP "touch" mapping and
#      adapters/claude/README.md "Keep-alive"). SessionEnd is the
#      closed-session zombie fix (see hook.sh's OP_MAP "session_end" mapping)
#      -- fires when a Claude Code session closes/exits, deleting that
#      session's sid file so a closed session never lingers lit. See
#      adapters/README (if any) / the v2 wrap-up notes for why this was
#      widened rather than left as a silent gap.
#
# THIS SCRIPT IS PROVIDED BUT IS NOT RUN AS PART OF BUILDING BEACON.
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
  if [ ! -f "$BEACON_SH" ]; then
    echo "error: $BEACON_SH not found" >&2
    exit 1
  fi
  # Bare repo-path bind, no env prefix -- mirrors the old hook/install.sh
  # exactly (relies on the adapter's own default sessions dir).
  BEACON_CMD="\"$BEACON_SH\""
  echo "== Beacon Claude adapter install (--dev: bare repo-path bind) =="
  echo "BEACON_SH:            $BEACON_SH"
else
  if [ -z "${BEACON_INSTALLED_ADAPTER_DIR:-}" ]; then
    echo "error: \$BEACON_INSTALLED_ADAPTER_DIR not set." >&2
    echo "This script is meant to be run by install/install-adapter.sh claude," >&2
    echo "which sets it after copying hook.sh into \$BEACON_HOME/bin/. For quick" >&2
    echo "local iteration against THIS repo's own hook.sh instead, run:" >&2
    echo "  bash $SCRIPT_DIR/install.sh --dev" >&2
    exit 1
  fi
  BEACON_SH="$BEACON_INSTALLED_ADAPTER_DIR/hook.sh"
  if [ ! -f "$BEACON_SH" ]; then
    echo "error: no hook.sh found under \$BEACON_INSTALLED_ADAPTER_DIR: $BEACON_SH" >&2
    exit 1
  fi
  BEACON_HOME="${BEACON_HOME:-$HOME/.beacon}"
  SESSIONS_DIR="$BEACON_HOME/sessions"
  mkdir -p "$SESSIONS_DIR"
  # Pins the sessions dir explicitly in the bound command so the adapter and
  # beacon-serve agree on it even when BEACON_HOME is non-default (mirrors
  # install-producer.sh's historical rationale).
  BEACON_CMD="BEACON_LOCAL_SESSIONS_DIR=\"$SESSIONS_DIR\" \"$BEACON_SH\""
  echo "== Beacon Claude adapter install =="
  echo "BEACON_HOME:              $BEACON_HOME"
  echo "BEACON_INSTALLED_ADAPTER_DIR: $BEACON_INSTALLED_ADAPTER_DIR"
  echo "installed hook.sh:        $BEACON_SH"
fi

echo "CLAUDE_SETTINGS_FILE: $CLAUDE_SETTINGS_FILE"
echo

mkdir -p "$(dirname "$CLAUDE_SETTINGS_FILE")"

if [ -f "$CLAUDE_SETTINGS_FILE" ]; then
  ts="$(date +%Y%m%d%H%M%S)"
  backup="${CLAUDE_SETTINGS_FILE}.beacon-backup-${ts}"
  cp "$CLAUDE_SETTINGS_FILE" "$backup"
  echo "backed up settings.json -> $backup"
else
  echo "{}" >"$CLAUDE_SETTINGS_FILE"
  echo "created new settings.json at $CLAUDE_SETTINGS_FILE"
fi

BEACON_CMD="$BEACON_CMD" CLAUDE_SETTINGS_FILE="$CLAUDE_SETTINGS_FILE" "$PY_BIN" - <<'PY'
import json, os

path = os.environ["CLAUDE_SETTINGS_FILE"]
beacon_cmd = os.environ["BEACON_CMD"]


def is_beacon_cmd(cmd):
    # Matches ANY Beacon claude-adapter binding -- the pre-v2 repo path
    # (hook/beacon-hook.sh), the new repo path (adapters/claude/hook.sh), or
    # a previous install's path -- by substring, so a stale binding gets
    # REPLACED by the current one instead of coexisting alongside it.
    if not isinstance(cmd, str):
        return False
    return "/beacon-hook.sh" in cmd or "/adapters/claude/hook.sh" in cmd


with open(path) as f:
    raw = f.read().strip()
cfg = json.loads(raw) if raw else {}
cfg.setdefault("hooks", {})


def has_other(groups):
    for g in groups:
        for h in g.get("hooks", []):
            cmd = h.get("command", "")
            if cmd and not is_beacon_cmd(cmd):
                return True
    return False


warned = []
for event in ("UserPromptSubmit", "Notification", "Stop", "SubagentStart", "SubagentStop", "PreToolUse", "PostToolUse", "SessionEnd"):
    groups = cfg["hooks"].get(event)
    if not isinstance(groups, list):
        groups = []

    if has_other(groups):
        warned.append(event)

    found_beacon = False
    new_groups = []
    for g in groups:
        hook_list = g.get("hooks", [])
        kept = []
        for h in hook_list:
            if is_beacon_cmd(h.get("command", "")):
                found_beacon = True
                if h.get("command") == beacon_cmd:
                    kept.append(h)  # already correct -- keep
                # else: stale binding -- drop (replaced below)
            else:
                kept.append(h)
        if kept:
            g = dict(g)
            g["hooks"] = kept
            new_groups.append(g)
        elif not hook_list:
            new_groups.append(g)
    groups = new_groups

    already_correct = any(
        h.get("command") == beacon_cmd for g in groups for h in g.get("hooks", [])
    )
    if already_correct:
        print(f"{event}: Beacon already bound, skipping (idempotent)")
    else:
        groups.append({"hooks": [{"type": "command", "command": beacon_cmd}]})
        if found_beacon:
            print(f"{event}: migrated Beacon binding to current path")
        else:
            print(f"{event}: Beacon binding appended")

    cfg["hooks"][event] = groups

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

echo
echo "== Claude adapter install complete =="
echo "Restart/reload Claude Code sessions to pick up the new hook binding."
