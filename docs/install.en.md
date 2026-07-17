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
| **WSL** | WSL (Linux) | `hook/beacon-hook.sh` (bash) | WSL's `~/.claude/settings.json` | `/mnt/c/Users/<user>/.beacon/sessions/` |
| **Native Windows** | Windows directly, no WSL | `hook/beacon-hook.ps1` (PowerShell) | Windows' `%USERPROFILE%\.claude\settings.json` | local `%USERPROFILE%\.beacon\sessions\` |

Both hook variants share the exact same per-session JSON contract, the same
5-event state machine (`UserPromptSubmit` / `Notification` / `Stop` /
`SubagentStart` / `SubagentStop`), and the same `who`/`task` logic and toast
gating (see [`event-schema.en.md`](event-schema.en.md)) — they're two
implementations of one behavior, not two different features. The widget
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
- **WSL topology only**: `python3` reachable in WSL (used by `hook/beacon-hook.sh`
  and `hook/install.sh`/`hook/uninstall.sh` for JSON handling), and
  `cmd.exe`/`powershell.exe` reachable from WSL (standard WSL↔Windows
  interop, on by default).
- **Native-Windows topology only**: nothing beyond the Windows-side
  prerequisites above — `hook/beacon-hook.ps1` and
  `windows/install-hook.ps1` are pure PowerShell, no external interpreter.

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
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/hook/beacon-hook.sh" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/hook/beacon-hook.sh" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "/path/to/beacon/hook/beacon-hook.sh" } ] }
    ]
  }
}
```

(Use the absolute path to `hook/beacon-hook.sh` wherever you've cloned this
repo.) Restart/reload your Claude Code session(s) to pick up the binding.

If you already have another hook that fires notifications/toasts bound on
any of these three events, remove that command entry once you've confirmed
Beacon is working — otherwise you'll get one toast from each.

**…or use the installer (optional):**

```bash
# review it first if you like, then:
bash /path/to/beacon/hook/install.sh
```

This creates `~/.claude` (and an empty `settings.json`) if missing, backs up
any existing `~/.claude/settings.json` (timestamped `.beacon-backup-<ts>`
copy next to it), then **merges** a new hook-group binding this repo's
`hook/beacon-hook.sh` (absolute path) onto the same three events, the same
way the manual paste-in does. It does **not** clobber the event: any other
hook already bound there is left completely intact, as is every other
`settings.json` key. It is idempotent — re-running it detects Beacon's own
binding by its script path and skips it, never stacking duplicate entries.
If an existing non-Beacon binding is detected on any of those three events,
it prints a warning and does **not** touch it.

**Uninstall (WSL host, if you used the installer):**

```bash
bash /path/to/beacon/hook/uninstall.sh
```

Backs up `settings.json` first, then removes *only* Beacon's command entries
from those three events (everything else — any other hooks, other
keys — is left untouched), and, as a courtesy, best-effort removes the
Windows login-startup shortcut too (via `powershell.exe` interop — never
fails the script if interop isn't reachable). Reversible: re-run
`hook/install.sh` (and `windows/install.ps1`) to reinstate. (If you set the
hook up manually, just remove the block yourself.)

**Widget side (Windows)** — same as Path B's widget step, below.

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
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\hook\\beacon-hook.ps1\"" } ] }
    ],
    "Notification": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\hook\\beacon-hook.ps1\"" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"C:\\path\\to\\beacon\\hook\\beacon-hook.ps1\"" } ] }
    ]
  }
}
```

