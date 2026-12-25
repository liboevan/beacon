#!/usr/bin/env bash
# Beacon serve installer (Linux/WSL) -- installs ONLY beacon-serve, the
# tool-agnostic read-only HTTP exposure of a producer host's sessions
# directory. Knows nothing about any agent tool/adapter -- see
# install/install-adapter.sh for that half. See docs/serve.md and
# docs/install.md "Producer install" for the design behind this.
#
# ============================================================================
# SAFETY: `systemctl --user` ALWAYS targets the REAL user systemd manager,
# regardless of $BEACON_HOME/$SYSTEMD_USER_UNIT_DIR or any other env override
# -- those only redirect FILE paths, never which systemd session a
# `systemctl --user` call talks to. This script itself never invokes
# systemctl (it only PRINTS the "Go live" commands below for you to run
# deliberately), but accepts --no-systemctl for symmetry with
# uninstall-serve.sh (which does call systemctl) and as a forward guard if a
# future edit adds one here -- testers/AIs should still pass it, or shim
# `systemctl` on PATH, before treating this script as safe to script/automate
# against a real session. Two live-infra incidents already happened from
# testing this install/uninstall pair against the real beacon-serve.service.
# ============================================================================
#
# THIS SCRIPT IS PROVIDED BUT IS NOT RUN AS PART OF BUILDING BEACON. Run it
# yourself, deliberately, when you're ready to install/update beacon-serve.
# Safe to re-run any number of times (idempotent).
#
# Why this exists: before this split, install/install-producer.sh did both
# the serve install AND the (Claude-specific) hook install in one script.
# Splitting them lets a host run beacon-serve with zero agent tools
# installed yet, or install/update N adapters independently of serve -- see
# docs/deploy-runbook.md for the end-to-end decision tree.
#
# --- BEACON_HOME -------------------------------------------------------
# Anchored under one directory, $BEACON_HOME (default $HOME/.beacon,
# overridable via the environment) -- run with a scratch BEACON_HOME to
# test this script without touching a real install.
#
#   $BEACON_HOME/bin/            runtime copy: beacon_serve.py, run-beacon-serve.sh
#   $BEACON_HOME/sessions/       per-session JSON files (an adapter writes, beacon-serve reads)
#   $BEACON_HOME/token           bearer token for beacon-serve, chmod 600 (single source of truth --
#                                 beacon_serve.py reads it directly via --token-file)
#
# --- What this script does ----------------------------------------------
#   1. Runtime copy: copies serve/beacon_serve.py from this repo into
#      $BEACON_HOME/bin/ verbatim (chmod +x). A thin run-beacon-serve.sh
#      launcher is (re)generated -- not copied literally -- because the
#      repo's own serve/run-beacon-serve.sh resolves beacon_serve.py via a
#      "../serve/beacon_serve.py" relative path that only holds inside the
#      repo's own tree; the installed copy needs a sibling-relative path.
#   2. Token: generates a random token into $BEACON_HOME/token (chmod 600)
#      IF NOT ALREADY PRESENT -- never overwrites an existing token, so
#      re-running this installer never invalidates a token already pasted
#      into the widget's `sources` config.
#   3. systemd user unit: writes/rewrites $SYSTEMD_USER_UNIT_DIR (default
#      $HOME/.config/systemd/user, overridable for scratch testing)
#      /beacon-serve.service, ExecStart running $BEACON_HOME/bin/beacon_serve.py
#      with --sessions-dir $SESSIONS_DIR --token-file $TOKEN_FILE --host
#      $BEACON_SERVE_HOST. $BEACON_SERVE_HOST (env, default 0.0.0.0 for the
#      INSTALLED service -- see "Bind host" below) is baked into the unit
#      file as a literal ExecStart argument at install time. This script
#      only WRITES the unit file -- it never runs `systemctl --user
#      daemon-reload`/`enable`/`start`. Going live is a deliberate, separate
#      action gated on Evan's approval -- see "Go live" printed at the end.
#
# --- Bind host -----------------------------------------------------------
# The installed systemd service binds 0.0.0.0 (every interface) by default,
# NOT 127.0.0.1 -- this is what makes it reachable over the LAN/Tailscale
# (see docs/architecture-v2.md "beacon-serve"). The bearer token
# ($BEACON_HOME/token) is the sole access-control boundary at that point;
# there is no IP allowlist. Reachability itself is Evan's own network setup
# -- entirely out of scope for this script. Override at install time with
# BEACON_SERVE_HOST=<addr> to keep a given install loopback-only.
#   beacon_serve.py's own bare/manual-run default (no --host flag at all)
#   is still 127.0.0.1 -- only the INSTALLED service's generated unit
#   defaults to 0.0.0.0.
#
# Nothing here starts/enables the systemd service and nothing here is run
# automatically as part of building Beacon.
set -euo pipefail

NO_SYSTEMCTL=0
for arg in "$@"; do
  case "$arg" in
    --no-systemctl) NO_SYSTEMCTL=1 ;;
    *)
      echo "unknown argument: $arg (only --no-systemctl is supported)" >&2
      exit 1
      ;;
  esac
done

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

BEACON_HOME="${BEACON_HOME:-$HOME/.beacon}"
SYSTEMD_USER_UNIT_DIR="${SYSTEMD_USER_UNIT_DIR:-$HOME/.config/systemd/user}"
# 0.0.0.0 (every interface) by default for the INSTALLED service -- see the
# "Bind host" header comment above. Override to keep a given install
# loopback-only or bound to one specific interface.
BEACON_SERVE_HOST="${BEACON_SERVE_HOST:-0.0.0.0}"
# Loopback-only listener for this host's own hook events (docs/serve.md
# "Ingest"); 0 turns it off.
BEACON_SERVE_INGEST_PORT="${BEACON_SERVE_INGEST_PORT:-7692}"

