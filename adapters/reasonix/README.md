# Reasonix adapter

Beacon adapter for Reasonix - maps Reasonix lifecycle events onto Beacon's
normalized protocol so Reasonix session state appears on the Windows 3-color
lamp widget.

## Why this is different

Reasonix has **no native hook system** (unlike Claude Code's settings.json hooks).
It is a conversational CLI agent framework whose lifecycle is managed by the AI
agent itself. This adapter uses a hybrid approach:

1. **Script** follows Beacon's standard adapter contract (normalized envelope +
   shared engine)
2. **Integration** is different: via Reasonix skill + nikita.sh wrapper, not
   event binding

## Event mapping

| Reasonix lifecycle point | Beacon op | Description |
|-------------------------|-----------|-------------|
| Session starts (nikita.sh) | turn_start | New session begins |
| User sends new message | turn_start | AI processes new request |
| AI response complete | turn_end | Current turn done |
| User interrupt / wait | notify | Needs user attention |
| Subagent spawned (task) | subagent_start | Background task starts |
| Subagent completed | subagent_stop | Task finishes (may cause bg_done) |
| Tool call (edit_file, etc.) | touch | Keep-alive: refresh ts |

## Usage

### Stdin mode (standard Beacon contract)

```bash
echo '{"op":"turn_start","sid":"my-session","cwd":"/home/user/proj","label":"birkhoff","raw_task":"implement beacon"}' \
  | ./adapters/reasonix/hook.sh
```

### Direct arg mode

```bash
./adapters/reasonix/hook.sh turn_start "my-session" "/home/user/proj" "birkhoff" \
  --task="implement beacon hook"
```

### Args

| Positional | Description |
|-----------|-------------|
| $1 | op: turn_start/turn_end/notify/subagent_start/subagent_stop/touch |
| $2 | sid: session ID |
| $3 | cwd: working directory |
| $4 | label: agent name or project name |

| -- flag | For ops | Description |
|---------|---------|-------------|
| --task=TEXT | turn_start | Task description (~40 chars) |
| --msg=TEXT | turn_end | Last message summary (~110 chars) |
| --notify-msg=TEXT | notify | Notification message |
| --agent-id=ID | subagent_start/stop | Subagent/task identifier |
| --exit-reason=REASON | subagent_stop | Subagent exit reason |
| --opaque | turn_start | System-injected, preserve existing task |

## Install

```bash
# Quick dev bind (from repo)
bash adapters/reasonix/install.sh --dev

# Skill only (no hook copy)
bash adapters/reasonix/install.sh --dev --skill

# Production
BEACON_HOME="$HOME/.beacon" bash adapters/reasonix/install.sh
```

## Uninstall

```bash
bash adapters/reasonix/uninstall.sh          # remove hook
bash adapters/reasonix/uninstall.sh --skill  # also remove skill
bash adapters/reasonix/uninstall.sh --all    # remove hook + skill + data
```

## Reasonix integration

### Via skill (recommended)

The `beacon` skill at `.reasonix/skills/beacon.md` lets agents emit events:

```
run_skill("beacon", "turn_start mysession /home/user/proj birkhoff --task=my task")
```

### Via nikita.sh wrapper

```bash
#!/usr/bin/env bash
# nikita-beacon.sh - Beacon-aware Reasonix launcher
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BEACON_HOOK="${BEACON_HOOK:-$HOME/.beacon/bin/adapters/reasonix/hook.sh}"

SID="reasonix-$(date +%s)"
[ -f "$BEACON_HOOK" ] && bash "$BEACON_HOOK" turn_start "$SID" "$PWD" "$(hostname)" --task="reasonix session" 2>/dev/null || true

"$SCRIPT_DIR/nikita.sh" "$@"; RC=$?

[ -f "$BEACON_HOOK" ] && bash "$BEACON_HOOK" turn_end "$SID" "$PWD" "$(hostname)" --msg="exit code $RC" 2>/dev/null || true
exit $RC
```

## Quirks

- **No Windows toast**: Linux can't fire Windows toasts. Notification output
  goes to stderr instead.
- **No BEACON_TRANSPORT**: Reasonix runs on native Linux - no WSL cross-fs.
- **Sid strategy**: Should be stable per session. Use timestamps: reasonix-<ts>
  or persist in .reasonix/session.id.
- **Touch frequency**: Each tool call can emit touch. Cheap enough.

## Files

| File | Purpose |
|------|---------|
| hook.sh | Reasonix adapter script (2 invocation modes) |
| install.sh | Install: sessions dir, token, hook copy, skill |
| uninstall.sh | Reverse install |
| README.md | This file |
