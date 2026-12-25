# Install

> 中文: [中文版](install.md)

How to build the widget and wire the hook into Claude Code, for both host
topologies, plus manual testing and the repo layout. See
[`lamp-semantics.en.md`](lamp-semantics.en.md) for the state machine the hook
implements, [`event-schema.en.md`](event-schema.en.md) for the JSON contract,
[`config.en.md`](config.en.md) for every widget/hook config key, and the
repo root [`README.en.md`](../README.en.md) for the project overview.

Beacon's build does **not** run any installer and does **not** touch
`~/.claude/settings.json` (WSL or Windows) or any other hook you may already
have bound there. Everything below is manual/opt-in.

## Two host topologies

Claude Code can run in two places relative to the widget (which always runs
on Windows). Pick the install path that matches where *your* Claude Code
process runs — this is the "flag" that selects which hook variant and which
`settings.json` gets bound:

| Topology | Claude Code runs in | Hook script | Bound in | State written to |
|----------|---------------------|-------------|----------|-------------------|
| **WSL** | WSL (Linux) | `adapters/claude/hook.sh` (bash) | WSL's `~/.claude/settings.json` | `~/.beacon/sessions/` in WSL; `/mnt/c/Users/<user>/.beacon/sessions/` with `BEACON_TRANSPORT=windows-mount` |
| **Native Windows** | Windows directly, no WSL | `adapters/claude/hook.ps1` (PowerShell) | Windows' `%USERPROFILE%\.claude\settings.json` | local `%USERPROFILE%\.beacon\sessions\` |

Both hook variants write the same per-session JSON format and handle the same 8
events (`UserPromptSubmit` / `Notification` / `Stop` / `SubagentStart` /
`SubagentStop` / `PreToolUse` / `PostToolUse` / `SessionEnd`), but `hook.ps1`
follows an earlier set of rules: no `idle` state, no jump, fewer `reason` values.
See [`event-schema.en.md`](event-schema.en.md) "Hook variant parity". The widget
(`windows/beacon-widget/`) doesn't know or care which topology wrote a given
session file; it just polls the sessions directory, which is why both
variants converge on the same directory shape.

## Prerequisites

- **Windows side (both topologies)**: Windows 10/11 to *run* the widget —
  nothing else. The documented build (Docker container, self-contained
  publish) bundles its own .NET runtime into the exe, so the .NET 8 Desktop
  Runtime does **not** need to be installed on the machine running it. (Only
  the local `dotnet build` fallback — see "Widget side" below — needs the
  Desktop Runtime present to run and the .NET 8 SDK present to build.)
- **Build machine**: Docker (Docker Desktop with WSL integration, if
  building from WSL) — no local .NET SDK needed. See "Widget side" below.
- **WSL topology only**: `python3` reachable in WSL (used by
  `adapters/claude/hook.sh`, the shared
  `adapters/_lib/beacon_adapter_engine.py`, and
  `adapters/claude/install.sh`/`uninstall.sh` for JSON handling), and
  `cmd.exe`/`powershell.exe` reachable from WSL (standard WSL↔Windows
  interop, on by default).
- **Native-Windows topology only**: nothing beyond the Windows-side
  prerequisites above — `adapters/claude/hook.ps1` and
  `windows/install-hook.ps1` are pure PowerShell, no external interpreter.

## Quick start (file mode — the default)

The simplest deployment, and the one most people want: Claude Code and the
widget on the SAME Windows box, no remote viewing, and **no `beacon-serve` at
all**. Three steps:

1. **Build the widget** (once, in Docker — no local .NET needed):
   ```bash
   cd /path/to/beacon && ./build-widget.sh
   ```