BIN_DIR="$BEACON_HOME/bin"
SESSIONS_DIR="$BEACON_HOME/sessions"
TOKEN_FILE="$BEACON_HOME/token"
ENV_FILE="$BEACON_HOME/beacon-serve.env"
UNIT_FILE="$SYSTEMD_USER_UNIT_DIR/beacon-serve.service"

PY_BIN="$(command -v python3 2>/dev/null || echo /usr/bin/python3)"

echo "== Beacon serve install =="
echo "REPO_ROOT:             $REPO_ROOT"
echo "BEACON_HOME:           $BEACON_HOME"
echo "SYSTEMD_USER_UNIT_DIR: $SYSTEMD_USER_UNIT_DIR"
echo "BEACON_SERVE_HOST:     $BEACON_SERVE_HOST (installed service's bind address -- see 'Bind host' above)"
if [ "$NO_SYSTEMCTL" = 1 ]; then
  echo "--no-systemctl:        set (this script makes no systemctl calls itself either way -- see SAFETY header above)"
fi
echo

if [ ! -f "$REPO_ROOT/serve/beacon_serve.py" ]; then
  echo "error: expected serve/beacon_serve.py under $REPO_ROOT -- not found" >&2
  exit 1
fi

# --- 1. Runtime copy -------------------------------------------------------
mkdir -p "$BIN_DIR" "$SESSIONS_DIR"

install -m 0755 "$REPO_ROOT/serve/beacon_serve.py" "$BIN_DIR/beacon_serve.py"

# Regenerated, not literally copied -- see header comment "What this script does".
cat >"$BIN_DIR/run-beacon-serve.sh" <<'LAUNCHER'
#!/usr/bin/env bash
# Installed launcher for beacon_serve.py -- generated by
# install/install-serve.sh (NOT a literal copy of the repo's
# serve/run-beacon-serve.sh). Execs its sibling beacon_serve.py in this same
# directory, so it works regardless of where the source repo lives.
set -euo pipefail
BIN_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PY_BIN="$(command -v python3 2>/dev/null || echo /usr/bin/python3)"
exec "$PY_BIN" "$BIN_DIR/beacon_serve.py" "$@"
LAUNCHER
chmod 0755 "$BIN_DIR/run-beacon-serve.sh"

echo "runtime copy -> $BIN_DIR (beacon_serve.py, run-beacon-serve.sh)"

# --- 2. Token ---------------------------------------------------------------
if [ -s "$TOKEN_FILE" ]; then
  echo "token already present at $TOKEN_FILE -- leaving it in place (idempotent)"
else
  "$PY_BIN" -c 'import secrets; print(secrets.token_urlsafe(24))' >"$TOKEN_FILE"
  chmod 600 "$TOKEN_FILE"
  echo "generated new token -> $TOKEN_FILE (chmod 600)"
fi
TOKEN_VALUE="$(cat "$TOKEN_FILE")"

# --- 3. systemd user unit ----------------------------------------------------
mkdir -p "$SYSTEMD_USER_UNIT_DIR"

# The token is read directly by beacon_serve.py from $TOKEN_FILE (its single
# source of truth), so there is NO derived env file to keep in sync. Remove
# any obsolete one from an earlier install layout.
rm -f "$ENV_FILE"

cat >"$UNIT_FILE" <<EOF
[Unit]
Description=Beacon serve -- this host's Beacon sessions over HTTP (read-only), plus local hook ingest
After=network.target

[Service]
Type=simple
ExecStart=$PY_BIN $BIN_DIR/beacon_serve.py --sessions-dir $SESSIONS_DIR --token-file $TOKEN_FILE --host $BEACON_SERVE_HOST --ingest-port $BEACON_SERVE_INGEST_PORT
Restart=on-failure
RestartSec=2

[Install]
WantedBy=default.target
EOF

echo "wrote systemd user unit -> $UNIT_FILE"

echo
echo "== beacon-serve install complete =="
echo
echo "Bind: this install's beacon-serve.service will listen on $BEACON_SERVE_HOST:7691."
if [ "$BEACON_SERVE_HOST" = "0.0.0.0" ]; then
  echo "  0.0.0.0 = every network interface, not just one -- the bearer token above is"
  echo "  the sole access-control boundary (no IP allowlist). Reaching this address from"
  echo "  another host (Tailscale/VPN/LAN) is your own network setup, not this script's job."
fi
echo
if [ "$BEACON_SERVE_INGEST_PORT" != 0 ]; then
  echo "Ingest: 127.0.0.1:$BEACON_SERVE_INGEST_PORT, this machine only. Used when the Claude adapter is"
  echo "  installed with --http; needs the adapter files under $BIN_DIR/adapters."
  echo
fi
echo "Go live (NOT run automatically -- your call, when you're ready):"
echo "  systemctl --user daemon-reload"
echo "  systemctl --user enable --now beacon-serve"
echo "  loginctl enable-linger \"\$USER\"   # keeps beacon-serve running after you log out"
echo
echo "Widget-side token (paste into the widget's config.json sources entry"
echo "for this producer -- see docs/serve.md \"Wiring it into the widget\"):"
echo "  $TOKEN_FILE"
echo
echo "Next: install one adapter per agent tool this host runs, e.g.:"
echo "  bash $REPO_ROOT/install/install-adapter.sh claude"
