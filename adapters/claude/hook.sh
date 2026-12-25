#!/bin/sh
# Beacon hook for Claude Code (WSL / Linux). Claude Code's settings.json binds
# this file. See adapters/claude/README.md for the events.
#
# The work is done by hook.py beside this file, in one python3 process.
# -I -S: no user site, no environment-controlled imports, fastest start.
case "$0" in */*) dir="${0%/*}" ;; *) dir="." ;; esac
exec python3 -I -S "$dir/hook.py"
