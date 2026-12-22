"""Command line: doctor, lock, back.

Exit codes: 0 done, 1 not available here or failed, 2 usage, 3 lock not confirmed,
4 back refused because the session is verified locked.

Presence is a courtesy signal. It is written only after the system confirmed the
lock, and no failure of it, of the inhibitor or of the display request ever
prevents the lock or stops it from being reported.
"""
from __future__ import annotations

import argparse
import json
import math
import sys

from . import __version__
from . import presence as presence_mod
from .platforms import LOW_BATTERY_PERCENT, detect
from .system import System

EXIT_NOT_CONFIRMED = 3
EXIT_REFUSED = 4

PRIVACY_LINE = ("note: this is the session lock only. A blank screen is not protection, an unlocked "
                "remote session sees everything, and local privacy during a remote session is "
                "not provided by AFKLocker.")


class _Parser(argparse.ArgumentParser):
    def error(self, message):
        raise _Usage(message)


class _Usage(Exception):
    pass


def _parser():
    parser = _Parser(prog="afklocker", description="AFKLocker portable companion (Linux and macOS).")
    sub = parser.add_subparsers(dest="command")
    sub.required = True
    doctor = sub.add_parser("doctor", help="read-only report of what this machine supports")
    doctor.add_argument("--json", action="store_true")
    lock = sub.add_parser("lock", help="lock the session, verify it, then optionally signal and hold")
    lock.add_argument("--signal-afkswitch", action="store_true",
                      help="after a confirmed lock, mark yourself away in AFKSwitch")
    lock.add_argument("--keep-awake", action="store_true",
                      help="hold an idle/sleep inhibitor until the session is unlocked")
    lock.add_argument("--hold-lid", action="store_true",
                      help="Linux, with --keep-awake: also ask logind to ignore the lid switch (may be refused; "
                           "no effect on KDE Plasma)")
    lock.add_argument("--display-off", action="store_true",
                      help="after a confirmed lock, ask for the display to turn off")
    lock.add_argument("--timeout", type=float, default=10.0, metavar="SECONDS",
                      help="how long to wait for the lock to be confirmed (default 10)")
    sub.add_parser("back", help="mark yourself back in AFKSwitch, only for what lock wrote")
    return parser


def main(argv=None, system=None, out=None, err=None, presence=None):
    out = out or sys.stdout
    err = err or sys.stderr
    system = system or System()

    def say(line):
        out.write(line + "\n")

    def warn(line):
        err.write(line + "\n")

    try:
        args = _parser().parse_args(sys.argv[1:] if argv is None else argv)
    except _Usage as exc:
        warn("usage error: %s" % exc)
        return 2
    except SystemExit as exc:  # --help
        return exc.code if isinstance(exc.code, int) else 0

    adapter = detect(system)
    if args.command == "doctor":
        return _doctor(adapter, args, say)
    if adapter.name not in ("linux", "macos"):
        if adapter.name == "windows":
            warn("%s: use the AFKLocker app on Windows; this companion changes nothing there." % args.command)
        else:
            warn("%s: this operating system is not supported." % args.command)
        return 1
    if presence is None:
        presence = _presence_for(system)
    if args.command == "lock":
        return _lock(adapter, system, args, presence, say, warn)
    return _back(adapter, presence, say, warn)


def _presence_for(system):
    folder, problem = presence_mod.resolve_state_dir(system.environ)
    return presence_mod.Presence(
        folder, presence_mod.claim_path(system.environ, system.platform), problem,
        monotonic=system.monotonic, sleep=system.sleep)


# ------------------------------------------------------------------- doctor --

def _doctor(adapter, args, say):
    report = adapter.doctor()
    report["afklocker"] = __version__
    if args.json:
        say(json.dumps(report, indent=2, sort_keys=True))
        return 0
    say("AFKLocker portable %s on %s" % (__version__, report["platform"]))
    if not report.get("capabilities"):
        say(report["note"])
        return 0
    session = report.get("session", {})
    say("session: " + ", ".join("%s=%s" % (k, session[k]) for k in sorted(session)))
    for name, entry in report["capabilities"].items():
        available = {True: "yes", False: "no", None: "unknown"}[entry["available"]]
        say("%-28s available=%-7s verifiable=%-3s %s" % (
            name, available, "yes" if entry["verifiable"] else "no", entry["note"]))
        if entry.get("method"):
            say("%-28s method: %s" % ("", entry["method"]))
    return 0


