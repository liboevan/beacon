#!/usr/bin/env bash
# Thin launcher for beacon_serve.py -- see docs/serve.md.
#
# Usage: ./serve/run-beacon-serve.sh [--sessions-dir DIR] [--host HOST]
#                                    [--port PORT] [--token TOKEN]
#        ./serve/run-beacon-serve.sh --help
#
# Every flag also has an environment-variable fallback (BEACON_SERVE_*) --
# see beacon_serve.py's own --help for the full list. Stdlib-only (python3,
# no pip installs, no venv needed).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PY_BIN="$(command -v python3 2>/dev/null || echo /usr/bin/python3)"

exec "$PY_BIN" "$REPO_ROOT/serve/beacon_serve.py" "$@"
