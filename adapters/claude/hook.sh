#!/bin/sh
# Beacon hook for Claude Code (WSL / Linux). Claude Code's settings.json binds
# this file. See adapters/claude/README.md for the events.
#
# With $BEACON_INGEST_URL set (install.sh --relay), the event is first handed
# to beacon-serve's ingest listener on this machine, which applies it without
# starting python. If that does not succeed -- the service is down, or there is
# no curl -- the event is applied here instead, so nothing is lost and nothing
# waits. A refused connection fails at once.
#
# Otherwise, and as the fallback, the work is done by hook.py beside this
# file, in one python3 process. -I -S: no user site, no environment-controlled
# imports, fastest start.
case "$0" in */*) dir="${0%/*}" ;; *) dir="." ;; esac
if [ -n "${BEACON_INGEST_URL:-}" ]; then
  input=$(cat)
  printf '%s' "$input" | curl -sf -o /dev/null --connect-timeout 1 --max-time 5 \
    -H 'Content-Type: application/json' --data-binary @- "$BEACON_INGEST_URL" 2>/dev/null && exit 0
  printf '%s' "$input" | python3 -I -S "$dir/hook.py"
  exit 0
fi
exec python3 -I -S "$dir/hook.py"
