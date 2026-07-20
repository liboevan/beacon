# Deploy runbook (for an AI agent)

> 中文: [中文版](deploy-runbook.md)

This is written for an **AI agent landing on a fresh host with zero prior
context**: follow this document to deploy Beacon's producer stack
(`beacon-serve` + one adapter per agent tool) end-to-end and self-verify.
The widget is a separate consumer, out of scope here -- see
[`install.md`](install.md) "挂件端"/widget section.

Architecture background: [`architecture-v2.md`](architecture-v2.md).
Full command-by-command reference: [`install.md`](install.md) "Producer
install" and [`serve.md`](serve.md). This document's job is just to string
those into one runnable, self-verifiable sequence.

## Decision tree: what does this host do?

```
Does this host run at least one agent tool (Claude Code, or a future one)?
├─ yes -> this host is a "producer" host:
│         1. Run install-serve.sh ONCE (once per producer host, regardless
│            of how many agent tools it runs)
│         2. For EACH agent tool this host runs, run
│            install-adapter.sh <tool> once (Claude Code is
│            install-adapter.sh claude; for a new tool see
│            adapters/TEMPLATE.md)
│         3. Go live (3 systemctl/loginctl commands, below)
│         4. Self-verify (below)
│
└─ no, this host is just where you watch the lights (Windows, running the
    widget) -> out of scope here, see install.md "挂件端"/widget section
```

A single host can run **one or more** agent tools at once (e.g. the same
WSL host running both Claude Code and, later, another tool) --
`install-serve.sh` runs once; `install-adapter.sh <tool>` runs once per
tool, independently of each other.

## The exact ordered commands

Assumes a fresh Linux/WSL host that hasn't cloned this repo yet.

```bash
# 1. Clone the repo (where the source lives doesn't matter long-term -- once
#    installed, the repo is source-only, not the runtime; see install.md
#    "Producer install" for the "source == runtime" risk this avoids)
git clone <this-repo-url> beacon
cd beacon

# 2. Install beacon-serve (once per producer host)
bash install/install-serve.sh
# What it does: copies beacon_serve.py to $BEACON_HOME/bin (default
# ~/.beacon/bin), generates/keeps a bearer token (chmod 600), writes the
# systemd user unit (binds 0.0.0.0:7691 by default). Only writes files --
# never goes live automatically.

# 3. Install one adapter per agent tool this host runs
bash install/install-adapter.sh claude
# What it does: copies adapters/_lib/* (the shared core) and
# adapters/claude/hook.* into $BEACON_HOME/bin/adapters/, then runs
# adapters/claude/install.sh, which merges/binds ~/.claude/settings.json's
# 8 events (UserPromptSubmit/Notification/Stop/SubagentStart/SubagentStop/
# PreToolUse/PostToolUse/SessionEnd -- the middle two are the keep-alive, see
# adapters/claude/README.md "Keep-alive"; SessionEnd is the closed-session
# zombie fix) to the installed hook.sh path.
#
# If this host also runs another agent tool, run it again:
#   bash install/install-adapter.sh <another-tool>

# 4. Go live -- a separate step that needs a human's confirmation; both
#    scripts above only PRINT these commands, never run them:
systemctl --user daemon-reload
systemctl --user enable --now beacon-serve
loginctl enable-linger "$USER"   # keeps beacon-serve running after logout

# 5. Self-verify -- see below
```

## Validating these two scripts themselves in a sandbox: `--no-systemctl` (important -- already caused two live incidents)

`install/install-serve.sh` and `install/uninstall-serve.sh`'s
`$BEACON_HOME`/`$SYSTEMD_USER_UNIT_DIR` only redirect **file paths** -- every
`systemctl --user` call ALWAYS targets the real user systemd session,
regardless of any env override. This has already, for real, stopped/disabled
the live `beacon-serve.service` twice during testing.

If you're an AI agent validating/self-testing these two scripts themselves
(not actually going live/tearing down for real): **always add
`--no-systemctl` first**. Both scripts accept it -- every file operation
(copy, unit-file write, purge) still runs exactly as without the flag, but
every `systemctl --user` call is skipped, printing what it would have run
instead. For example:

```bash
BEACON_HOME=/tmp/beacon-scratch bash install/install-serve.sh --no-systemctl
BEACON_HOME=/tmp/beacon-scratch bash install/uninstall-serve.sh --no-systemctl --purge
```

