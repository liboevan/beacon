#!/usr/bin/env bash
# Beacon adapter installer (Linux/WSL) -- generic per-tool dispatcher. Copies
# a tool adapter's runtime files (adapters/<tool>/hook.* + the shared
# adapters/_lib/*) into $BEACON_HOME/bin/, then hands off to that tool's own
# adapters/<tool>/install.sh for the tool-specific config binding (e.g.
# Claude Code's settings.json). See adapters/TEMPLATE.md for what a new
# adapter needs to provide to work with this dispatcher, and
# docs/install.md/docs/deploy-runbook.md for the end-to-end flow.
#
# THIS SCRIPT IS PROVIDED BUT IS NOT RUN AS PART OF BUILDING BEACON. Run it
# yourself, once per agent tool this host runs, after install-serve.sh.
# Idempotent (safe to re-run to pick up an updated adapters/<tool>/ after a
# git pull).
#
# Usage:
#   bash install/install-adapter.sh <tool> [tool options]
#
# Options after <tool> go to that tool's own install.sh, e.g.
# `install-adapter.sh claude --http` (see adapters/claude/install.sh).
#
# <tool> must name a directory under adapters/ that has its own install.sh
# (adapters/<tool>/install.sh) -- run with no argument or an unknown one to
# see the list of tools currently available in this repo.
#
# --- What this script does ------------------------------------------------
#   1. Validates adapters/<tool>/install.sh exists in this repo.
#   2. Copies adapters/_lib/* (the shared, tool-agnostic core) into
#      $BEACON_HOME/bin/adapters/_lib/ -- overwritten every run, since it's
#      pure runtime code with no per-install state.
#   3. Copies adapters/<tool>/hook.* (whichever of hook.sh/hook.ps1 exist
#      for this tool) and its *.py modules into $BEACON_HOME/bin/adapters/<tool>/ -- chmod +x for
#      .sh files. The installed layout MIRRORS the repo's own adapters/
#      tree, so an adapter's own relative-path assumptions (e.g.
#      hook.sh sourcing "../_lib/beacon-adapter.sh") keep working unchanged
#      after install, with no path-rewriting needed.
#   4. Runs adapters/<tool>/install.sh (from THIS repo, not a copied
#      install-time-only script) with $BEACON_INSTALLED_ADAPTER_DIR set to
#      $BEACON_HOME/bin/adapters/<tool> and $BEACON_HOME passed through --
#      this is the generic contract every adapter's install.sh can rely on
#      (see adapters/TEMPLATE.md). That script does the tool-specific
#      config binding (e.g. merging Claude Code's settings.json).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

list_available_tools() {
  echo "Available tools (adapters/<tool>/install.sh found):" >&2
  local found=0
  for d in "$REPO_ROOT"/adapters/*/; do
    tool="$(basename "$d")"
    [ "$tool" = "_lib" ] && continue
    if [ -f "$d/install.sh" ]; then
      echo "  - $tool" >&2
      found=1
    fi
  done
  if [ "$found" = 0 ]; then
    echo "  (none found -- is this repo checked out correctly?)" >&2
  fi
}

TOOL="${1:-}"
[ $# -gt 0 ] && shift  # anything after <tool> goes to the tool's own install.sh
if [ -z "$TOOL" ]; then
  echo "usage: $0 <tool> [tool options, e.g. --http for claude]" >&2
  echo >&2
  list_available_tools
  exit 1
fi

TOOL_DIR="$REPO_ROOT/adapters/$TOOL"
if [ ! -f "$TOOL_DIR/install.sh" ]; then
  echo "error: no adapters/$TOOL/install.sh found in this repo -- unknown tool '$TOOL'" >&2
  echo >&2
  list_available_tools
  exit 1
fi

if [ ! -d "$REPO_ROOT/adapters/_lib" ]; then
  echo "error: adapters/_lib not found under $REPO_ROOT -- is this repo checked out correctly?" >&2
  exit 1
fi

BEACON_HOME="${BEACON_HOME:-$HOME/.beacon}"
BIN_DIR="$BEACON_HOME/bin"
LIB_DEST="$BIN_DIR/adapters/_lib"
ADAPTER_DEST="$BIN_DIR/adapters/$TOOL"

echo "== Beacon adapter install: $TOOL =="
echo "REPO_ROOT:   $REPO_ROOT"
echo "BEACON_HOME: $BEACON_HOME"
echo

# --- 2. shared _lib ----------------------------------------------------------
mkdir -p "$LIB_DEST"
copied_any_lib=0
for f in "$REPO_ROOT"/adapters/_lib/*; do
  [ -f "$f" ] || continue
  base="$(basename "$f")"
  case "$base" in
    *.sh) install -m 0755 "$f" "$LIB_DEST/$base" ;;
    *.py) install -m 0755 "$f" "$LIB_DEST/$base" ;;
    *)    install -m 0644 "$f" "$LIB_DEST/$base" ;;
  esac
  copied_any_lib=1
done
if [ "$copied_any_lib" = 0 ]; then
  echo "error: adapters/_lib is empty -- nothing to copy" >&2
  exit 1
fi
echo "shared _lib -> $LIB_DEST"

# --- 3. this tool's adapter files --------------------------------------------
mkdir -p "$ADAPTER_DEST"
copied_any_hook=0
# hook.* is the entry point per platform; *.py are the modules it (and
# beacon-serve's ingest listener) load, e.g. adapters/claude/translate.py.
for f in "$TOOL_DIR"/hook.* "$TOOL_DIR"/*.py; do
  [ -f "$f" ] || continue
  base="$(basename "$f")"
  case "$base" in
    *.sh) install -m 0755 "$f" "$ADAPTER_DEST/$base" ;;
    *)    install -m 0644 "$f" "$ADAPTER_DEST/$base" ;;
  esac
  copied_any_hook=1
done
if [ "$copied_any_hook" = 0 ]; then
  echo "error: no adapters/$TOOL/hook.* files found -- nothing to install" >&2
  exit 1
fi
echo "adapters/$TOOL -> $ADAPTER_DEST"
echo

# --- 4. hand off to the tool-specific installer ------------------------------
BEACON_HOME="$BEACON_HOME" BEACON_INSTALLED_ADAPTER_DIR="$ADAPTER_DEST" bash "$TOOL_DIR/install.sh" "$@"

echo
echo "== Beacon adapter install complete: $TOOL =="