2. **Wire the hook into Claude Code's settings.json** — pick by where Claude
   Code runs:
   - **Native Windows**: bind `hook.ps1` (paste the block in "Path B" below,
     or run `windows/install-hook.ps1`). Writes `%USERPROFILE%\.beacon\sessions`
     directly.
   - **WSL**: bind `hook.sh` with `BEACON_TRANSPORT=windows-mount` in front of
     the command (see "Path A" below and
     [`event-schema.en.md`](event-schema.en.md) "Where the sid file is
     written") so it cross-writes the Windows sessions dir the widget reads.
3. **Run the widget** with `sources` left at its default empty list in
   `config.json`:
   ```powershell
   & "C:\path\to\beacon\windows\beacon-widget\publish\beacon-widget.exe"
   ```
   Leave `"sources": []` — that **is** file mode (the widget reads the local
   sessions dir; see [`config.en.md`](config.en.md) "sources").

That's the whole thing — no `beacon-serve`, no HTTP, no token. To view
sessions from **another machine**, you want serve mode instead — see "Producer
install — advanced: multi-host / remote viewing" below and
[`deploy-runbook.en.md`](deploy-runbook.en.md).

## Install (manual — nothing here is run automatically)

Pick the path that matches where Claude Code actually runs (see "Two host
topologies" above). For each path, the **manual paste-in** is the primary,
recommended method — it's the most transparent way to see exactly what's
being added to your `settings.json`. A merge-installer script is also
provided as an optional one-command alternative.

### Path A — Claude Code in WSL

**Set up the hook (manual — recommended):**

Open `~/.claude/settings.json` (create it as `{}` if it doesn't exist yet)
and add the block below. If you already have a `"hooks"` key, **append**
each event's array entry to whatever is already there for that event — do
not replace the whole `"hooks"` object, and do not remove any existing
binding unless you mean to (see "Toasts and other hooks on these events"
below).

```json
{
  "hooks": {
    "UserPromptSubmit": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "SubagentStart": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "SubagentStop": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "PreToolUse": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "PostToolUse": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ],
    "SessionEnd": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/adapters/claude/hook.sh" } ] }
    ]
  }
}
```

`PreToolUse`/`PostToolUse` are the v2 wrap-up Pass B keep-alive bindings --
they re-stamp `ts` and notice questions and answered prompts; they never fire a
toast (see
[`event-schema.en.md`](event-schema.en.md) "Hook events consumed").
`SessionEnd` is the closed-session zombie fix -- it deletes that session's
sid file so a closed session never lingers lit; also never fires a toast.
(Use the absolute path to `adapters/claude/hook.sh` wherever you've cloned
this repo.) Restart/reload your Claude Code session(s) to pick up the
binding.

If you already have another hook that fires notifications/toasts bound on
any of these events, remove that command entry once you've confirmed
Beacon is working — otherwise you'll get one toast from each.

**…or use the installer (optional):**

```bash
# review it first if you like, then:
bash /path/to/beacon/adapters/claude/install.sh --dev
```

`--dev` is the recommended quick-local-verification mode here — it binds
directly to **this repo's own** `adapters/claude/hook.sh` path (instead of
installing to `$BEACON_HOME` first and binding that copy — see "Producer
install" below). This creates `~/.claude` (and an empty `settings.json`) if
missing, backs up any existing `~/.claude/settings.json` (timestamped
`.beacon-backup-<ts>` copy next to it), then **merges** a new hook-group
binding `adapters/claude/hook.sh` (absolute path) onto all 8 events (including the v2 wrap-up Pass B PreToolUse/PostToolUse keep-alive events and the SessionEnd closed-session zombie fix -- see event-schema.en.md), the same
way the manual paste-in does. It does **not** clobber any event: any other
hook already bound there is left completely intact, as is every other
`settings.json` key. It is idempotent — re-running it detects Beacon's own
binding by its script path and skips it, never stacking duplicate entries.
If an existing non-Beacon binding is detected on any event, it prints a
warning and does **not** touch it.

**Uninstall (WSL host, if you used the installer):**

```bash
bash /path/to/beacon/adapters/claude/uninstall.sh --dev
```

Backs up `settings.json` first, then removes *only* Beacon's command entries
from those 8 events (everything else — any other hooks, other
keys — is left untouched), and, as a courtesy, best-effort removes the
Windows login-startup shortcut too (via `powershell.exe` interop — never
fails the script if interop isn't reachable). Reversible: re-run
`adapters/claude/install.sh --dev` (and `windows/install.ps1`) to reinstate.
(If you set the hook up manually, just remove the block yourself.)

**Widget side (Windows)** — same as Path B's widget step, below.

### Producer install — advanced: multi-host / remote viewing (serve mode, stable install directory)

> **This is the advanced serve-mode path; single-box users don't need it.**
> You only want it when viewing sessions from **another machine** (the widget
> on a different host than Claude Code) — it installs `beacon-serve` (exposing
> this host's sessions directory over HTTP), and the widget's `sources` then
> gets `{url, token}` entries. For single-box use, the "Quick start (file
> mode)" above is all you need — skip this section. The full deploy order for
> both modes is in [`deploy-runbook.en.md`](deploy-runbook.en.md).

> **v2 Phase 1/Phase 2 both implemented (`v2-wrapup` branch, not yet
> merged/shipped).** See step 3 below — `beacon-serve`'s systemd unit binds
> `0.0.0.0` by default (not loopback-only), with the bearer token as the
> sole security boundary. **2026-07 wrap-up**: the installer split into two
> independent halves, following the "the producer follows the agent"
> principle — `beacon-serve` itself (once per host, tool-agnostic) and each
> agent tool's own adapter (once per tool) — see below. The full deploy
> -from-scratch-to-self-verify sequence is in
> [`deploy-runbook.en.md`](deploy-runbook.en.md).

Both the manual paste-in and `adapters/claude/install.sh --dev` above bind
the hook to **this git repo's own** `adapters/claude/hook.sh` path — fine
for a one-off check, but if you intend to keep the hook wired up long-term,
especially alongside running [`beacon-serve`](serve.en.md), that means
source == runtime: a `git pull`/`checkout`/worktree switch changes files
out from under an actively bound/running service. The two scripts below
copy the producer stack out of the repo into a stable install directory,
then bind things to **that installed copy** instead of the repo itself —
the repo becomes source-only afterward, no longer runtime:

- **`install/install-serve.sh`** — installs `beacon-serve` only
  (tool-agnostic, once per host).
- **`install/install-adapter.sh <tool>`** — installs one agent tool's
  adapter (once per tool; Claude Code is `install-adapter.sh claude`).

`install/install-producer.sh` still exists, as a **thin wrapper** around
these two (equivalent to running `install-serve.sh` then
`install-adapter.sh claude` — the common single-box WSL case Evan actually
uses), duplicating no logic, so nothing that already references it breaks.

**`$BEACON_HOME` layout** (default `~/.beacon`, overridable via the
same-named environment variable — this is what makes the whole mechanism
testable against a scratch prefix):

| Path | Contents |
|------|----------|
| `$BEACON_HOME/bin/` | `beacon_serve.py`, `run-beacon-serve.sh` (installs `beacon-serve`) |
| `$BEACON_HOME/bin/adapters/_lib/` | the shared, tool-agnostic core (`beacon-adapter.sh`/`.ps1`, `beacon_adapter_engine.py`) — copied/refreshed whenever any adapter is installed |
| `$BEACON_HOME/bin/adapters/<tool>/` | a tool's adapter runtime files (e.g. `adapters/claude/`'s `hook.sh`/`hook.ps1`) — the installed layout **mirrors** the repo's own `adapters/` tree exactly, so relative-path assumptions in `hook.sh` (like "look one level up for `_lib`") keep working unchanged after install, with no rewriting needed |
| `$BEACON_HOME/sessions/` | per-session JSON files (an adapter writes, `beacon-serve` reads) |
| `$BEACON_HOME/token` | `beacon-serve`'s bearer token (chmod 600) — generated once, only if not already present; re-running install never invalidates a token you've already pasted into the widget's `sources` config. This is the **single source of truth** for the token — `beacon_serve.py` reads this file directly via `--token-file`; there is no derived env file |

**Install `beacon-serve` (once per producer host):**

```bash
bash /path/to/beacon/install/install-serve.sh
```

What it does (full detail in the script's own comments):

1. Copies `serve/beacon_serve.py` into `$BEACON_HOME/bin/` (`chmod +x`), regenerates a `run-beacon-serve.sh`.
2. Generates a random token into `$BEACON_HOME/token` (`chmod 600`) if one isn't already present — otherwise leaves it untouched.
3. Writes/overwrites the systemd user unit `~/.config/systemd/user/beacon-serve.service` — `ExecStart` runs the installed `beacon_serve.py` directly with `--sessions-dir $SESSIONS_DIR --token-file $TOKEN_FILE --host $BEACON_SERVE_HOST` (`$BEACON_SERVE_HOST` defaults to `0.0.0.0` — every interface, not loopback-only — so the installed service is reachable over the LAN/whatever VPN you've set up, e.g. Tailscale; the bearer token is the sole access-control boundary at that point — see [`serve.en.md`](serve.en.md) "Binding" for the security note. Override at install time, e.g. `BEACON_SERVE_HOST=127.0.0.1 bash install/install-serve.sh`, to keep a given install loopback-only instead); `beacon_serve.py` reads the token itself from `$BEACON_HOME/token` at startup, so there's no derived `EnvironmentFile`. **This step only writes the file** — it never runs `systemctl --user daemon-reload`/`enable`/`start` (see "Go live" below).

**Install an adapter (once per agent tool this host runs):**

```bash
bash /path/to/beacon/install/install-adapter.sh claude
```

What it does (full detail in the script's own comments):

1. Validates `adapters/claude/install.sh` exists in this repo (a missing/unknown `<tool>` prints usage + the list of tools available in this repo, non-zero exit).
2. Copies/refreshes the shared `adapters/_lib/*` into `$BEACON_HOME/bin/adapters/_lib/`.
3. Copies `adapters/claude/hook.*` (`hook.sh`, `hook.py`, `hook.ps1`) and `translate.py` into `$BEACON_HOME/bin/adapters/claude/`.
4. Runs `adapters/claude/install.sh` (with `$BEACON_INSTALLED_ADAPTER_DIR` set to the directory just installed) — retargets the hook binding to the installed path across all 8 events: same merge/backup/idempotent guarantees as the manual paste-in/`--dev` (never clobbers an event, never touches another hook, backs up settings.json, warns without touching an unrelated existing binding), plus one addition: if it detects an *existing* Beacon binding — this repo's own path, the pre-v2 `hook/beacon-hook.sh` path, or a previous install's path — it **replaces** it with the new installed-path binding instead of leaving both in place (which would double-write/double-toast).

**Faster on a host that runs `beacon-serve`: HTTP hooks.**

```bash
bash /path/to/beacon/install/install-adapter.sh claude --http
```

This binds the same 8 events as Claude Code `type: "http"` hooks that post to
`beacon-serve`'s local ingest listener, in place of the command bindings. No
process starts per event (under 1 ms per event measured, against about 18 ms
for the command hook), and the records are the same. The cost: `beacon-serve`
must be running on this host. While it is down the lamps do not update and
Claude Code waits 2 seconds on every event. Run the command without `--http`
to switch back; each run replaces the other kind of binding. See
[`serve.en.md`](serve.en.md) "Ingest".

If this host also runs another agent tool, run `install-adapter.sh <tool>`
again for that tool — independent of any other tool already installed.

**Go live — a separate step gated on Evan's explicit approval; both installers above only print this, they never run it for you:**

```bash
systemctl --user daemon-reload
systemctl --user enable --now beacon-serve
loginctl enable-linger "$USER"   # keeps beacon-serve running after you log out
```

(A systemd user instance normally only runs while you have an active login
session; `enable-linger` lifts that restriction.)

**Token coordination:** the widget's `sources` entry for this producer must
use the exact same `token` value as `$BEACON_HOME/token` — see
[`serve.en.md`](serve.en.md) "Wiring it into the widget".

**Uninstall:**

```bash
bash /path/to/beacon/install/uninstall-adapter.sh claude     # unbind one tool first
bash /path/to/beacon/install/uninstall-serve.sh              # then tear down beacon-serve; leaves sessions/ and token
bash /path/to/beacon/install/uninstall-serve.sh --purge      # also removes sessions/ and token
```

`uninstall-adapter.sh <tool>` reverses `install-adapter.sh <tool>`: runs
`adapters/<tool>/uninstall.sh` to unbind (backs up settings.json), then
removes the copies under `$BEACON_HOME/bin/adapters/<tool>/` (deliberately
leaving `adapters/_lib/` in place — other installed adapters may still
depend on it, and it's a few KB of read-only library code, harmless to
leave behind). `uninstall-serve.sh` stops+disables the systemd service,
removes the unit file, removes the runtime copy of `beacon-serve` under
`$BEACON_HOME/bin/`. `sessions/` and `token` are left in place by default
(the widget's config may already reference the token); `--purge` removes
those too, and `$BEACON_HOME` itself if left empty as a result.

`install/install-producer.sh`/`uninstall-producer.sh` remain available as
thin wrappers around the two steps above (the common single-box case):

```bash
bash /path/to/beacon/install/install-producer.sh
bash /path/to/beacon/install/uninstall-producer.sh          # leaves sessions/ and token
bash /path/to/beacon/install/uninstall-producer.sh --purge  # also removes sessions/ and token
```

**Scratch-prefix testing (no live install touched):** every install/uninstall
script honors `BEACON_HOME`, `CLAUDE_SETTINGS_FILE` (same convention as
above), and `SYSTEMD_USER_UNIT_DIR` environment overrides — point them at
scratch paths to verify the merge/idempotent/cleanup behavior without
touching a real install or the real systemd user instance.
`install-serve.sh`/`install-producer.sh` also honor `BEACON_SERVE_HOST`
(install-time only, baked into the generated unit's `ExecStart`); this one
is independent of scratch-vs-real, since it's the bind address, not a path.
The generated unit file can be statically checked with
`systemd-analyze --user verify <unit-file-path>`, no need to wire it into
the actual systemd user instance.

**`adapters/claude/install.sh --dev`/`uninstall.sh --dev` remain available**
as a quick way to test/iterate locally (binding straight to the repo path,
skipping `install-adapter.sh`'s copy step) — this directly carries forward
the pre-v2 `hook/install.sh`/`hook/uninstall.sh` "dev-iteration quick-bind"
capability, now covering all 8 events (the old scripts only ever bound 3 —
they predated `SubagentStart`/`SubagentStop` being added and were never
updated; fixed in passing here rather than left as a silent gap). But as
noted above, `install-serve.sh` + `install-adapter.sh` is the recommended
path for anything you intend to keep running long-term, for the "source ==
runtime" reason at the top of this section.

### Path B — Claude Code natively on Windows (no WSL)

**Set up the hook (manual — recommended):**

Open `%USERPROFILE%\.claude\settings.json` (create it as `{}` if it doesn't
exist yet) and add the block below. Same rule as Path A: if you already have
a `"hooks"` key, **append** each event's array entry to what's already there
— don't replace the whole object, don't remove an existing binding unless
you mean to.

```json
{
  "hooks": {
    "UserPromptSubmit": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "SubagentStart": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "SubagentStop": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "PreToolUse": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "PostToolUse": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ],
    "SessionEnd": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\adapters\\claude\\hook.ps1\"" } ] }
    ]
  }
}
```

`PreToolUse`/`PostToolUse` are the v2 wrap-up Pass B keep-alive bindings --
same rationale as Path A's identical two entries above. `SessionEnd` is the
closed-session zombie fix -- same rationale as Path A's entry above. (Adjust
the path to wherever you've cloned this repo.) Restart/reload your Claude
Code session(s) to pick up the binding. As with Path A, remove any old
notification/toast-firing hook binding on these events once Beacon is
confirmed working, to avoid double toasts.

**…or use the installer (optional):**

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\path\to\beacon\windows\install-hook.ps1"
```

Same merge/backup/idempotent guarantees as `adapters/claude/install.sh --dev`
above, but targets Windows' own `%USERPROFILE%\.claude\settings.json` and
binds `adapters/claude/hook.ps1` (via the same
`powershell.exe -NoProfile -ExecutionPolicy Bypass -File "...\hook.ps1"`
command shown above) instead, across the same all 8 events (**v2 wrap-up
Pass C**: this installer used to only bind the first 3 -- `UserPromptSubmit`
/ `Notification` / `Stop` -- which left a native-Windows Claude install
without the `PreToolUse`/`PostToolUse` keep-alive fix that
`adapters/claude/install.sh` already covered; fixed here so both paths bind
the identical event set `adapters/claude/hook.ps1` itself handles;
`SessionEnd` was added later, alongside the closed-session zombie fix). Same
existing-binding-detection warning, same "never touches any other key"
guarantee.

**Uninstall (native-Windows host, if you used the installer):**

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\path\to\beacon\windows\uninstall.ps1"
```

One script reverses both `windows/install-hook.ps1` (removes only Beacon's
hook entries, backs up settings.json first) and `windows/install.ps1`
(removes the startup shortcut) for this host. Reversible: re-run both
installers to reinstate. (If you set the hook up manually, just remove the
block yourself.)

**Widget side** — same as below; the widget is topology-independent (it
always runs on Windows, regardless of where Claude Code runs).

### Widget side (both paths — Windows)

**Build once, in Docker (primary, recommended)** — no local .NET SDK
required, from WSL or Linux with Docker (Docker Desktop, WSL integration
enabled):

```bash
cd /path/to/beacon
./build-widget.sh
```

This runs `windows/beacon-widget/Dockerfile` (built on
`mcr.microsoft.com/dotnet/sdk:8.0`), which does a self-contained,
single-file `win-x64` publish inside the container:

```
dotnet publish beacon-widget.csproj -c Release -r win-x64 --self-contained true \
  -p:EnableWindowsTargeting=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o /out
```

(`EnableWindowsTargeting=true` is what lets the Linux-based SDK image
cross-compile a `net8.0-windows` WPF project at all — WPF's build targets
normally refuse to load outside Windows.) The script extracts the artifact
to `windows/beacon-widget/publish/beacon-widget.exe` — one file, ~150MB,
self-contained (bundles its own .NET runtime — the machine running it needs
**no** .NET SDK and **no** .NET Desktop Runtime installed), and carries
`beacon.ico` as both the exe's own file icon (`ApplicationIcon` in the
csproj) and the live WPF window's `Icon` (title bar / Alt-Tab / taskbar
thumbnail — see `MainWindow.LoadAppIcon()`), and `app.manifest`'s
Per-Monitor-V2 DPI declaration (`ApplicationManifest` in the csproj — see
[`lamp-semantics.en.md`](lamp-semantics.en.md) "High-DPI"). Expected result
each build: builds clean, launches on Windows as a single stable process
(`Get-Process` shows `Responding: True`), holds the single-instance mutex
guard (a second launch attempt exits immediately, no duplicate process),
and the lamp row renders correctly at any display scale. Re-verify
interactively (see "Manual testing" below) after any change to the csproj
or app source.

**Run it** — just launch the exe directly, no PowerShell wrapper and no
execution-policy step needed:

```powershell
& "C:\path\to\beacon\windows\beacon-widget\publish\beacon-widget.exe"
```

(Adjust the path — from WSL, this repo's Windows-visible path will be under
`\\wsl$\...`/`\\wsl.localhost\...` or wherever you've cloned/copied it; the
exe runs fine from a UNC path.) The single-instance guard means running
this again while one is already up is harmless — the second process exits
immediately.

**Build locally instead (fallback, needs the .NET 8 SDK on the build
machine and the .NET 8 Desktop Runtime on the run machine)**:

```powershell
cd "C:\path\to\beacon\windows\beacon-widget"
dotnet build -c Release
```

This produces
`windows\beacon-widget\bin\Release\net8.0-windows\beacon-widget.exe`, a
framework-dependent Windows executable (needs the Desktop Runtime already
on the machine running it). Commit only the source + `.csproj`/`.manifest`,
never the `bin`/`obj`/`publish` build output (already in `.gitignore`).

To have it launch automatically at login, there are two options — the more
complete one-shot option below ("Widget self-install"), or this lighter
option that only creates a startup shortcut (doesn't copy the exe, doesn't
write a config.json template):

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\path\to\beacon\windows\install.ps1"
```

This drops a shortcut in your Startup folder
(`%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Beacon.lnk`)
pointing straight at the built exe. Re-running the installer overwrites the
same shortcut rather than stacking a second one; it errors out with a clear
message if you haven't built the exe yet. Uninstall with
`windows\uninstall.ps1` (also cleans up the hook binding, if any — see
above), or just delete that one `.lnk` file.

### Widget self-install — `beacon-widget.exe --install` / `--uninstall`

**v2 polish** — a more complete one-shot alternative to
`windows\install.ps1` above (which only creates a startup shortcut — you
still have to build the exe and put it somewhere yourself): copies the
already-built exe to a stable per-user install directory, writes the
first-run config.json template, and creates BOTH a Start Menu shortcut and
an (optional) startup-autostart shortcut. **Never requires elevation**,
**never** touches the firewall or any network config — purely file +
shortcut operations. Can be run from anywhere (e.g.
`D:\beacon-widget.exe --install`), since it copies "the exe that's
currently running", not something resolved relative to a fixed path.

```powershell
& "C:\path\to\beacon\windows\beacon-widget\publish\beacon-widget.exe" --install
# Don't want autostart? add --no-autostart:
& "...\beacon-widget.exe" --install --no-autostart
# Don't want it launched immediately after install? add --no-launch:
& "...\beacon-widget.exe" --install --no-launch
```

What it does:

1. Copies the running exe to `%USERPROFILE%\.beacon\bin\beacon-widget.exe`
   (creating directories as needed). If it's already running from that
   installed path (e.g. re-running `--install` to update an existing
   install), it skips the copy and prints "already running from the
   installed path — exe copy unchanged" instead. **v2 wrap-up Pass C**: if
   a *previously*-installed `beacon-widget.exe` is running from that same
   path (a different process than the one running `--install` right now)
   and holds the file locked, the copy fails with a Windows sharing-
   violation error on a plain overwrite — `--install` now detects this,
   finds the running instance(s) at that exact installed path (never a
   process running from somewhere else, e.g. a dev build), stops them
   best-effort (a graceful close attempt, then a kill if that doesn't work
   within ~2s), and retries the copy once. Never elevates, never touches
   the firewall/network — this only stops a per-user process the current
   user already owns. If it still can't copy afterward (stop attempt
   failed, or something else is holding the file), it prints a clear
   `error: ... please close the running Beacon and retry --install.`
   message and exits non-zero rather than silently failing — visible in
   the console thanks to the same `AttachConsole` feedback described below.
   Idempotent either way: re-running `--install` after manually closing
   Beacon yourself works exactly as it always has.
2. If `%USERPROFILE%\.beacon\config.json` doesn't exist yet, writes the
   full commented JSONC template (the exact same one a first-run GUI
   writes, from the same source, `BeaconConfig.ConfigTemplateJson` — see
   [`config.en.md`](config.en.md)) — if it already exists, **leaves it
   completely untouched** (never overwrites a token/sources list you've
   already filled in).
3. Best-effort copies the embedded `beacon.ico` resource alongside the
   installed exe (purely a convenience — doesn't affect either shortcut
   below's icon, since they point at the exe itself, which already carries
   its own icon via `ApplicationIcon`, regardless of whether this step
   succeeds).
4. Creates a Start Menu shortcut
   (`%APPDATA%\Microsoft\Windows\Start Menu\Programs\Beacon.lnk`) pointing
   at the installed exe.
5. Creates a Startup-folder (autostart) shortcut
   (`%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\Beacon.lnk`) —
   unless `--no-autostart` was passed, in which case this step is skipped,
   AND an existing autostart shortcut (if any) is actively removed — so the
   flag stays meaningful on a repeat run, not just the first install.
6. On success, launches the newly-installed widget (unless `--no-launch` was
   passed) so it's running immediately rather than leaving you to find and
   double-click it yourself. Skips the launch (with a message) if an
   instance already appears to be running; even without that check, a
   redundant second instance would just self-exit quietly on its own (the
   widget's single-instance guard — see [`lamp-semantics.en.md`](lamp-semantics.en.md)).
   `--uninstall` never launches anything.

Idempotent — safe to re-run any number of times: updates the installed exe
copy in place, never overwrites an existing config.json/token, and
re-creating a shortcut just overwrites the same file rather than stacking
another. Every step is independently best-effort — one step failing (e.g.
COM interop unavailable for a shortcut) never aborts the rest, and it
prints exactly what it did or why it couldn't.

**Console text feedback:** `beacon-widget.exe` is a `WinExe` (no console
subsystem), so running `--install`/`--uninstall` from PowerShell/cmd
attaches to that terminal's console (`AttachConsole`) so the output above —
including the final `== Install complete ==` / `== Uninstall complete ==`
line, or a clear `error:`/`note:` line on failure — actually shows up
there. If there's no parent console at all (e.g. double-clicked from
Explorer), this degrades silently by design: no new console window is
popped open, the action still runs, it just produces no visible text.
Exit codes are unaffected either way: `0` on success, non-zero on failure.

```powershell
& "...\beacon-widget.exe" --uninstall
# Also remove the installed exe/icon copy:
& "...\beacon-widget.exe" --uninstall --purge
```

`--uninstall` reverses `--install`: removes the Start Menu shortcut and the
startup shortcut. **Always leaves config.json** (and any existing sessions)
in place — that's the widget's own data, not something this particular
install action put there. Pass `--purge` to additionally remove the
installed exe/icon copy under `%USERPROFILE%\.beacon\bin\` (and that bin
directory itself, if it becomes empty as a result). Also never requires
elevation, and prints exactly what it did. `--uninstall` never launches
anything (the run-after-install behavior above is `--install`-only).

### Toasts and other hooks on these events

Beacon's hook (either variant) fires a Windows toast on its own (see
[`event-schema.en.md`](event-schema.en.md) "Toasts (hook side effect)"). If
you already have another hook that fires notifications/toasts bound on
`UserPromptSubmit` / `Notification` / `Stop`, appending Beacon means you'll
get one from each — remove whichever you don't want. Neither the manual
paste-in nor either installer touches a pre-existing binding on those events
— that's your call to make in your own `settings.json`.

## Manual testing (no installers required)

**Widget, headless (no GUI needed):** the exe supports a `--selftest` mode
that runs the exact same reduce/priority/decay logic the live GUI uses
against a directory of session files and prints the result as JSON — no
window, no Dispatcher:

Use a **scratch temp directory**, never your real `~/.beacon/sessions` —
`--selftest` takes an explicit directory argument specifically so a test run
never touches (or deletes files from) the live sessions dir your actual
hook/widget pair depends on:

```powershell
$testDir = Join-Path $env:TEMP 'beacon-selftest'
mkdir -Force $testDir
@'
{"sid":"test1234","who":"nikita","task":"traffic-light widget","state":"waiting","ts":1737000000,"cwd":"/home/dev/projects/myrepo","msg":""}
'@ | Set-Content (Join-Path $testDir 'test1234.json')

& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest $testDir --now 1737000000
# {"red":"blink","amber":"off","green":"off","context":"nikita — traffic-light widget","session_count":1}

Remove-Item $testDir -Recurse -Force
```

Pass `--now <unixSeconds>` to pin the reduction to a specific instant
(useful for exercising the blink/solid/decay windows deterministically
instead of waiting on the wall clock — the example above pins it to match
the fixture's own `ts`), and `--config <path>` to point at a scratch config
instead of the live one. `--delete` opts the run into actually pruning
`drop_minutes`-expired files (off by default in selftest, so a verification
run never mutates a real sessions directory by accident). Run **without**
`--selftest` to see the actual GUI.

**Widget, headless, virtual-desktop pin self-test:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-pin
# {"simulated_failure_returned_false":true,"real_attempt_pinned":false,"process_still_alive":true}
```

This forces the pin path to fail (simulating e.g. a future Windows update
that breaks it), then confirms the failure was fully swallowed — the call
returns `false` rather than throwing, and the process reaches the end of
`Main` and exits cleanly either way. `real_attempt_pinned` legitimately
varies by host (Windows build, whether the undocumented interface is
present) and is printed for visibility only, not as a pass/fail signal —
the pass/fail signal is solely whether the simulated failure was contained.
See [`lamp-semantics.en.md`](lamp-semantics.en.md) "Pin to all virtual
desktops" for the feature this proves.

**Widget, headless, v2-polish lamp-effects self-test:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-effects
```

Feeds one `LampEffectsState` instance a scripted sequence of (session
records, previous lamp snapshot, current lamp snapshot, instant) steps —
again no window/Dispatcher — verifying: green-pulse's ts-delta trigger
(never fires on first sight, never fires on mere poll jitter, does fire on
an actual ts advance); entry-pulse (fires on off→lit, and doesn't
double-fire alongside green-pulse for the same transition); red-escalation's
`red_escalate_minutes` threshold (not escalated right as a session enters
waiting, escalated once 5 minutes have passed, never escalated when the
threshold is `0`); and idle-heartbeat's pure decision function (all-off +
enabled → true, all-off + disabled → false, not-all-off → false, **and**,
v2 wrap-up Pass C, all-off + enabled but `anyHealthySource=false` → false —
the idle-heartbeat/border-health coupling fix). Prints each step's result
JSON plus a per-step `pass` and an overall `allPass`; non-zero exit means at
least one step failed. Verifies [`lamp-semantics.en.md`](lamp-semantics.en.md)
"Lamp effects (v2 polish)" and "Idle-heartbeat / border-health coupling".

**Widget, headless, border-health state-machine self-test (v2 wrap-up Pass C):**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-border-health
```

Feeds one `BorderHealthState` instance a scripted sequence of poll ticks
across 2 synthetic sources — again no window/Dispatcher — verifying: the
`Healthy`→`Degraded`→`Blackout`→`Degraded`→`Healthy` transitions as sources
fail/recover; debounce (a source isn't declared down until
`border_health_debounce_failures` CONSECUTIVE failures — an in-between poll
reports `TimingOut`, not yet `CommittedDown`); immediate recovery (a single
success clears `CommittedDown` right away, no debounce on the way back up);
a disabled source is never counted as down even while "failing"; and
`border_health_enabled: false` forces `Healthy`/`AnyHealthySource: true`
regardless of actual source health (the master opt-out). Prints each step's
result JSON plus a per-step `pass` and an overall `allPass`. Verifies
[`lamp-semantics.en.md`](lamp-semantics.en.md) "Widget border health".

**Widget, headless, state-aware staleness self-test (v2 wrap-up Pass B):**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-staleness
```

Writes real session files into a scratch directory (never touching the real
`%USERPROFILE%\.beacon\sessions` -- `SessionStore.Load` takes an explicit
directory argument), then runs the exact same `SessionStore.Load`/
`LampReducer.Reduce` path the live widget uses, verifying: under the default
config (`stale_minutes=15`, `drop_minutes=20`, `working_max_minutes=720`), a
`working` record 300 minutes old is neither dropped nor excluded from the
green lamp (the direct counter-proof of the bug this fixes); a `working`
record 800 minutes old (past `working_max_minutes`) IS dropped;
`waiting`/`bg_done` records at 10/25 minutes behave "still counted"/"dropped
per `drop_minutes`" respectively -- unaffected by the working-only exemption;
and with `working_max_minutes=0` (never), a `working` record ~69 days old is
still never dropped. Prints each scenario's result JSON plus an overall
`pass`. Verifies [`lamp-semantics.en.md`](lamp-semantics.en.md) "State-aware
staleness".

**Widget, headless, attention-queue self-test:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-queue
```

Verifies the queue's grouping, order and jump conditions, and how `alive`
affects expiry. Four more commands help with checking:

| Command | Does |
|---|---|
| `--render-queue <sessions-dir> <out.png>` | draws the queue for a sessions directory to a PNG |
| `--render-menu <out.png>` | draws the settings menu to a PNG |
| `--render-tip <sessions-dir> <out.png>` | draws the hover tip to a PNG |
| `--focus-pane <distro> <session> <pane>` | focuses a zellij pane, raising no window |

Append `zh` to a `--render-*` command for Chinese, and `guide` to `--render-queue`
to unfold the lamp guide.

**Widget, headless, widget-size (`scale`) self-test:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-scale
```

Verifies the floating widget's size-multiplier logic without a
window/Dispatcher: `BeaconConfig.NormalizeScale` clamping (0 and 0.5 → 1.0,
11 → 10.0, NaN/±Infinity → 1.0, the in-range 1/2/5/10 passed through), that
the Size submenu's preset list is exactly `{1, 2, 5, 10}`
(`MainWindow.ScalePresets`), and the scaled-window math
(`MainWindow.ScaledWindowSize`: the 82x30 DIP base housing → 164x60 at 2x,
820x300 at 10x, and bounded 82x30 / 820x300 for out-of-range input). Prints
each case's result JSON plus an overall `allPass`; failures print
`FAIL <label>` to stderr and exit non-zero. Pure math on finite doubles, so
— like `--selftest-install` below — it's meaningful on a non-Windows
build/dev machine too. Verifies
[`lamp-semantics.en.md`](lamp-semantics.en.md) "Widget size (scale)".

**Widget, headless, `--install`/`--uninstall` path-logic self-test:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe" --selftest-install
```

Verifies only the pure path/string-level logic (`--no-autostart`/
`--no-launch`/`--purge` flag parsing, the "is the currently-running exe's
path already the installed path" idempotency check, and that every planned
install path lands under its expected parent directory) — **writes no
files, creates no shortcuts, makes no COM calls** — so unlike the other
`--selftest*` flags
above (which need a real Windows host to be meaningful), this one is
meaningful to run even on a non-Windows build/dev machine. Verifies the path
plan described in "Widget self-install" above, not the actual file-copy/
shortcut-creation behavior itself (that part can only be confirmed by
manually running `--install`/`--uninstall` for real, on Windows).

**Widget, GUI:**

```powershell
& ".\windows\beacon-widget\publish\beacon-widget.exe"
```

(Or `.\windows\beacon-widget\bin\Release\net8.0-windows\beacon-widget.exe`
if you built via the local `dotnet build` fallback instead of
`build-widget.sh` — see "Widget side" above.)

**Hook, dry run (no Windows interop needed to check the logic):**

```bash
echo '{"hook_event_name":"UserPromptSubmit","session_id":"abc123def456","cwd":"/home/dev/projects/myrepo","agent_type":"nikita","prompt":"build the beacon traffic light widget"}' \
  | BEACON_TOAST=off bash adapters/claude/hook.sh
```

This writes/updates `<profile>\.beacon\sessions\abc123def456.json` (state
`working`) without ever firing a toast (`BEACON_TOAST=off` overrides
whatever's in config for this one test run). Follow up with:

- A `Notification` payload with `"notification_type":"permission_prompt"` (`state`
  → `waiting`, `reason` → `permission`). An `idle_prompt` leaves `bg_done`, `idle`
  and a `waiting` that has a `reason` unchanged.
- A `Stop` payload with `"last_assistant_message"` (`state` → `waiting` /
  `phase_done`; `msg` populated). A last line of `⏳ …` gives `working` /
  `pending`, one ending in `🦀` gives `idle`, and a `"background_tasks"` list with
  a `running` entry gives `working` / `background`.
- During a turn, a `SubagentStart` with an `"agent_id"`, then a `Stop`, then a
  `SubagentStop` with the same `agent_id` (`state` is `working`, `working`,
  `bg_done`). A `SubagentStop` with no `SubagentStart` before it changes nothing.
- A `PreToolUse` (or `PostToolUse`) payload -- the v2 wrap-up Pass B
  keep-alive, e.g.:
  ```bash
  echo '{"hook_event_name":"PreToolUse","session_id":"abc123def456"}' \
    | BEACON_TOAST=off bash adapters/claude/hook.sh
  ```
  re-stamps `abc123def456.json`'s `ts`, but leaves `state`/`who`/`task`/`msg`
  completely unchanged -- compare `ts` before/after to verify.
- A `SessionEnd` payload -- the closed-session zombie fix, e.g.:
  ```bash
  echo '{"hook_event_name":"SessionEnd","session_id":"abc123def456"}' \
    | BEACON_TOAST=off bash adapters/claude/hook.sh
  ```
  deletes `abc123def456.json` outright (and its bookkeeping file under
  `${TMPDIR:-/tmp}/claude-beacon/agents/`) -- confirm the sid file is gone
  afterward. See `tests/run.sh` (`bash tests/run.sh`) for an automated
  version of this whole sequence, run against an isolated sandbox directory.

...to see the read-merge-write preserve `task` across all events, and the
full transition table in [`lamp-semantics.en.md`](lamp-semantics.en.md)
play out. With `BEACON_DEBUG=1` set, `${TMPDIR:-/tmp}/claude-beacon/debug.log`
logs every raw payload the hook received (off by default). Check `${TMPDIR:-/tmp}/claude-beacon/ps.log`
for toast subprocess output when a toast *does* fire.

**Native-Windows hook, dry run** (same idea, no WSL involved):

```powershell
'{"hook_event_name":"UserPromptSubmit","session_id":"abc123def456","cwd":"C:\repos\helm","agent_type":"nikita","prompt":"build the beacon traffic light widget"}' |
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File adapters\claude\hook.ps1
```

(Run with `$env:BEACON_TOAST = "off"` set first to suppress toasts for a test
run.) Writes/updates `%USERPROFILE%\.beacon\sessions\abc123def456.json`.
Follow up with `Notification`/`Stop`/`SubagentStart`/`SubagentStop` payloads
(same shapes as the bash example above). `hook.ps1` follows earlier rules, so some
results differ; see [`event-schema.en.md`](event-schema.en.md) "Hook variant
parity". Check
`%TEMP%\claude-beacon\debug.log` for the raw per-payload log.

**Installer dry runs (without touching your real settings.json):** both
`adapters/claude/install.sh`/`uninstall.sh` (including `--dev`) and
`windows/install-hook.ps1`/`windows/uninstall.ps1` honor a
`CLAUDE_SETTINGS_FILE` (bash) / `$env:CLAUDE_SETTINGS_FILE` (PowerShell)
override, so you can point them at a scratch JSON file instead of your live
`~/.claude/settings.json` to see the
merge/idempotent/warn/remove behavior safely.

## Repo layout

```
beacon/
├── README.md / README.en.md     project overview + doc index
├── beacon.config.example.json   fully commented JSONC template for %USERPROFILE%\.beacon\config.json -- every key, at its default, generated from the same source as BeaconConfig.ConfigTemplateJson (see docs/config.md)
├── .gitignore
├── build-widget.sh              one-command Docker build -> windows/beacon-widget/publish/beacon-widget.exe
├── docs/
│   ├── lamp-semantics.md / .en.md   canonical spec: the 3 lamps, per-session state machine, widget rendering/effects, worked examples
│   ├── attention-queue.md / .en.md  attention queue and jump: groups, supported environments, troubleshooting
│   ├── config.md / .en.md           config key reference (incl. v2 Phase 1's sources key)
│   ├── install.md / .en.md          this doc: topologies, prerequisites, install/uninstall, widget build, manual testing, repo layout
│   ├── event-schema.md / .en.md     canonical per-session JSON contract + the hook events that populate it (incl. v2 Phase 1's source/host fields)
│   ├── architecture-v2.md / .en.md  v2 architecture (Phase 1, Phase 2 implemented, see below)
│   ├── serve.md / .en.md            v2 Phase 1 (implemented): beacon-serve read-only HTTP service reference
│   └── deploy-runbook.md / .en.md   AI-agent deploy-from-scratch + self-verify runbook (2026-07 wrap-up)
├── adapters/                      2026-07 wrap-up: the producer stack layered by tool -- the ONLY tool-aware part (see docs/architecture-v2.en.md "The adapters/ layering")
│   ├── _lib/                     shared, tool-agnostic core
│   │   ├── beacon-adapter.sh    bash shared library (win-profile resolution, sessions_dir/config_path resolution, calling the shared engine, firing toasts)
│   │   ├── beacon-adapter.ps1   PowerShell shared library (function Invoke-BeaconAdapterEvent)
│   │   ├── beacon_adapter_engine.py   the state-machine engine -- sid-file atomic read-merge-write, the working/waiting/bg_done/idle state machine; only understands the normalized envelope, knows nothing about any specific tool
│   │   ├── beacon_host.py       host plumbing for the Python producers: logs, Windows profile lookup, sessions dir, toast
│   │   └── focus-pane.sh           focuses a given zellij pane, called by the widget to jump
│   ├── claude/                   the Claude Code adapter
│   │   ├── hook.sh              WSL side -- the file settings.json binds; starts hook.py
│   │   ├── hook.py              one process per event: payload -> translate.py -> the engine -> sid file (+ toast)
│   │   ├── translate.py         Claude Code's 8 events -> the envelope, the ONLY place Claude-specific quirks live (the `<task-notification>` ignore rule, etc.); also loaded by beacon-serve's ingest
│   │   ├── hook.ps1             native-Windows side -- same 8 events, earlier rules (see docs/event-schema.md)
│   │   ├── install.sh           WSL-side settings.json binding (production mode driven by install-adapter.sh; --dev binds straight to the repo path, NOT auto-run)
│   │   ├── uninstall.sh         reverses it
│   │   └── README.md            Claude's event->op mapping + quirks
│   └── TEMPLATE.md               guide + minimal skeleton for writing a new tool's adapter
├── serve/                         v2 Phase 1 (implemented, see docs/serve.en.md)
│   ├── beacon_serve.py           HTTP service: exposes one producer host's local sessions dir read-only (GET /sessions, bearer-token auth) and takes this host's own events on a local-only listener (POST /event/claude); Python 3 stdlib only
│   └── run-beacon-serve.sh       thin launcher script
├── install/                       2026-07 wrap-up: serve and adapters install separately (see "Producer install" above) -- copies the producer stack out of the repo into a stable $BEACON_HOME install dir, instead of binding/running the repo path directly
│   ├── install-serve.sh          installs beacon-serve only (tool-agnostic, once per host): copies runtime files into $BEACON_HOME/bin/, generates a token, writes the systemd user unit; go-live steps only printed, never auto-run
│   ├── install-adapter.sh <tool> generic per-tool dispatcher: copies adapters/_lib/* + adapters/<tool>/hook.* into $BEACON_HOME/bin/adapters/, then runs adapters/<tool>/install.sh for the tool-specific binding
│   ├── install-producer.sh       thin wrapper = install-serve.sh + install-adapter.sh claude (the common single-box WSL case)
│   ├── uninstall-serve.sh        reverses install-serve.sh: stops+removes the systemd unit, removes beacon-serve's runtime copy; leaves sessions/ and token by default, --purge removes those too
│   ├── uninstall-adapter.sh <tool>  reverses install-adapter.sh <tool>: runs adapters/<tool>/uninstall.sh to unbind, then removes that runtime copy (leaves the shared adapters/_lib/ in place)
│   └── uninstall-producer.sh     thin wrapper = uninstall-adapter.sh claude + uninstall-serve.sh
├── tests/                         adapter regression test harness (bash + python3, Linux/WSL only) -- drives the REAL adapters/claude/hook.sh with synthetic payloads into an isolated sandbox (mktemp sessions dir + mktemp TMPDIR, never the real ~/.beacon/sessions), asserts the resulting sid-file JSON; run: `bash tests/run.sh`
│   ├── run.sh                    entry point -- PASS/FAIL summary, non-zero exit on any failure
│   └── assert_sid.py             helper: reads one sid-file JSON record and asserts key=val expectations
└── windows/
    ├── beacon-widget/             the widget: compiled C# WPF app (source, not binaries)
    │   ├── beacon-widget.csproj  ApplicationIcon + embedded beacon.ico resource + ApplicationManifest
    │   ├── app.manifest           Per-Monitor-V2 DPI awareness declaration (see docs/lamp-semantics.md "High-DPI")
    │   ├── beacon.ico             app icon -- exe/taskbar/Alt-Tab/title bar (see "Widget side" above)
    │   ├── Dockerfile              containerized self-contained single-file win-x64 publish (see "Widget side" above)
    │   ├── .dockerignore
    │   ├── Program.cs             entry point, single-instance mutex, --selftest* headless modes (incl. the v2-polish --selftest-effects/--selftest-install, the v2 wrap-up Pass B --selftest-staleness, the v2 wrap-up Pass C --selftest-border-health, and --selftest-scale for the widget-size multiplier), --install/--uninstall widget self-install incl. the Pass C stop-running-instance retry (see "Widget self-install" above)
    │   ├── MainWindow.cs          the 3-lamp WPF window, polling/blink timers, debounce wiring, settings menu, mode/working-effect/background-opacity/border/off-style application, window-position persistence, the actual rendering of the v2-polish lamp effects (green-pulse/entry-pulse/red-escalation/idle-heartbeat), and (v2 wrap-up Pass C) the border-health treatment pulse + Sources submenu health glyphs
    │   ├── TrayIcon.cs             system-tray surface: combined (one mini 3-lamp icon) or separate (3 independent full-size single-lamp icons) per tray_style -- raw Shell_NotifyIcon P/Invoke, not System.Windows.Forms; shares the settings menu, opens it at the DPI-corrected cursor position on any of its icon(s); dark housing backing + bezel ring behind the lamp(s) so an off lamp reads against any taskbar color; v2 polish adds a redEscalated parameter (red-escalation's brighter "lit" color)
    │   ├── LampReducer.cs         pure reduce: sessions + now + config -> 3 lamp states + label (keys on working/waiting/bg_done; v2 Phase 1 adds tagHostSource, prefixing the label with [host/source] for the multi-source case; v2 wrap-up Pass B's "active" decision is now state-aware -- a working session no longer uses stale_minutes, see Staleness.cs)
    │   ├── LampEffectsState.cs    v2 polish (implemented): cross-poll lamp-effect tracking (green-pulse's ts-delta, red-escalation's first-seen-red clock) -- LampReducer itself is a stateless single-pass reduce and deliberately doesn't cover this, this class carries it instead; headlessly unit-testable without a window/Dispatcher (see --selftest-effects); v2 wrap-up Pass C adds the anyHealthySource gate to ShouldShowIdleHeartbeat (the idle-heartbeat/border-health coupling fix)
    │   ├── BorderHealthState.cs   v2 wrap-up Pass C (implemented): the housing border's aggregate reachability channel, orthogonal to the 3 lamps -- per-source (or, in local-dir mode, the single implicit local source) debounced health tracking, reduced to Healthy/Degraded/Blackout; feeds both MainWindow.ApplyBorderHealth (the border pulse) and the idle-heartbeat gate; headlessly unit-testable (see --selftest-border-health)
    │   ├── SessionStore.cs        reads/parses session files, drop_minutes cleanup (state-aware since v2 wrap-up Pass B -- a working session uses working_max_minutes instead, see Staleness.cs); v2 Phase 1 adds FilterFresh() (same freshness filter, no deletion, reused by the HTTP sources path); v2 wrap-up Pass C adds an `out bool ok` overload of Load() (the local-dir mode's border-health signal)
    │   ├── Staleness.cs           v2 wrap-up Pass B addition: the sole cutoff decision for "working" sessions (working_max_minutes, not stale_minutes/drop_minutes), shared by SessionStore.Load/FilterFresh and LampReducer.Reduce so all three can never disagree (see docs/lamp-semantics.md "State-aware staleness")
    │   ├── AttentionQueue.cs      session list -> queue rows (groups, order, text; pure, see --selftest-queue)
    │   ├── QueueWindow.cs         the queue window (see docs/attention-queue.md)
    │   ├── PaneJumper.cs          raises the terminal and focuses the zellij pane when a row is clicked
    │   ├── MenuTheme.cs           dark, rounded style of the right-click menu
    │   ├── StripTip.cs            the strip's hover tip
    │   ├── LampGuide.cs           the lamp guide at the foot of the queue window
    │   ├── Loc.cs                 Chinese UI text and language selection
    │   ├── HttpSourcePoller.cs    v2 Phase 1 (implemented): polls the config's sources list (GET {url}/sessions, bearer token), merges by host+sid; per-source degrade -- see docs/architecture-v2.md
    │   ├── BeaconConfig.cs        config.json loader (comment/trailing-comma tolerant) with defaults + mode/working_effect/background_opacity/border/off_style/window position/sources (v2 Phase 1)/green-pulse/entry-pulse/red-escalate-minutes/idle-heartbeat (v2 polish) + ConfigTemplateJson (the one canonical copy of the commented template, also shipped as beacon.config.example.json) + EnsureConfigFileExists() (first-run template write) + SaveMode()/SaveWindowPosition() writers + Darken() (off_style="tinted" color math) + Brighten() (red_escalate_minutes color math, v2 polish)
    │   ├── SessionRecord.cs       the per-session JSON shape (see docs/event-schema.md "The contract"; v2 Phase 1 adds source/host fields + ApplyDefaults() back-filling)
    │   ├── Debouncer.cs           generic minimum-hold helper
    │   ├── VirtualDesktopPin.cs   best-effort pin-to-all-virtual-desktops (undocumented COM, fully isolated -- never blocks/crashes the widget; see docs/lamp-semantics.md "Pin to all virtual desktops")
    │   └── publish/                build output (git-ignored) -- beacon-widget.exe lands here
    ├── install.ps1                widget login-startup shortcut creator, points at the built exe (NOT auto-run)
    ├── install-hook.ps1           merges Beacon into Windows settings.json, native topology (NOT auto-run)
    └── uninstall.ps1              removes Beacon's Windows settings.json entries + startup shortcut (NOT auto-run)
```

## Build/install design decisions

- **Naming scheme: the role lives in the directory path, not a filename
  prefix.** Before the 2026-07 wrap-up, the role was baked into the
  filename itself (`beacon-hook.sh`); now the `adapters/<tool>/` layer
  carries the role, so the filename only needs to say which platform this
  particular implementation is — `hook.sh` (bash/WSL), `hook.ps1`
  (PowerShell). The widget stays its own separate subtree
  (`windows/beacon-widget/` building `beacon-widget.exe`), sharing no
  namespace with any adapter — the natural filesystem consequence of "the
  adapter is the only tool-aware part."
- **Hook-wiring is documented-manual-first, with an optional installer.**
  The primary path in "Install" above is pasting the hook JSON block directly
  into `settings.json` yourself; the merge-installer scripts
  (`adapters/claude/install.sh --dev`, `windows/install-hook.ps1`, or
  `install/install-adapter.sh` for a production install) are kept as a
  secondary, optional one-command alternative. Rationale: keep the setup
  transparent and simple — you (or an AI you're directing) can see and edit
  exactly what's being added to your own `settings.json`, rather than
  trusting a script to do it invisibly.
- **The widget is a compiled C# WPF app.** `[STAThread]` on `Main` fixes the
  COM apartment state unconditionally regardless of how it's launched; a
  native `.exe` runs cleanly off a UNC path; and a named OS mutex
  (`Global\BeaconWidgetSingleInstance`) gives a real single-instance guard.
  This is a one-time Docker (or local `dotnet build`) step (see "Widget
  side" above) in exchange for "launches cleanly and stays up as exactly one
  process."
- **Containerized, self-contained build — zero local .NET dependency.** The
  widget builds via `mcr.microsoft.com/dotnet/sdk:8.0` in a container
  (`windows/beacon-widget/Dockerfile` + `build-widget.sh`), publishing
  self-contained `win-x64` with `EnableWindowsTargeting=true` (the flag
  that lets the Linux SDK image cross-compile a `net8.0-windows` WPF
  project) and `PublishSingleFile=true` (one exe to double-click instead of
  a self-contained folder's ~190 files). Net effect: no .NET SDK needed on
  the build machine, no .NET Desktop Runtime needed on the machine that
  runs the exe — only Docker to build, and nothing at all to run. Local
  `dotnet build` remains a documented fallback (framework-dependent — needs
  the SDK to build and the Desktop Runtime to run).
- **Per-Monitor-V2 DPI awareness (`app.manifest`).** Without an explicit
  manifest, a WPF app on .NET falls back to system-DPI-aware behavior, which
  Windows bitmap-stretches to the monitor's actual scale rather than letting
  WPF render natively at it — the visible symptom is a soft/blurry render,
  and rounding in that stretch is what can misalign closely-spaced elements
  like the lamp row at non-100% scale factors. `app.manifest` declares
  `PerMonitorV2` explicitly (wired via `ApplicationManifest` in the csproj),
  so the widget always renders crisply and lays out correctly regardless of
  display scale.
