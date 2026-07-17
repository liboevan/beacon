#!/usr/bin/env bash
# Beacon Reasonix adapter uninstaller.
#
# Usage:
#   bash adapters/reasonix/uninstall.sh          # remove installed hook
#   bash adapters/reasonix/uninstall.sh --skill  # also remove skill
#   bash adapters/reasonix/uninstall.sh --all    # remove hook + skill + data

set -euo pipefail

REMOVE_SKILL=0
REMOVE_ALL=0
for arg in "$@"; do
  case "$arg" in
    --skill) REMOVE_SKILL=1 ;;
    --all) REMOVE_ALL=1 ;;
    *) echo "unknown argument: $arg" >&2; exit 1 ;;
  esac
done

echo "== Beacon Reasonix adapter uninstall =="
BEACON_HOME="${BEACON_HOME:-$HOME/.beacon}"

# Remove installed hook
INSTALLED_HOOK="$BEACON_HOME/bin/adapters/reasonix/hook.sh"
if [ -f "$INSTALLED_HOOK" ]; then
  rm "$INSTALLED_HOOK"
  echo "removed: $INSTALLED_HOOK"
  rmdir "$(dirname "$INSTALLED_HOOK")" 2>/dev/null || true
  rmdir "$BEACON_HOME/bin/adapters" 2>/dev/null || true
  rmdir "$BEACON_HOME/bin" 2>/dev/null || true
else
  echo "no installed hook found (skipping)"
fi

# Remove Reasonix skill
if [ "$REMOVE_SKILL" = 1 ] || [ "$REMOVE_ALL" = 1 ]; then
  for CANDIDATE in "$HOME/projects/brick" "$HOME/brick" "."; do
    SKILL_FILE="$CANDIDATE/.reasonix/skills/beacon.md"
    if [ -f "$SKILL_FILE" ]; then
      rm "$SKILL_FILE"
      echo "removed skill: $SKILL_FILE"
      break
    fi
  done
fi

# Optionally remove data
if [ "$REMOVE_ALL" = 1 ]; then
  echo "Removing all Beacon data at $BEACON_HOME ..."
  rm -rf "$BEACON_HOME/sessions" 2>/dev/null || true
  rm -f "$BEACON_HOME/token" 2>/dev/null || true
  echo "removed: sessions/ and token"
fi

echo "== Uninstall complete =="