(Adjust the path to wherever you've cloned this repo.) Restart/reload your
Claude Code session(s) to pick up the binding. As with Path A, remove any
old notification/toast-firing hook binding on these three events once Beacon
is confirmed working, to avoid double toasts.

**…or use the installer (optional):**

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\path\to\beacon\windows\install-hook.ps1"
```

Same merge/backup/idempotent guarantees as `hook/install.sh` above, but
targets Windows' own `%USERPROFILE%\.claude\settings.json` and binds
`hook/beacon-hook.ps1` (via the same
`powershell.exe -NoProfile -ExecutionPolicy Bypass -File "...\beacon-hook.ps1"`
command shown above) instead. Same existing-binding-detection warning, same
"never touches any other key" guarantee.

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

To have it launch automatically at login instead:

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
  | BEACON_TOAST=off bash hook/beacon-hook.sh
```

This writes/updates `<profile>\.beacon\sessions\abc123def456.json` (state
`working`) without ever firing a toast (`BEACON_TOAST=off` overrides
whatever's in config for this one test run). Follow up with:

- A `Notification` payload (`state` → `waiting` if the session's `main_turn`
  is still `working` — a genuine mid-turn input/permission request, always
  red regardless of whether a subagent is active; otherwise, once
  `main_turn` has `ended`, `state` → `waiting` unless a subagent is still
  active, in which case `state` stays `working` — or unless the session is
  already `bg_done`, in which case `state` is left completely unchanged, so
  a background-completion signal survives an idle notification).
- A `Stop` payload with a `"last_assistant_message"` field (`state` →
  `waiting` if no subagent is active, else stays `working`; `msg`
  populated).
- A `SubagentStart` payload with an `"agent_id"` field (`state` →
  `working`), then a matching `SubagentStop` payload with the same
  `agent_id` (`state` → `bg_done` if the main turn already ended and that
  was the last active subagent, else `working`).

...to see the read-merge-write preserve `task` across all events, and the
full transition table in [`lamp-semantics.en.md`](lamp-semantics.en.md)
play out. Check `${TMPDIR:-/tmp}/claude-beacon/debug.log` for a raw log of
every payload the hook received, and `${TMPDIR:-/tmp}/claude-beacon/ps.log`
for toast subprocess output when a toast *does* fire.

**Native-Windows hook, dry run** (same idea, no WSL involved):

```powershell
'{"hook_event_name":"UserPromptSubmit","session_id":"abc123def456","cwd":"C:\repos\helm","agent_type":"nikita","prompt":"build the beacon traffic light widget"}' |
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File hook\beacon-hook.ps1
```

(Run with `$env:BEACON_TOAST = "off"` set first to suppress toasts for a test
run.) Writes/updates `%USERPROFILE%\.beacon\sessions\abc123def456.json`.
Follow up with `Notification`/`Stop`/`SubagentStart`/`SubagentStop` payloads
(same shapes as the bash example above) to see the identical
`working`/`waiting`/`bg_done` transition table play out. Check
`%TEMP%\claude-beacon\debug.log` for the raw per-payload log.

**Installer dry runs (without touching your real settings.json):** both
`hook/install.sh`/`hook/uninstall.sh` and `windows/install-hook.ps1`/
`windows/uninstall.ps1` honor a `CLAUDE_SETTINGS_FILE` (bash) /
`$env:CLAUDE_SETTINGS_FILE` (PowerShell) override, so you can point them at a
scratch JSON file instead of your live `~/.claude/settings.json` to see the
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
│   ├── config.md / .en.md           config key reference
│   ├── install.md / .en.md          this doc: topologies, prerequisites, install/uninstall, widget build, manual testing, repo layout
│   └── event-schema.md / .en.md     canonical per-session JSON contract + the hook events that populate it
├── hook/
│   ├── beacon-hook.sh            the WSL hook
│   ├── beacon-hook.ps1           the native-Windows hook -- full parity with beacon-hook.sh
│   ├── install.sh                merges Beacon into WSL settings.json (NOT auto-run)
│   └── uninstall.sh              removes Beacon from WSL settings.json + courtesy shortcut cleanup (NOT auto-run)
└── windows/
    ├── beacon-widget/             the widget: compiled C# WPF app (source, not binaries)
    │   ├── beacon-widget.csproj  ApplicationIcon + embedded beacon.ico resource + ApplicationManifest
    │   ├── app.manifest           Per-Monitor-V2 DPI awareness declaration (see docs/lamp-semantics.md "High-DPI")
    │   ├── beacon.ico             app icon -- exe/taskbar/Alt-Tab/title bar (see "Widget side" above)
    │   ├── Dockerfile              containerized self-contained single-file win-x64 publish (see "Widget side" above)
    │   ├── .dockerignore
    │   ├── Program.cs             entry point, single-instance mutex, --selftest headless mode
    │   ├── MainWindow.cs          the 3-lamp WPF window, polling/blink timers, debounce wiring, settings menu, mode/working-effect/background-opacity/border/off-style application, window-position persistence
    │   ├── TrayIcon.cs             system-tray surface: combined (one mini 3-lamp icon) or separate (3 independent full-size single-lamp icons) per tray_style -- raw Shell_NotifyIcon P/Invoke, not System.Windows.Forms; shares the settings menu, opens it at the DPI-corrected cursor position on any of its icon(s); dark housing backing + bezel ring behind the lamp(s) so an off lamp reads against any taskbar color
    │   ├── LampReducer.cs         pure reduce: sessions + now + config -> 3 lamp states + label (keys on working/waiting/bg_done)
    │   ├── SessionStore.cs        reads/parses session files, drop_minutes cleanup
    │   ├── BeaconConfig.cs        config.json loader (comment/trailing-comma tolerant) with defaults + mode/working_effect/background_opacity/border/off_style/window position + ConfigTemplateJson (the one canonical copy of the commented template, also shipped as beacon.config.example.json) + EnsureConfigFileExists() (first-run template write) + SaveMode()/SaveWindowPosition() writers + Darken() (off_style="tinted" color math)
    │   ├── SessionRecord.cs       the per-session JSON shape (see docs/event-schema.md "The contract")
    │   ├── Debouncer.cs           generic minimum-hold helper
    │   ├── VirtualDesktopPin.cs   best-effort pin-to-all-virtual-desktops (undocumented COM, fully isolated -- never blocks/crashes the widget; see docs/lamp-semantics.md "Pin to all virtual desktops")
    │   └── publish/                build output (git-ignored) -- beacon-widget.exe lands here
    ├── install.ps1                widget login-startup shortcut creator, points at the built exe (NOT auto-run)
    ├── install-hook.ps1           merges Beacon into Windows settings.json, native topology (NOT auto-run)
    └── uninstall.ps1              removes Beacon's Windows settings.json entries + startup shortcut (NOT auto-run)
```

## Build/install design decisions

- **Naming scheme: `beacon-<role>.<ext>`.** The stem identifies the role
  (`hook` or `widget`), the extension identifies the platform (`.sh` for
  bash/WSL, `.ps1` for PowerShell, `.exe` for the compiled widget). Hence
  `hook/beacon-hook.sh`, `hook/beacon-hook.ps1`, and
  `windows/beacon-widget/` building `beacon-widget.exe` — one consistent
  stem across every variant.
- **Hook-wiring is documented-manual-first, with an optional installer.**
  The primary path in "Install" above is pasting the hook JSON block directly
  into `settings.json` yourself; the merge-installer scripts (`hook/install.sh`,
  `windows/install-hook.ps1`) are kept as a secondary, optional one-command
  alternative. Rationale: keep the setup transparent and simple — you (or an
  AI you're directing) can see and edit exactly what's being added to your
  own `settings.json`, rather than trusting a script to do it invisibly.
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
</content>
