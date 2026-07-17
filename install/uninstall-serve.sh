#!/usr/bin/env bash
# Beacon serve uninstaller (Linux/WSL) -- reverses install-serve.sh.
#
# ============================================================================
# SAFETY (read before testing this script -- two live-infra incidents already
# happened here): `systemctl --user` ALWAYS targets the REAL, actual user
# systemd manager, regardless of $BEACON_HOME/$SYSTEMD_USER_UNIT_DIR or any
# other env override in this script -- those only redirect FILE paths
# (unit file location, runtime copy, sessions dir, token), never which
# systemd session a `systemctl --user` call talks to. There is no sandboxed
# systemd. Testers/AIs: pass --no-systemctl to validate this script safely
# (it still performs every file operation -- unit-file removal, runtime-copy
# removal, purge -- but SKIPS both systemctl --user calls below, printing the
# exact command it would have run instead), or put a fake `systemctl` shim
# earliest on PATH (verify with `which systemctl` first) if you need to
# exercise a caller that invokes this script indirectly. Only run this
# script for real (without --no-systemctl) when you deliberately mean to stop
# the real beacon-serve.service.
# ============================================================================
#
# THIS SCRIPT IS PROVIDED BUT IS NOT RUN AUTOMATICALLY. Run it yourself when
# you want to remove the installed beacon-serve for a given $BEACON_HOME.
# Does NOT touch any adapter binding -- see install/uninstall-adapter.sh for
# that.
#
# What it does:
#   1. Best-effort `systemctl --user disable --now beacon-serve` -- stops
#      and disables the service if it's currently enabled/running. Never
#      fails the script if the unit isn't loaded/known.
#   2. Removes the systemd unit file, then a best-effort
#      `systemctl --user daemon-reload`.
#   3. Removes the runtime copy under $BEACON_HOME/bin/ (beacon_serve.py,
#      run-beacon-serve.sh), and any leftover beacon-serve.env from an
#      older install layout.
#      $BEACON_HOME/sessions/ and $BEACON_HOME/token are LEFT IN PLACE by
#      default -- pass --purge to remove those too (and $BEACON_HOME itself,
#      if left empty -- note an adapter may still be using
#      $BEACON_HOME/bin/adapters/, so this only removes $BEACON_HOME itself
#      when it's genuinely empty).
#
# --no-systemctl: skips BOTH systemctl --user calls (disable --now, and
# daemon-reload) -- prints the command it would have run instead of running
# it. Every file operation (unit-file removal, runtime-copy removal, purge)
# still happens exactly as without the flag -- this only isolates the two
# lines that can reach the real user systemd manager. See the SAFETY header
# above.
#
# Reversible: re-run install-serve.sh to reinstate (a fresh token is only
# generated if --purge removed the old one).
set -euo pipefail

PURGE=0
NO_SYSTEMCTL=0
for arg in "$@"; do
  case "$arg" in
    --purge) PURGE=1 ;;
    --no-systemctl) NO_SYSTEMCTL=1 ;;
    *)
      echo "unknown argument: $arg (only --purge/--no-systemctl are supported)" >&2
      exit 1
      ;;
  esac
done

BEACON_HOME="${BEACON_HOME:-$HOME/.beacon}"
SYSTEMD_USER_UNIT_DIR="${SYSTEMD_USER_UNIT_DIR:-$HOME/.config/systemd/user}"

BIN_DIR="$BEACON_HOME/bin"
SESSIONS_DIR="$BEACON_HOME/sessions"
TOKEN_FILE="$BEACON_HOME/token"
ENV_FILE="$BEACON_HOME/beacon-serve.env"
UNIT_FILE="$SYSTEMD_USER_UNIT_DIR/beacon-serve.service"

echo "== Beacon serve uninstall =="
echo "BEACON_HOME:           $BEACON_HOME"
echo "SYSTEMD_USER_UNIT_DIR: $SYSTEMD_USER_UNIT_DIR"
echo "purge sessions/token:  $([ "$PURGE" = 1 ] && echo yes || echo no)"
if [ "$NO_SYSTEMCTL" = 1 ]; then
  echo "--no-systemctl: both systemctl --user calls below will be SKIPPED (dry-run for those two steps only)"
fi
echo

# --- 1+2. systemd: stop/disable, remove unit, reload ------------------------
# See the SAFETY header at the top of this file: systemctl --user always
# targets the real user systemd manager, never a sandboxed one, regardless of
# BEACON_HOME/SYSTEMD_USER_UNIT_DIR -- --no-systemctl is the only way to
# validate this script's file-operations without risking the real
# beacon-serve.service.
if [ "$NO_SYSTEMCTL" = 1 ]; then
  echo "--no-systemctl: would have run: systemctl --user disable --now beacon-serve.service"
elif command -v systemctl >/dev/null 2>&1; then
  systemctl --user disable --now beacon-serve.service >/dev/null 2>&1 \
    && echo "stopped+disabled beacon-serve.service" \
    || echo "beacon-serve.service was not enabled/running (nothing to stop) -- continuing"
else
  echo "systemctl not found -- skipping service stop/disable"
fi

if [ -f "$UNIT_FILE" ]; then
  rm -f "$UNIT_FILE"
  echo "removed unit file -> $UNIT_FILE"
else
  echo "no unit file at $UNIT_FILE -- nothing to remove"
fi

if [ "$NO_SYSTEMCTL" = 1 ]; then
  echo "--no-systemctl: would have run: systemctl --user daemon-reload"
elif command -v systemctl >/dev/null 2>&1; then
  systemctl --user daemon-reload >/dev/null 2>&1 \
    && echo "systemctl --user daemon-reload done" \
    || echo "systemctl --user daemon-reload failed/unavailable -- continuing"
fi

# --- 3. runtime copy + derived files -----------------------------------------
for f in beacon_serve.py run-beacon-serve.sh; do
  if [ -f "$BIN_DIR/$f" ]; then
    rm -f "$BIN_DIR/$f"
    echo "removed $BIN_DIR/$f"
  fi
done

if [ -f "$ENV_FILE" ]; then
  rm -f "$ENV_FILE"
  echo "removed $ENV_FILE"
fi

if [ "$PURGE" = 1 ]; then
  if [ -d "$SESSIONS_DIR" ]; then
    rm -rf "$SESSIONS_DIR"
    echo "purged $SESSIONS_DIR"
  fi
  if [ -f "$TOKEN_FILE" ]; then
    rm -f "$TOKEN_FILE"
    echo "purged $TOKEN_FILE"
  fi
  rmdir "$BIN_DIR" 2>/dev/null || true
  rmdir "$BEACON_HOME" 2>/dev/null && echo "removed now-empty $BEACON_HOME" || true
else
  echo "left $SESSIONS_DIR and $TOKEN_FILE in place (pass --purge to remove those too)"
fi

echo
echo "done."
