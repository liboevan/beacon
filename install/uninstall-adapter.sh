#!/usr/bin/env bash
# Beacon adapter uninstaller (Linux/WSL) -- generic per-tool dispatcher.
# Reverses install/install-adapter.sh <tool>.
#
# THIS SCRIPT IS PROVIDED BUT IS NOT RUN AUTOMATICALLY.
#
# Usage:
#   bash install/uninstall-adapter.sh <tool>
#
# What it does:
#   1. Runs adapters/<tool>/uninstall.sh (from THIS repo) with
#      $BEACON_INSTALLED_ADAPTER_DIR set to $BEACON_HOME/bin/adapters/<tool>
#      -- same generic contract install-adapter.sh uses -- so it can unbind
#      the tool-specific config (e.g. Claude Code's settings.json).
#   2. Removes $BEACON_HOME/bin/adapters/<tool>/ (the copied hook.* files).
#
# Deliberately does NOT remove $BEACON_HOME/bin/adapters/_lib/ -- other
# installed adapters may still depend on it, and it's a few KB of read-only
# library code with no per-install state, so leaving it behind when the
# last adapter is uninstalled is harmless (re-running install-adapter.sh
# for any tool refreshes it anyway).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

TOOL="${1:-}"
if [ -z "$TOOL" ]; then
  echo "usage: $0 <tool>" >&2
  exit 1
fi

TOOL_DIR="$REPO_ROOT/adapters/$TOOL"
if [ ! -f "$TOOL_DIR/uninstall.sh" ]; then
  echo "error: no adapters/$TOOL/uninstall.sh found in this repo -- unknown tool '$TOOL'" >&2
  exit 1
fi

BEACON_HOME="${BEACON_HOME:-$HOME/.beacon}"
ADAPTER_DEST="$BEACON_HOME/bin/adapters/$TOOL"

echo "== Beacon adapter uninstall: $TOOL =="
echo "BEACON_HOME: $BEACON_HOME"
echo

if [ ! -d "$ADAPTER_DEST" ]; then
  echo "note: $ADAPTER_DEST doesn't exist -- this tool may not be installed here."
  echo "Still running adapters/$TOOL/uninstall.sh in case a config binding exists"
  echo "without the runtime copy (e.g. a partial/manual install)."
fi

# --- 1. tool-specific config unbind -------------------------------------------
BEACON_HOME="$BEACON_HOME" BEACON_INSTALLED_ADAPTER_DIR="$ADAPTER_DEST" bash "$TOOL_DIR/uninstall.sh"

# --- 2. remove the copied runtime files ---------------------------------------
if [ -d "$ADAPTER_DEST" ]; then
  rm -rf "$ADAPTER_DEST"
  echo "removed $ADAPTER_DEST"
fi
rmdir "$BEACON_HOME/bin/adapters" 2>/dev/null || true

echo
echo "== Beacon adapter uninstall complete: $TOOL =="
