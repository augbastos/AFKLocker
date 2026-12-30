# AFKLocker portable companion (preview)

A small, standard-library-only Python program (3.9 or newer) that brings AFKLocker's rules to Linux
and macOS. It is independent of the Windows app and of AFKSwitch; AFKSwitch is optional.

```text
cd portable
python3 -B -I afklocker doctor            # what this machine supports (read-only)
python3 -B -I afklocker doctor --json
python3 -B -I afklocker lock [--signal-afkswitch] [--keep-awake [--hold-lid]] [--display-off] [--timeout 10]
python3 -B -I afklocker back
```

`python3 -I -m afklocker` does not work: `-I` leaves the current folder off the import path. Run the
package folder as above, or use `python3 -m afklocker` from `portable/`.

## What it promises

- **One explicit action.** `lock` asks the system to lock, then **verifies** the lock. Only after the
  system confirms it does anything else happen. If it cannot confirm, it says
  `lock requested but not confirmed; nothing signalled` and exits 3.
- **Nothing is announced that was not confirmed.** "Requested" and "confirmed" are different words in
  the output. A blank screen is not protection; only the lock is.
- **A remote unlocked session is never isolation.** Local privacy during a remote session is *not
  provided by AFKLocker*.
- **Integrations never undo or hide the lock.** A failed presence write, a refused inhibitor or a
  display request that fails is reported as a warning; the lock is still reported.
- **Presence is a courtesy.** `--signal-afkswitch` marks you away in AFKSwitch only after a confirmed
  lock. It never locks, unlocks, changes power or grants anything, and `back` is never automatic.
- **Read-only probes.** `doctor` runs reads only. AFKLocker never changes a power or lid policy,
  never uses `sudo`, never uses `pmset disablesleep`.

## Commands

| Command | What it does | Exit |
|---|---|---|
| `doctor` | Per capability `{available, verifiable, method, note}`: `lock`, `lock_verification`, `idle_sleep_inhibit`, `low_battery_release`, `lid`, `display_off`, `remote_session`, `local_privacy_during_remote`. `available: null` means it depends on something this program cannot read. `available: true` means the tool is present, not that the service answered. | 0 |
| `lock` | Request the lock (several methods are tried in order), poll its state every 0.5 s up to `--timeout`. On confirmation: optional presence, optional inhibitor, optional display request. With `--keep-awake` it then holds an idle/sleep inhibitor tied to this process and checks the lock every 5 s; when the session is unlocked it releases and exits, telling you to run `back`. On a low battery it releases and exits too (see below). | 0 done, 3 not confirmed |
| `back` | Marks you back in AFKSwitch only if `lock` marked you away and the state is still exactly that (status `afk`, no note, same generation). Otherwise `Unchanged`. Refused (exit 4) when the session is verified locked (from ssh or a text console, also when your desktop session is) or the screensaver reports active, asked again just before the write. | 0, 4 refused |

Windows: `doctor` points to the Windows app and changes nothing; `lock` and `back` do nothing there.

## Low battery, suspend and switched sessions

- **Low battery.** A sleep inhibitor can stop the system's own low-battery action, so keep-awake is not
  kept down to an empty battery. When the machine's battery is **discharging at or below 10%**, the hold
  releases the inhibitor once, says so and ends; the lock is not touched, and `back` is still yours to
  run. If the level is already that low at `lock` time, no inhibitor is taken. The level is checked every
  5 s and is fixed: the desktop's or UPower's own critical level is not read.
- **What counts as the battery.** Linux: `/sys/class/power_supply` entries of type `Battery`, except
  `scope` `Device` (a wireless mouse) and empty bays; several batteries are weighed by size. macOS: the
  `InternalBattery` lines of `pmset -g batt`; a UPS is ignored. No battery, or one that cannot be read,
  never releases anything.
- **Suspend and resume.** The system can still suspend during a hold (a lid close, for example). The
  hold goes on after resume; if the inhibitor process is gone it says so and ends.
- **Switched sessions (macOS).** A session that is off the console and not flagged locked reads as
  *unknown*, never as unlocked, so the hold goes on.

## What is confirmed, requested only, or unavailable

"Confirmed" means the system itself answers; "requested" means a command was accepted and nothing
reads the result back. These are what the code **does**; the right column says how much of it has
been exercised on real hardware.