If you need to exercise a script that calls `systemctl` *indirectly* (no
`--no-systemctl` switch of its own), use a fake `systemctl` shim earliest on
PATH instead (a script that just logs its args and exits 0) -- verify with
`which systemctl` that it resolves to your shim before running anything.

Only skip `--no-systemctl` when you deliberately mean to bring this host's
`beacon-serve` up or down for real -- i.e. running step 4's three real
`systemctl`/`loginctl` commands below (or the uninstall script's real
disable/daemon-reload).

## Self-verify (the AI can run these itself)

**1. `beacon-serve` is alive and auth works:**

```bash
TOKEN=$(cat ~/.beacon/token)
curl -s -o /dev/null -w "%{http_code}\n" -H "Authorization: Bearer $TOKEN" \
  http://127.0.0.1:7691/sessions
# expect: 200
```

If it's not 200: first confirm the 3 `systemctl`/`loginctl` commands from
step 4 actually ran (`systemctl --user is-active beacon-serve` should show
`active`), then confirm the token value matches exactly (`~/.beacon/token`'s
content must be identical to what `curl` used).

**2. A session file appears in `~/.beacon/sessions` after the tool runs a
turn:**

```bash
ls ~/.beacon/sessions/
# Do one real turn with the tool (e.g. ask Claude Code a question), then:
ls ~/.beacon/sessions/
# expect: a new <session_id>.json file, with "state" one of
# working/waiting/bg_done
cat ~/.beacon/sessions/*.json | tail -c 500
```

If you installed the Claude Code adapter and don't have a real session
handy, you can also feed a dry-run event by hand to verify the adapter
itself works (no need for an actual Claude Code turn) -- see
[`install.md`](install.md) "手动测试"/manual testing section's dry-run
examples.

**3. A cross-host widget can actually reach it (if this is a remote-
observability deployment):**

On the machine where the widget runs (typically Windows), run the
equivalent check against this producer host's address:

```powershell
$token = "<paste the value from ~/.beacon/token>"
Invoke-WebRequest -Uri "http://<this producer host's address>:7691/sessions" `
  -Headers @{ Authorization = "Bearer $token" }
# expect: StatusCode 200
```

If this fails -- see "Reachability: prompt the human" below. A failure here
is almost always a network-reachability issue, not a Beacon configuration
issue.

## Reachability: prompt the human (Beacon doesn't own this)

**Beacon's own job stops at**: `beacon-serve` binds `0.0.0.0` with
bearer-token auth, and the widget polls whatever address you configure in
`sources`. **Actually making that address routable from another machine is
the human's own network setup** -- not something this install flow solves.
But as the AI running this runbook, you should **prompt the human** at the
right moment rather than pretend this step doesn't exist:

| Topology | What the human needs to do |
|----------|-------------------------------|
| **WSL2 mirrored networking mode** | WSL's services share the Windows host's own network interface, but Windows' own firewall still blocks inbound connections from other machines -- needs one inbound rule on Windows (elevated PowerShell), e.g.: `New-NetFirewallRule -DisplayName "Beacon serve" -Direction Inbound -Protocol TCP -LocalPort 7691 -Action Allow` |
| **WSL2 NAT (default) networking mode** | WSL has its own private subnet; the Windows host itself can reach the WSL service via `localhost`/`127.0.0.1` (why same-machine setups need no extra config), but reaching it **from another machine** needs extra port-forwarding/proxy rules -- usually more hassle than just switching to mirrored mode, worth suggesting to the human |
| **Native Linux (e.g. a headless NUC)** | Usually directly reachable (same interface) -- just confirm the distro's own firewall (`ufw`/`firewalld` etc., if enabled) allows port 7691 |
| **Tailscale / other VPN** | Entirely the human's own setup to build and maintain -- Beacon doesn't know or need to know there's a VPN underneath; as long as the address routes, `beacon-serve`'s own side needs no extra config |

Don't change firewall rules or install a VPN on the human's behalf -- this
step is always "prompt + give the exact command," with the human deciding
whether and when to run it.

## Acceptance framing

This runbook is considered "complete" if and only if: an AI agent with zero
prior Beacon context can deploy `beacon-serve` + at least one adapter to a
fresh host using ONLY this document (without needing to read every line of
`install.md`'s fuller reference, though that remains available), and confirm
success using the "Self-verify" checks above.