# --------------------------------------------------------------------- lock --

def _confirm(adapter, system, window):
    """Poll the lock state every 0.5 s for `window` seconds. -> (confirmed, how)."""
    end = system.monotonic() + window
    while True:
        state, how = adapter.lock_state()
        if state is True:
            return True, how
        if system.monotonic() >= end:
            return False, None
        system.sleep(0.5)


def _lock(adapter, system, args, presence, say, warn):
    if not math.isfinite(args.timeout) or args.timeout <= 0:
        warn("usage error: --timeout must be a finite number above 0")
        return 2
    if args.hold_lid and not args.keep_awake:
        warn("usage error: --hold-lid needs --keep-awake")
        return 2
    methods = adapter.lock_methods()
    if not methods:
        warn("lock: no lock method is available here (see doctor); nothing signalled")
        return EXIT_NOT_CONFIRMED
    window = max(args.timeout / len(methods), 0.5)
    requested = False
    confirmed = False
    how = None
    for label, argv in methods:
        code, _out, _err = system.run(argv, 10)
        if code != 0:
            warn("lock: %s did not run (exit %s)" % (label, code))
            continue
        requested = True
        say("lock: requested with %s" % label)
        confirmed, how = _confirm(adapter, system, window)
        if confirmed:
            break
    if not confirmed:
        warn("lock requested but not confirmed; nothing signalled" if requested
             else "lock could not be requested; nothing signalled")
        return EXIT_NOT_CONFIRMED
    say("lock: confirmed (%s)" % how)

    signalled = False
    if args.signal_afkswitch:
        signalled = _signal_away(adapter, presence, say, warn)
    holds = _start_keep_awake(adapter, system, args, say, warn) if args.keep_awake else []
    if args.display_off:
        _display_off(adapter, system, say, warn)
    say(PRIVACY_LINE)
    if not holds:
        return 0
    return _hold(adapter, system, holds, signalled, say, warn)


def _signal_away(adapter, presence, say, warn):
    def unlocked_meanwhile():
        if adapter.lock_state()[0] is False:
            return "the session was unlocked before presence could be written"
        return None

    try:
        result = presence.away(guard=unlocked_meanwhile)
    except Exception as exc:  # the writer reports its own failures; this is a last guard
        warn("warning: presence not signalled: %s. The lock is unaffected." % type(exc).__name__)
        return False
    outcome = result.outcome
    if outcome == presence_mod.CHANGED:
        say("presence: AFKSwitch %s" % result.detail)
        if result.warning:
            warn("warning: presence: %s" % result.warning)
        return True
    if outcome == presence_mod.UNCHANGED:
        say("presence: left as it is (%s)" % result.detail)
    elif outcome == presence_mod.NOT_INSTALLED:
        say("presence: AFKSwitch not found; nothing signalled (%s)" % result.detail)
    else:
        warn("warning: presence not signalled: %s. The lock is unaffected." % result.detail)
    return False


def _start_keep_awake(adapter, system, args, say, warn):
    """The inhibitor children now running, empty when there is no hold."""
    desktop = adapter.desktop if adapter.name == "linux" else None
    hold_lid = args.hold_lid and adapter.name == "linux"
    if args.hold_lid and adapter.name != "linux":
        warn("warning: --hold-lid exists only on Linux; ignored")
    elif hold_lid and desktop == "kde":
        warn("warning: --hold-lid has no effect on KDE Plasma, which runs the lid action itself; "
             "set it in Plasma's power settings")
        hold_lid = False
    argv = adapter.inhibit_argv(hold_lid=hold_lid)
    if not argv:
        warn("warning: keep-awake is not available here; the lock is unaffected")
        return []
    low = adapter.low_battery()
    if low is not None:
        warn("warning: keep-awake not taken: on battery at %d%% (it is given back at %d%%), so the "
             "system's own low-battery action applies. The lock is unaffected." % (low, LOW_BATTERY_PERCENT))
        return []
    try:
        handle = system.spawn(argv)
    except OSError as exc:
        warn("warning: keep-awake could not start (%s); the lock is unaffected" % (exc.strerror or "error"))
        return []
    second_argv = adapter.desktop_inhibit_argv() if desktop == "gnome" else None
    second = None
    if second_argv:
        try:
            second = system.spawn(second_argv)
        except OSError:
            pass  # reported below as not confirmed
    system.sleep(0.5)
    code = handle.poll()
    if code is not None:
        if second:
            _release(second)
        warn("warning: keep-awake ended at start (exit %s), possibly refused by policy; "
             "it is not held. The lock is unaffected." % code)
        return []
    if second and second.poll() is not None:
        second = None
    unconfirmed = desktop == "gnome" and not (second and adapter.verify_desktop_inhibit() is True)
    listed = adapter.verify_inhibit(getattr(handle, "pid", None))
    if listed is True:
        say("keep-awake: %s (the system lists the inhibitor)" % ("logind only" if unconfirmed else "held"))
    elif listed is False:
        warn("warning: keep-awake: the process runs but the system does not list it; do not rely on it")
    else:
        say("keep-awake: requested (the system could not confirm it)")
    if unconfirmed:
        warn("warning: keep-awake: GNOME's automatic suspend is not confirmed held off (%s), so this "
             "computer may still suspend" % ("gnome-session did not confirm it" if second_argv
                                             else "gnome-session-inhibit not found"))
    return [handle, second] if second else [handle]