| | Linux GNOME / KDE | Linux other X11, sway and other Wayland | macOS |
|---|---|---|---|
| Lock request | `loginctl lock-session`, then the desktop's own D-Bus `Lock` | `loginctl lock-session`; X11 also `xdg-screensaver lock` | `CGSession -suspend` if the file exists, else `pmset displaysleepnow` (locks only if a password is required immediately) |
| Lock confirmation | **Confirmed** only by logind `LockedHint`. The screensaver's `GetActive` never confirms a lock (it can mean only a screensaver or shield); if it says active, `back` is refused as possibly locked | **Only if the locker sets `LockedHint`** (many do not); otherwise *not confirmed* | **Confirmed** by `IOConsoleUsers[].CGSSessionScreenIsLocked` (`ioreg`, an undocumented key) for the session whose `kCGSSessionUserIDKey` is this user; no match means *unknown*. Both lock methods are tried in order (`CGSession -suspend`, then `pmset displaysleepnow`). With fast user switching the session may not report as locked |
| Keep awake | `systemd-inhibit --what=idle:sleep`; **confirmed** when `systemd-inhibit --list` shows an `AFKLocker` row with the inhibitor child's PID. GNOME also needs `gnome-session-inhibit --inhibit suspend`, confirmed by gnome-session's `IsInhibited`; without it, or unconfirmed, `lock` warns that the computer may still suspend and does not say `held` | `systemd-inhibit` as on GNOME / KDE | `caffeinate -i -s -w <pid>`; `-s` only holds on AC power; checked with `pmset -g assertions` for `pid <n>(caffeinate)` with the child's PID |
| Lid | Detected (`/proc/acpi/button/lid`, or an input device with a lid switch); policy read from logind, never changed. A sleep inhibitor does not stop a lid-close suspend by default; `--hold-lid` asks for `handle-lid-switch`, which may be refused. **KDE Plasma** runs the lid action itself: `--hold-lid` has no effect there and `doctor` reports the closed-lid behaviour as unknown; set it in Plasma's power settings | as on GNOME | Detected with `ioreg`, which may also report whether the lid is closed and whether closing it would sleep the Mac now. Closing the lid sleeps the Mac unless it is in clamshell mode; AFKLocker cannot change that without administrator rights and never tries |
| Display off | GNOME: **not forced** (the lock screen blanks it); KDE Wayland: `kscreen-doctor --dpms off`, *requested only* | X11: `xset dpms force off`, **confirmed** with `xset q` (one DPMS state for the whole X server, not one per monitor); sway: not forced (outputs may not wake on input) | `pmset displaysleepnow`, *requested only* |
| Remote session | logind `Remote` or `SSH_CONNECTION`; a remote-desktop tool sharing the local session is **not detected** | same | only an ssh shell is detected; no public API otherwise |
| Local privacy while remote | not provided | not provided | not provided |
| Desktop without a lid | reported as `no lid`; everything else works | same | same |
| Headless, tty or ssh | `lock` is unavailable (nothing to lock); `doctor` says why | same | n/a |

## Presence (AFKSwitch)

`presence.py` follows [the AFKSwitch presence protocol](https://github.com/augbastos/afkswitch)
(state file version 2): folder from `AFKSWITCH_STATE_DIR` (absolute only) else `~/.afkswitch`, never
created by AFKLocker; an exclusive lock file waited for up to 6 s and **never broken**; atomic
replace with read-back; a state it cannot read, or from a newer AFKSwitch, is left alone; an absence
already recorded is left as it is. Just before writing, the lock state is asked again: an away is not
written if the session was unlocked meanwhile, and a `back` is refused if it was locked meanwhile.

AFKLocker records what it wrote in its own claim file (generation, time and folder, no secrets, mode 0600)
under `$XDG_CONFIG_HOME/afklocker` (Linux) or `~/Library/Application Support/AFKLocker` (macOS). `back`
uses it so that a change you made yourself is never overwritten. The claim is kept while `back` cannot
judge the state (folder missing or different, state unreadable or from a newer AFKSwitch, lock busy).
Output never includes note text.

## Evidence and limits

- The unit tests use fakes for every operating-system interaction (commands, files, environment,
  clock, child processes). They pass on Windows and on a headless Linux (no graphical
  session). A 20-hour hold is simulated with an accelerated clock, and so are whole days of mixed
  lock, unlock, back, battery, suspend and display events from fixed seeds (`tests/test_day.py`;
  a failure names the seed, and `AFKLOCKER_SEED=<n>` runs only that one).
- The presence writer was also run against the real AFKSwitch CLI in a temporary folder
  (`AFKSWITCH_CLI=<path to cli/afkswitch.py>` enables `tests/test_interop.py`).
- **Not verified on real hardware:** locking, unlocking, lid behaviour, display power, inhibitors on
  a Linux desktop or a Mac, the release on a battery running down, suspend and resume, session
  switching, and every macOS command. The macOS commands and the plist layout come
  from documentation and reports; `CGSession` is reported missing on recent macOS versions, and the
  lock-state key is undocumented. Treat the macOS column as unverified until someone runs it.
- CI runs these tests on Linux (Python 3.9 and 3.13), macOS (Intel and Apple Silicon) and Windows; its
  runs are on the repository's Actions page. They use the same fakes, so they do not verify hardware.

Run the tests: `cd portable && python3 -B -m unittest discover -s tests -v`.
