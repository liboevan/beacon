#!/usr/bin/env bash
# Beacon producer installer (Linux/WSL) -- THIN convenience wrapper for the
# common single-box WSL case Evan actually uses: beacon-serve + the Claude
# Code adapter, both on this one host. Equivalent to running:
#
#   bash install/install-serve.sh
#   bash install/install-adapter.sh claude
#
# ...in sequence. This script does NOT duplicate either script's logic --
# it just calls them, in order, with the same environment passed through
# (BEACON_HOME, CLAUDE_SETTINGS_FILE, SYSTEMD_USER_UNIT_DIR,
# BEACON_SERVE_HOST all still work exactly as before).
#
# Kept around so nothing that already references install-producer.sh (docs,
# muscle memory, existing notes) breaks after the v2 wrap-up split into
# install-serve.sh + install-adapter.sh. If your host runs more than one
# agent tool, or you don't want the Claude Code adapter on this host, use
# install-serve.sh + install-adapter.sh directly instead -- see
# docs/install.md "Producer install" and docs/deploy-runbook.md.
#
# THIS SCRIPT IS PROVIDED BUT IS NOT RUN AS PART OF BUILDING BEACON.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

echo "== Beacon producer install (thin wrapper: install-serve.sh + install-adapter.sh claude) =="
echo

bash "$SCRIPT_DIR/install-serve.sh"
echo
bash "$SCRIPT_DIR/install-adapter.sh" claude

echo
echo "== Beacon producer install complete =="
