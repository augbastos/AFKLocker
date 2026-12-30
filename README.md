<div align="center">

<img src="assets/afklocker-128.png" alt="" width="96" height="96">

# AFKLocker

**Lock your PC. Close the lid. Keep it running.**

A small Windows utility that keeps your laptop working while you are away.

[![CI](https://github.com/augbastos/AFKLocker/actions/workflows/ci.yml/badge.svg)](https://github.com/augbastos/AFKLocker/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Release](https://img.shields.io/github/v/release/augbastos/AFKLocker)](https://github.com/augbastos/AFKLocker/releases/latest)

**[Download](https://github.com/augbastos/AFKLocker/releases/latest)** ·
[How it works](docs/architecture.md) ·
[Security](SECURITY.md) ·
[Changelog](CHANGELOG.md)

<img src="assets/flow.svg" alt="Double-click AFKLocker, Windows locks, close the lid, everything keeps running" width="880">

</div>

---

## Status

The app is for Windows; Linux and macOS have a [preview companion](#linux-and-macos-preview). Builds are not code-signed (see the SmartScreen note below).

## Quick start

1. Download the installer (or the portable zip) from
   [Releases](https://github.com/augbastos/AFKLocker/releases/latest).
2. When you step away, double-click **AFKLocker** on your desktop. The PC locks and the screens go
   dark.
3. Close the lid if you like. Builds, downloads and agents keep running (closed-lid behaviour
   depends on your firmware and power policy; see [Limitations](#limitations)).
4. When you are back, touch the keyboard or mouse and sign in as usual.

> **SmartScreen warns on first run** because the binaries are not code-signed. Choose
> **More info → Run anyway**, or verify the download first with
> `gh attestation verify AFKLocker-<version>-setup.exe --repo augbastos/AFKLocker` or the
> release's `SHA256SUMS.txt`. See [docs/signing.md](docs/signing.md).

## While you are away

- **The screens stay off**, including an external monitor that Windows wakes when the lid closes.
- **Opening the lid** turns the screens on without unlocking anything. Closing it again turns them
  off.
- **The PC stays awake** with the lid closed. In Automatic mode on battery, only if you tick that
  in Setup; otherwise it locks and then sleeps.
- **Keyboard lighting turns off**, if you switch that on in Setup and your PC supports it.
- **Keyboard or mouse input** ends the session and puts everything back.
- **A screen that lights up again** (an external monitor waking, a monitor reconnecting, the PC
  resuming) is turned off again. Repeated relights get a few short bursts, then one request a
  minute, never a tight loop.
- **Low battery** (the level your power plan calls low) gives the lid and sleep behaviour back to
  Windows. The PC stays locked. If mains power returns while AFK is still active, AFKLocker holds
  them again. In Automatic mode the settings you applied in Setup stay as they are.
- **A lock Windows never confirms** is not treated as a lock: after 30 seconds standard AFK ends
  (a double-clicked session tells you; the background helper cannot), and protected AFK shows
  **I'm back** and tries to lock again after 5 idle minutes.

### Protected AFK *(opt-in, Setup)*

For long absences where you may unlock the PC from a distance:

- Input, opening the lid and unlocking **do not end** AFK.
- After an unlock, a small **I'm back** window appears on the desktop. Pressing it ends protected
  AFK; closing it only minimizes it. Nothing else does, except AFKSwitch if you turn that on (below).
- The window also sums up the absence so far: how long it was, whether the screens lit up while the PC
  was locked, whether it slept, and any time on battery. It is based on what Windows reports, leaves
  out what it cannot know, and is not saved anywhere.
- After an unlock the PC stays unlocked until you lock it (Win+L) or close the lid. AFKLocker never
  locks it just because nobody is using it.
- If that window cannot be shown, protected AFK ends on the unlock instead, as in standard mode.

The lock is Windows' own: protected AFK never signs in for you. A dark screen is not protection; only
the lock is.

### Cover for remote use *(opt-in, Setup)*

For protected AFK, when you unlock the PC with a remote access tool. It works the same way with any
tool, because it looks at Windows, not at the tool:

- After an unlock, every screen of the PC stays black. The cover is left out of screen captures, so
  the remote picture stays normal.
- The first mouse or keyboard input decides. From the PC's own devices: someone is there, and the
  cover goes away until the next lock. From a program, as remote tools do: the cover stays, even after
  the connection drops, and the first touch on the PC's own mouse or keyboard **locks Windows**.
- The **I'm back** window stays above the cover. If you are at the PC and the screens are black, press
  any key first.
- AFKLocker only learns whether a device or a program made the input. It never reads which key, button
  or position, and it stops listening once someone is at the PC, on a lock and on your return.

Know its limits:

- It hides the desktop; it does not lock it. Windows' own Start menu, notifications and security
  prompts can still show on top.
- Windows may not say that a precision touchpad is a device. Touching only the touchpad then counts as
  remote use, and the next key locks Windows: sign in and press a key first.
- A program that types or moves the mouse by itself counts as remote use. A remote tool that installs
  its own virtual keyboard or mouse counts as someone at the PC. While a program running as
  administrator is in front, Windows may not tell AFKLocker about input at all.
- The black cover needs Windows 10 version 2004 or newer. Without it, only the lock on touch works;
  Setup and Diagnostics say so.
- So far it is tested with simulated input and hidden windows, not with a real remote session.

### AFKSwitch presence *(opt-in, Setup)*

If you also use [AFKSwitch](https://github.com/augbastos/afkswitch), AFKLocker can mark you away
there once Windows confirms the lock, and mark you back when you press **I'm back**, even if you had
marked yourself away before locking. It also works the other way: with the PC unlocked, marking
yourself back in AFKSwitch counts as **I'm back**. A change made while the PC is locked does not.
AFKLocker only uses AFKSwitch's local state file; it does nothing if AFKSwitch is not installed, and
it leaves any change you made yourself in the meantime alone. Presence never locks or unlocks the
PC, but any program running as you can write that file, so on an unlocked PC it can also end
protected AFK.

## Linux and macOS (preview)

A small Python companion lives in [`portable/`](portable/README.md): `lock` asks the system to lock,
checks that it really is locked, and only then (if you ask) marks you away in AFKSwitch, keeps the
machine awake, or asks for the display to turn off. `doctor` reports what your machine supports,
read-only. It never announces a protection that was not confirmed, and it does not hide an unlocked
remote session. It is a preview. AFKLocker is tested on Windows; reports from Linux and macOS are
welcome, and [its README](portable/README.md#evidence-and-limits) lists what was tested.

## Ways to lock

| | How | Runs in the background? |
|---|---|---|
| **Manual** *(default)* | Double-click the icon | No |
| **Hotkey** *(opt-in)* | A key combination you choose | A small helper, waiting for that key |
| **Automatic** *(opt-in)* | Close the lid | A small helper, waiting for the lid |
| **Tray icon** *(opt-in)* | Click the icon next to the clock | The small helper |

Switch the opt-in ones on in **AFKLocker Setup**. The hotkey is a Windows registration, not a
keyboard watcher: AFKLocker is told about that one combination and never sees any other key.
Windows 11 may first put a new tray icon behind the "^" arrow: drag it out once, or turn it on in
Settings > Personalization > Taskbar > Other system tray icons.

## What it changes

- **Manual and hotkey: no permanent power changes.** During a session the lid-close action is set to
  *Do nothing* and the PC is kept awake. Both are restored when you return, or at the next sign-in
  if the session was cut short. A lid action you change yourself during the session is kept.
- **Automatic** needs Windows set up before the lid closes, so after asking, Setup keeps these on
  your power plan: lid close *Do nothing*, sleep *Never*, hibernate *Never* — plugged in, and on
  battery only if you tick it. The old values are backed up first, and **Restore previous** puts
  them back.
- **Keyboard lighting** *(optional)* asks for administrator approval once, then installs a small
  helper under `Program Files` and two on-demand scheduled tasks that run it with administrator
  rights, only to turn the lighting off or restore it. Switching it off removes them. Supported
  today: Acer gaming laptops that expose the firmware's gaming WMI interface; other PCs show
  *Not supported*.

Display timeouts are never changed.

## Upgrade, rollback and uninstall

- **Upgrade:** end any AFK session, then run the new installer over the old one. Settings and power
  backups in `%LOCALAPPDATA%\AFKLocker` are not touched, and installing switches nothing on. The
  installer, silent or not, starts the background helper again when your saved settings need it. If
  you ran the installer itself as administrator it may not: then open **AFKLocker Setup** normally
  once, and it starts the helper.
- **Rollback:** run the older installer over the newer one. An older version ignores settings it does
  not know. If you then change a setting in it, the newer options are dropped from the file and are
  off again after the next upgrade.
- **Uninstall:** end any AFK session first. It removes the program, its shortcuts, the right-click entry and its sign-in entries,
  restores the lid setting of an interrupted AFK session, and offers to restore the power settings
  Automatic mode changed (a silent uninstall restores them without asking). Your settings file in
  `%LOCALAPPDATA%\AFKLocker` is kept; delete the folder if you do not want it. A silent uninstall
  cannot ask for administrator approval, so switch keyboard lighting off in Setup first.

## Safety

**Never leave a running, lid-closed laptop in a bag, sleeve or drawer** — it keeps producing heat.
A locked PC is still a running PC: AFKLocker does not protect against someone with physical access.

## Privacy

No network access, no telemetry, no account. **Setup → Diagnostics** can export a report to attach
to an [issue](https://github.com/augbastos/AFKLocker/issues); it stays on disk and leaves out your
username, computer name, network addresses and files.

## Limitations

- Windows 10 (1903+) and 11, x64, with .NET Framework 4.8 (already part of both).
- Not code-signed (see above).
- What 0.8.0 adds is tested on Windows with injected events and simulated time, and in one real
  absence of about 20 hours: locked, lid closed, on mains power, with a build from before the last
  fixes. Sleep, battery and a monitor that wakes on its own are tested only with injected events. The
  Linux and macOS preview is tested with simulated systems only.
- On Modern Standby laptops closed-lid behaviour is up to the firmware, and vendor power utilities
  or Group Policy can override settings. Setup tells you what Windows reports.
- Automatic mode needs a laptop that reports lid events. Setup says so if yours does not.
- **Remote access tools.** Input from a remote desktop tool reaches Windows like local input, so in
  standard mode it ends AFK and the screens come back. AFKLocker then does nothing more: if you
  unlock remotely and the connection drops, the desktop stays as Windows and the remote tool leave
  it, unlocked if neither locks it. Protected AFK keeps the absence, but cannot tell a remote
  unlock from a local one, and while the session is unlocked anyone at the PC can see and use it,
  until someone locks it. **Cover for remote use** (above) hides the desktop and locks Windows when
  someone touches the PC. Locking when the connection drops is still the remote tool's job: turn on
  its privacy mode and its lock at the end of a session too, if it has them.
- A monitor that ignores the off request stays lit; AFKLocker keeps asking once a minute.

## Build from source

Windows only — no SDK, no package restore. The build uses the C# compiler that ships with
.NET Framework 4.8 and writes to `build\`.

```powershell
git clone https://github.com/augbastos/AFKLocker.git
cd AFKLocker
.\tools\Build.ps1 -Test
```

`-Test` runs the test suite after the build. Other `tools\Build.ps1` options:

- `-Installer` also builds the Inno Setup installer (needs `ISCC.exe`).
- `-Sign` signs the binaries if a signing certificate is set in the environment; without one it
  does nothing. See [docs/signing.md](docs/signing.md).

## Test

`.\tools\Build.ps1 -Test` runs the unit tests in `tests\AFKLocker.Tests` and is what CI runs.
The `CI` workflow reports `Safety`, `Build`, `Installer cycle`, one `Portable companion` job per system
and `CI passed`. Branch protection should require
`Safety` and `CI passed`. Safety scans PR commits and checks critical paths using the base
revision's policy. It runs only on pull requests. `CI passed` requires every job to succeed;
only a push may skip Safety, so a manual run ends with `CI passed` failed. A change to the checks
themselves waits in `Owner approval` for the maintainer's approval; that job is skipped for any other
change.

`tools\Check-Version.ps1` fails if the version differs between files. Three scripts check the real
system and are not part of CI, because they write to the registry, start a process or change
power settings on a throwaway plan. Run them after a build:

```powershell
.\tools\Test-Integration.ps1
.\tools\Test-AutoLock-Integration.ps1
.\tools\Test-Rollback-Integration.ps1
```

`tools\Test-Installer.ps1` installs, upgrades, rolls back and uninstalls for real. CI runs it on its
throwaway runner. It refuses to run elsewhere unless you pass `-DisposableMachine`, and always
refuses where AFKLocker is already installed or has user data.

## Layout

| Path | What is in it |
|---|---|
| `src/` | The three programs `AFKLocker.App`, `AFKLocker.Setup`, `AFKLocker.Watcher` and the shared library `AFKLocker.Core` |
| `portable/` | The Linux and macOS companion, in Python, with its own tests |
| `tests/` | Unit tests (`AFKLocker.Tests`) |
| `tools/` | Build, version check, signing, icon and integration test scripts |
| `installer/` | Inno Setup script for the installer |
| `docs/` | [Architecture notes](docs/architecture.md) and [signing and release integrity](docs/signing.md) |
| `assets/` | Icons and the flow diagram |
| `.github/` | CI and release workflows, safety policy, issue templates |

## Release

Pushing a `v*` tag runs the release workflow. It builds, signs when certificate secrets exist, and
publishes the installer, a portable zip, `SHA256SUMS.txt` and a build attestation. The portable zip
holds the executables, `AFKLocker.Core.dll`, `LICENSE` and this README.

The workflow also keeps the manifests written by `tools/New-WingetManifest.ps1` as the
`winget-manifests` artifact. After a release, submit those three files as a pull request to
[microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs), which Microsoft reviews.

## License

MIT — see [LICENSE](LICENSE).