def _display_off(adapter, system, say, warn):
    argv, why = adapter.display_off_argv()
    if not argv:
        say("display-off: not requested (%s)" % why)
        return
    code, _out, _err = system.run(argv, 10)
    if code != 0:
        warn("warning: display-off request failed (exit %s); the lock is unaffected" % code)
        return
    state = adapter.verify_display_off()
    if state is True:
        say("display-off: confirmed off")
    elif state is False:
        say("display-off: requested, the display still reports on")
    else:
        say("display-off: requested (not verifiable here)")


def _hold(adapter, system, holds, signalled, say, warn):
    """Hold the inhibitors, polling the lock every 5 s, until it is unlocked or the battery is low."""
    unknown_reported = False
    remind = " Run 'back' to mark yourself back in AFKSwitch." if signalled else ""
    try:
        while True:
            system.sleep(5)
            if any(h.poll() is not None for h in holds):
                unlocked = adapter.lock_state()[0] is False
                warn("warning: the keep-awake inhibitor ended; no longer holding. %s%s"
                     % ("The session is unlocked." if unlocked else "The session may still be locked.", remind))
                return 0
            state, _how = adapter.lock_state()
            if state is False:
                _release(*holds)
                say("unlocked: keep-awake released.%s Nothing is marked back automatically." % remind)
                return 0
            if state is None and not unknown_reported:
                unknown_reported = True
                warn("warning: the lock state cannot be read now; still holding")
            low = adapter.low_battery()
            if low is not None:
                _release(*holds)
                locked = "The session is locked." if state else "The lock state cannot be read now."
                say("low battery: on battery at %d%% and discharging; keep-awake released and no longer watching, "
                    "so the system's own low-battery action applies. %s%s Nothing is marked back "
                    "automatically." % (low, locked, remind))
                return 0
    except KeyboardInterrupt:
        say("interrupted: keep-awake released. The session is not unlocked by this.")
        return 0
    finally:
        _release(*holds)


def _release(*holds):
    for handle in holds:
        try:
            if handle.poll() is None:
                handle.terminate()
                try:
                    handle.wait(5)
                except Exception:
                    handle.kill()
        except OSError:
            pass


# --------------------------------------------------------------------- back --

def _back(adapter, presence, say, warn):
    def locked_now():
        state, how = adapter.lock_state()
        if state is True:
            return "the session is verified locked (%s)" % how
        if adapter.desktop_locked():
            return "your desktop session is verified locked (logind LockedHint)"
        if adapter.maybe_locked():
            return "the screensaver reports active, so the session may be locked"
        return None

    def refuse(why):
        warn("back refused: %s. Unlock first; presence unchanged." % why)
        return EXIT_REFUSED

    why = locked_now()
    if why:
        return refuse(why)
    try:
        result = presence.back(guard=locked_now)  # asked again when the write is about to happen
    except Exception as exc:
        warn("presence: not changed: %s" % type(exc).__name__)
        return 1
    if result.outcome == presence_mod.BLOCKED:
        return refuse(result.detail)
    if result.outcome == presence_mod.CHANGED:
        say("presence: AFKSwitch %s" % result.detail)
        if result.warning:
            warn("warning: presence: %s" % result.warning)
        return 0
    if result.outcome in (presence_mod.UNCHANGED, presence_mod.NOT_INSTALLED):
        say("presence: Unchanged (%s)" % result.detail)
        return 0
    warn("presence: not changed: %s" % result.detail)
    return 1
