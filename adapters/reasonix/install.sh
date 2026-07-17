#!/usr/bin/env bash
# Beacon Reasonix adapter installer.
#
# Sets up sessions dir, generates token, copies hook, installs Reasonix skill.
# Two modes:
#   --dev      Bind straight to this repo's hook.sh
#   --skill    Only install the Reasonix skill file (no hook copy)

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PY_BIN="$(command -v python3 2>/dev/null || echo /usr/bin/python3)"

DEV_MODE=0
SKILL_ONLY=0
for arg in "$@"; do
  case "$arg" in
    --dev) DEV_MODE=1 ;;
    --skill) SKILL_ONLY=1 ;;
    *)
      echo "unknown argument: $arg (supported: --dev, --skill)" >&2
      exit 1
      ;;
  esac
done

echo "== Beacon Reasonix adapter install =="
BEACON_HOME="${BEACON_HOME:-$HOME/.beacon}"

# --- Step 1: sessions directory ---
SESSIONS_DIR="$BEACON_HOME/sessions"
mkdir -p "$SESSIONS_DIR"
echo "sessions dir: $SESSIONS_DIR"

# --- Step 2: bearer token ---
TOKEN_FILE="$BEACON_HOME/token"
if [ ! -f "$TOKEN_FILE" ]; then
  "$PY_BIN" -c "import secrets; print(secrets.token_urlsafe(24))" > "$TOKEN_FILE"
  chmod 600 "$TOKEN_FILE"
  echo "generated new token -> $TOKEN_FILE"
else
  echo "token exists at $TOKEN_FILE (keeping)"
fi
echo "token: $(cat "$TOKEN_FILE")"

# --- Step 3: hook ---
if [ "$SKILL_ONLY" = 0 ]; then
  INSTALLED_HOOK="$SCRIPT_DIR/hook.sh"
  if [ "$DEV_MODE" = 0 ]; then
    INSTALL_DIR="$BEACON_HOME/bin/adapters/reasonix"
    mkdir -p "$INSTALL_DIR"
    cp "$SCRIPT_DIR/hook.sh" "$INSTALL_DIR/hook.sh"
    chmod +x "$INSTALL_DIR/hook.sh"
    INSTALLED_HOOK="$INSTALL_DIR/hook.sh"
    echo "installed hook -> $INSTALLED_HOOK"
  else
    echo "dev mode hook: $INSTALLED_HOOK"
  fi
fi

# --- Step 4: Reasonix skill ---
HOOK_PATH="$INSTALLED_HOOK"
for CANDIDATE in "$HOME/projects/brick" "."; do
  CANDIDATE="$(cd "$CANDIDATE" 2>/dev/null && pwd || true)"
  SKILL_DIR="$CANDIDATE/.reasonix/skills"
  if [ -n "$CANDIDATE" ] && [ -d "$SKILL_DIR" ]; then
    cat > "$SKILL_DIR/beacon.md" << SKILL
# beacon - Beacon lifecycle event emitter for Reasonix

Report Reasonix lifecycle events to Beacon's sessions directory
so the Windows widget (3-color lamp) can reflect Reasonix session state.

## Usage

\`\`\`
# Turn start (new user message)
run_skill("beacon", "turn_start <sid> <cwd> <label> --task=<text>")

# Turn end (AI response complete)
run_skill("beacon", "turn_end <sid> <cwd> <label> --msg=<summary>")

# Notify (needs user input)
run_skill("beacon", "notify <sid> <cwd> <label> --notify-msg=<text>")

# Subagent start/stop
run_skill("beacon", "subagent_start <sid> <cwd> <label> --agent-id=<id>")
run_skill("beacon", "subagent_stop <sid> <cwd> <label> --agent-id=<id>")

# Touch (keep-alive, re-stamp ts)
run_skill("beacon", "touch <sid> <cwd> <label>")
\`\`\`

## Integration points

| Lifecycle point | Beacon call | Where to add |
|----------------|-------------|-------------|
| Session starts (nikita.sh) | turn_start | nikita.sh startup |
| New user message | turn_start | Each skill/plan entry |
| Agent response done | turn_end | Skill completion |
| Subagent spawned | subagent_start | task() call |
| Subagent completes | subagent_stop | task/wait completion |
| Tool call activity | touch | After each tool (edit_file, etc.) |

## Env vars

| Variable | Purpose |
|----------|---------|
| \`BEACON_SOURCE\` | Override source label (default: reasonix) |
| \`BEACON_LOCAL_SESSIONS_DIR\` | Sessions dir (default: ~/.beacon/sessions) |
SKILL
    echo "skill installed: $SKILL_DIR/beacon.md"
    break
  fi
done

echo
echo "== Reasonix adapter install complete =="
echo
echo "Next steps:"
echo "  1. Start beacon-serve:"
echo "     python3 serve/beacon_serve.py --sessions-dir \"$SESSIONS_DIR\" --token-file \"$TOKEN_FILE\""
echo
echo "  2. Test:"
echo "     echo '{\"op\":\"turn_start\",\"sid\":\"test\",\"cwd\":\"$HOME\",\"label\":\"reasonix\"}' \\"
echo "       | $INSTALLED_HOOK"
echo
echo "  3. Use the beacon skill from Reasonix agents to emit lifecycle events"
