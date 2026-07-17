#!/usr/bin/env bash
# Beacon producer uninstaller (Linux/WSL) -- THIN convenience wrapper,
# reverses install-producer.sh. Equivalent to running:
#
#   bash install/uninstall-adapter.sh claude
#   bash install/uninstall-serve.sh [--purge]
#
# ...in sequence (adapter unbind first, then serve teardown -- the reverse
# install order). Does NOT duplicate either script's logic.
#
# THIS SCRIPT IS PROVIDED BUT IS NOT RUN AUTOMATICALLY.
#
# Usage:
#   bash install/uninstall-producer.sh            # keeps sessions/ and token
#   bash install/uninstall-producer.sh --purge     # removes those too
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

PURGE_ARGS=()
for arg in "$@"; do
  case "$arg" in
    --purge) PURGE_ARGS+=(--purge) ;;
    *)
      echo "unknown argument: $arg (only --purge is supported)" >&2
      exit 1
      ;;
  esac
done

echo "== Beacon producer uninstall (thin wrapper: uninstall-adapter.sh claude + uninstall-serve.sh) =="
echo

bash "$SCRIPT_DIR/uninstall-adapter.sh" claude
echo
bash "$SCRIPT_DIR/uninstall-serve.sh" "${PURGE_ARGS[@]}"

echo
echo "== Beacon producer uninstall complete =="
