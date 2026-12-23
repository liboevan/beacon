#!/usr/bin/env bash
# Focus one zellij pane for the attached client: focus-pane.sh SESSION PANE
# The widget runs this through wsl.exe when a queue row is clicked.
#
# `zellij action focus-pane-id` alone is not enough: called from outside the
# session (zellij 0.46) it exits 0 and leaves the attached client where it was.
# go-to-tab-by-id and focus-next-pane do move it, so: switch tab, then step
# until list-clients reports the target.
set -uo pipefail
[[ "${1:-}" =~ ^[A-Za-z0-9_][A-Za-z0-9_.-]*$ && "${2:-}" =~ ^[0-9]+$ ]] || exit 2
pane="$2"
z() { timeout 2 zellij -s "$session" action "$@"; }
session="$1"
there() { z list-clients | awk -v p="terminal_$pane" '$2 == p { f = 1 } END { exit !f }'; }

there && exit 0
tab="$(z list-panes --tab | awk -v p="terminal_$pane" '
  { for (i = 1; i <= NF; i++) if ($i == p) { print $1; exit } }')"
[[ "$tab" =~ ^[0-9]+$ ]] || exit 3  # the pane is gone
z go-to-tab-by-id "$tab" >/dev/null || exit 4
for _ in $(seq 16); do
  sleep 0.05
  there && exit 0
  z focus-next-pane >/dev/null || exit 4
done
exit 5
