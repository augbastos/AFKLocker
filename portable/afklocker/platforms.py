"""Feature detection and the adapters for Linux and macOS.

Rules every adapter follows:
- Probes are read-only. Nothing here changes a setting, a policy or a lock.
- A capability is reported by what was found on this machine, not by the name of
  the operating system. "available: null" means it depends on something this
  program cannot read.
- A lock is "confirmed" only when the system itself says so. No answer is never
  a yes.
"""
from __future__ import annotations

import plistlib
import re

PRIVACY_NOTE = "not provided by AFKLocker"
_WORD = re.compile(r"\b(true|false|yes|no)\b", re.IGNORECASE)
_QUOTED = re.compile(r'"([^"]*)"')

# What logind may do when the lid closes; "ignore" and "lock" leave the machine running.
_LID_KEEPS_RUNNING = ("ignore", "lock")

# Discharging at or below this level, keep-awake is given back (the Windows app's fallback level).
LOW_BATTERY_PERCENT = 10
_SUPPLIES = "/sys/class/power_supply"
# pmset -g batt: " -InternalBattery-0 (id=1)\t8%; discharging; 0:20 remaining present: true"
_PMSET_LEVEL = re.compile(r"\b(\d{1,3})%;\s*([^;]+)")
# /proc/bus/input/devices: the lowest word of a device's switch bitmap; bit 0 is SW_LID.
_SWITCHES = re.compile(r"^B: SW=(?:[0-9a-fA-F]+ )*([0-9a-fA-F]+)\s*$", re.MULTILINE)

MAC_CGSESSION = "/System/Library/CoreServices/Menu Extras/User.menu/Contents/Resources/CGSession"

_WATCH_PARENT = (
    "import os,sys,time\n"
    "p=int(sys.argv[1])\n"
    "while True:\n"
    "    try:\n"
    "        os.kill(p,0)\n"
    "    except OSError:\n"
    "        break\n"
    "    time.sleep(1)\n"
)


def cap(available, verifiable, method, note, **extra):
    entry = {"available": available, "verifiable": verifiable, "method": method, "note": note}
    entry.update(extra)
    return entry


def _word(text):
    """yes/true -> True, no/false -> False, anything else -> None."""
    found = _WORD.search(text or "")
    if not found:
        return None
    return found.group(1).lower() in ("true", "yes")


def _number(text):
    """A whole number of 0 or more, else None."""
    text = (text or "").strip()
    return int(text) if text.isascii() and text.isdigit() else None


def _yes_no(text, key):
    """The value of '"key" = Yes|No' in ioreg output, else None."""
    found = re.search(r'"%s" = (Yes|No)\b' % key, text)
    return None if not found else found.group(1) == "Yes"


def _props(text):
    result = {}
    for line in (text or "").splitlines():
        key, sep, value = line.partition("=")
        if sep:
            result[key.strip()] = value.strip()
    return result


class _Base:
    name = "other"

    def __init__(self, system):
        self.s = system

    def _ok(self, argv, timeout=5):
        code, out, _err = self.s.run(argv, timeout)
        return (out if code == 0 else None)

    # Defaults for an operating system this package does not handle.
    def lock_methods(self):
        return []

    def lock_state(self):
        return None, None

    def inhibit_argv(self, hold_lid=False):
        return None

    def verify_inhibit(self, pid):
        return None

    def maybe_locked(self):
        return False

    def desktop_locked(self):
        return False

    def display_off_argv(self):
        return None, "not available on this platform"

    def verify_display_off(self):
        return None

    # -- battery --------------------------------------------------------------

    def battery(self):
        """('present'|'none'|'unknown', percent, discharging). The last two are None unless present."""
        return "unknown", None, None

    def low_battery(self):
        """The level when it is time to give keep-awake back, else None. Never on a guess."""
        _state, percent, discharging = self.battery()
        return percent if discharging and percent <= LOW_BATTERY_PERCENT else None

    def battery_capability(self, method):
        state, percent, discharging = self.battery()
        if state == "none":
            return cap(False, True, method, "no battery; nothing to release keep-awake for", battery="absent")
        if state == "unknown":
            return cap(None, False, None, "the battery cannot be read, so --keep-awake holds until the "
                       "session is unlocked, whatever the level", battery="unknown")
        now = {True: "discharging", False: "not discharging", None: "charge state unknown"}[discharging]
        reading = {"battery": "present", "percent": percent, "discharging": discharging}
        if not self.inhibit_argv():
            return cap(False, True, method, "now %d%%, %s; keep-awake is not available here, so there is "
                       "nothing to release" % (percent, now), **reading)
        return cap(True, True, method,
                   "now %d%%, %s. With --keep-awake, discharging at or below %d%% releases the inhibitor and "
                   "ends the hold (a fixed level; the system's own critical level is not read). Not tried on "
                   "a battery running down." % (percent, now, LOW_BATTERY_PERCENT), **reading)

    def doctor(self):
        return {"platform": self.name, "supported": False,
                "note": "no adapter for this operating system"}


class WindowsPointer(_Base):
    name = "windows"

    def doctor(self):
        return {
            "platform": "windows",
            "supported": False,
            "note": "On Windows use the AFKLocker app (AFKLocker.exe and AFKLockerSetup.exe). "
                    "This portable companion is for Linux and macOS and changes nothing on Windows.",
        }


# ------------------------------------------------------------------- Linux --

class Linux(_Base):
    name = "linux"

    def __init__(self, system):
        super().__init__(system)
        env = system.environ
        self._sid = env.get("XDG_SESSION_ID") or None
        self._sid_done = bool(self._sid)
        self.ssh = bool(env.get("SSH_CONNECTION") or env.get("SSH_TTY") or env.get("SSH_CLIENT"))
        tokens = [t for t in (env.get("XDG_CURRENT_DESKTOP") or "").upper().split(":") if t]
        if "GNOME" in tokens:
            self.desktop = "gnome"
        elif "KDE" in tokens:
            self.desktop = "kde"
        elif any(t in ("SWAY", "HYPRLAND", "WLROOTS", "RIVER", "LABWC") for t in tokens):
            self.desktop = "wlroots"
        elif tokens:
            self.desktop = "other"
        else:
            self.desktop = "unknown"
        self.session_type = self._session_type()

    # -- session --------------------------------------------------------------

    def session_id(self):
        """XDG_SESSION_ID, else the user's primary session from logind (read-only)."""
        if not self._sid_done:
            self._sid_done = True
            self._sid = self._display_session()
        return self._sid

    def _display_session(self):
        """The user's graphical session according to logind, or None."""
        if self.s.which("loginctl") and self.s.uid is not None:
            out = self._ok(["loginctl", "show-user", str(self.s.uid), "-p", "Display", "--value"])
            return (out or "").strip() or None
        return None

    def _session_type(self):
        env = self.s.environ
        declared = (env.get("XDG_SESSION_TYPE") or "").lower()
        if declared:
            return declared
        sid = self.session_id()
        if sid and self.s.which("loginctl"):
            out = self._ok(["loginctl", "show-session", sid, "-p", "Type", "--value"])
            if out and out.strip():
                return out.strip().lower()
        if env.get("WAYLAND_DISPLAY"):
            return "wayland"
        if env.get("DISPLAY"):
            return "x11"
        return "none"

    def graphical(self):
        """A local graphical session: not a tty, not ssh, not headless."""
        return self.session_type in ("wayland", "x11", "mir") and not self.ssh

    def _locked_hint(self, sid):
        return _word(self._ok(["loginctl", "show-session", sid, "-p", "LockedHint", "--value"]))

    def _dbus(self, dest, path, iface, method):
        if self.s.which("busctl"):
            return ["busctl", "--user", "call", dest, path, iface, method]
        if self.s.which("gdbus"):
            return ["gdbus", "call", "--session", "--dest", dest, "--object-path", path,
                    "--method", iface + "." + method]
        return None

    def _screensaver(self, method):
        if self.desktop == "gnome":
            return self._dbus("org.gnome.ScreenSaver", "/org/gnome/ScreenSaver",
                              "org.gnome.ScreenSaver", method)
        if self.desktop == "kde":
            return self._dbus("org.freedesktop.ScreenSaver", "/ScreenSaver",
                              "org.freedesktop.ScreenSaver", method)
        return None

    # -- lock -----------------------------------------------------------------

    def lock_methods(self):
        if not self.graphical():
            return []
        methods = []
        sid = self.session_id()
        if self.s.which("loginctl"):
            argv = ["loginctl", "lock-session"] + ([sid] if sid else [])
            methods.append(("loginctl lock-session", argv))
        dbus_lock = self._screensaver("Lock")
        if dbus_lock:
            label = "org.gnome.ScreenSaver.Lock" if self.desktop == "gnome" else "org.freedesktop.ScreenSaver.Lock"
            methods.append((label, dbus_lock))
        if self.session_type == "x11" and self.s.which("xdg-screensaver"):
            methods.append(("xdg-screensaver lock", ["xdg-screensaver", "lock"]))
        return methods

    def lock_state(self):
        """(True|False|None, how). True/False only when the system said so."""
        sid = self.session_id()
        if sid and self.s.which("loginctl"):
            value = self._locked_hint(sid)
            if value is not None:
                return value, "logind LockedHint"
        return None, None

    def maybe_locked(self):
        """True when the desktop's screensaver says it is active. Never a confirmation: it can
        mean only a screensaver or shield. Used only to refuse `back`."""
        probe = self._screensaver("GetActive")
        return bool(probe and _word(self._ok(probe)) is True)

    def desktop_locked(self):
        """True when this shell is outside the desktop (ssh, a text console) and logind says the
        user's graphical session is locked. Used only to refuse `back`."""
        if self.graphical():
            return False
        sid = self._display_session()
        return bool(sid) and self._locked_hint(sid) is True

    # -- keep awake -----------------------------------------------------------

    def _systemd(self):
        return bool(self.s.exists("/run/systemd/system") and self.s.which("systemd-inhibit"))

    def inhibit_argv(self, hold_lid=False):
        if not self._systemd():
            return None
        what = "idle:sleep" + (":handle-lid-switch" if hold_lid else "")
        return ["systemd-inhibit", "--what=" + what, "--who=AFKLocker",
                "--why=AFKLocker: this session is locked and left running", "--mode=block",
                self.s.python, "-I", "-c", _WATCH_PARENT, str(self.s.pid)]

    def verify_inhibit(self, pid):
        if pid is None:
            return None
        out = self._ok(["systemd-inhibit", "--list", "--no-pager"])
        if out is None:
            return None
        # columns: WHO UID USER PID COMM WHAT WHY MODE; ours is the row held by our child's pid
        for line in out.splitlines():
            cols = line.split()
            if len(cols) > 3 and cols[0] == "AFKLocker" and cols[3] == str(pid):
                return True
        return False

    # gnome-session decides GNOME's automatic suspend from its own inhibitors, not from logind's,
    # so GNOME needs a second hold.

    def desktop_inhibit_argv(self):
        if self.desktop != "gnome" or not self.s.which("gnome-session-inhibit"):
            return None
        return ["gnome-session-inhibit", "--app-id", "AFKLocker",
                "--reason", "AFKLocker: this session is locked and left running", "--inhibit", "suspend",
                self.s.python, "-I", "-c", _WATCH_PARENT, str(self.s.pid)]

    def verify_desktop_inhibit(self):
        """True when gnome-session says suspend is inhibited (flag 4)."""
        probe = self._dbus("org.gnome.SessionManager", "/org/gnome/SessionManager",
                           "org.gnome.SessionManager", "IsInhibited")
        if not probe:
            return None
        return _word(self._ok(probe + (["u", "4"] if probe[0] == "busctl" else ["4"])))

    # -- display --------------------------------------------------------------

    def display_off_argv(self):
        if not self.graphical():
            return None, "no graphical session"
        if self.session_type == "x11" and self.s.which("xset"):
            return ["xset", "dpms", "force", "off"], None
        if self.desktop == "kde" and self.session_type == "wayland" and self.s.which("kscreen-doctor"):
            return ["kscreen-doctor", "--dpms", "off"], None
        if self.desktop in ("gnome", "wlroots") and self.session_type == "wayland":
            return None, ("not forced on this desktop; its own lock screen blanks the display, "
                          "and forcing outputs off can leave them unable to wake on input")
        return None, "no known way to turn the display off here"

    def verify_display_off(self):
        if self.session_type != "x11" or not self.s.which("xset"):
            return None
        out = self._ok(["xset", "q"])
        if out is None:
            return None
        found = re.search(r"Monitor is (On|Off|in Standby|in Suspend)", out)
        if not found:
            return None
        return found.group(1) == "Off"

    # -- battery --------------------------------------------------------------

    def _supply(self, folder, name):
        try:
            return self.s.read_text(folder + "/" + name).strip()
        except OSError:
            return None

    def battery(self):
        """The machine's own batteries in sysfs. scope=Device is a peripheral (a wireless mouse)."""
        batteries, unreadable = [], False
        for type_file in self.s.glob(_SUPPLIES + "/*/type"):
            folder = type_file.rsplit("/", 1)[0]
            kind = self._supply(folder, "type")
            unreadable = unreadable or kind is None
            if (kind == "Battery" and self._supply(folder, "scope") != "Device"
                    and self._supply(folder, "present") != "0"):
                batteries.append(folder)
        if not batteries:
            gone = unreadable or not self.s.exists(_SUPPLIES)
            return ("unknown" if gone else "none"), None, None
        levels = [_number(self._supply(f, "capacity")) for f in batteries]
        if None in levels:
            return "unknown", None, None
        # weigh by size when every battery gives it in the same unit
        for name in ("energy_full", "charge_full"):
            sizes = [_number(self._supply(f, name)) for f in batteries]
            if all(sizes):
                break
        else:
            sizes = [1] * len(batteries)
        percent = round(sum(level * size for level, size in zip(levels, sizes)) / sum(sizes))
        statuses = [self._supply(f, "status") for f in batteries]
        discharging = True if "Discharging" in statuses else (None if None in statuses else False)
        return "present", percent, discharging

    # -- lid ------------------------------------------------------------------

    def _lid_presence(self):
        """'present' | 'absent' | 'unknown', and the method used."""
        states = self.s.glob("/proc/acpi/button/lid/*/state")
        if states:
            return "present", "/proc/acpi/button/lid"
        try:
            devices = self.s.read_text("/proc/bus/input/devices")
        except OSError:
            return "unknown", None
        if "Lid Switch" in devices or any(int(word, 16) & 1 for word in _SWITCHES.findall(devices)):
            return "present", "/proc/bus/input/devices"
        return "absent", "/proc/bus/input/devices"

    def _lid_policy(self):
        policy = {}
        if not self.s.which("busctl"):
            return policy
        for prop in ("HandleLidSwitch", "HandleLidSwitchExternalPower"):
            out = self._ok(["busctl", "get-property", "org.freedesktop.login1", "/org/freedesktop/login1",
                            "org.freedesktop.login1.Manager", prop])
            found = _QUOTED.search(out or "")
            if found:
                policy[prop] = found.group(1)
        return policy

    def lid(self):
        presence, method = self._lid_presence()
        if presence == "absent":
            return cap(False, True, method, "no lid on this machine", lid="absent",
                       keep_running_with_lid_closed=None)
        if presence == "unknown":
            return cap(None, False, None, "could not tell whether this machine has a lid",
                       lid="unknown", keep_running_with_lid_closed=None)
        policy = self._lid_policy()
        keeps = None
        # an empty value is unset: HandleLidSwitchExternalPower then follows HandleLidSwitch
        values = [v in _LID_KEEPS_RUNNING for v in policy.values() if v]
        if values:
            keeps = True if all(values) else (False if not any(values) else None)
        note = ("lid present. AFKLocker only reads the logind lid policy and never changes it; "
                "an idle/sleep inhibitor does not stop a lid-close suspend by default. "
                "--hold-lid asks logind for a handle-lid-switch inhibitor, which may be refused.")
        if self.desktop == "kde":
            keeps = None
            note = ("lid present. KDE Plasma runs the lid action itself, so the logind policy does not "
                    "decide it and --hold-lid has no effect; set the lid action in Plasma's power settings.")
        if not policy:
            note += " The policy could not be read."
        return cap(True, bool(policy) and self.desktop != "kde", method, note, lid="present", lid_policy=policy,
                   keep_running_with_lid_closed=keeps)

    # -- remote ---------------------------------------------------------------

    def remote(self):
        """('yes'|'no'|'unknown', method, note) for the session this program runs in."""
        if self.ssh:
            return "yes", "SSH_CONNECTION", "this shell is an ssh session"
        sid = self.session_id()
        if sid and self.s.which("loginctl"):
            out = self._ok(["loginctl", "show-session", sid, "-p", "Remote", "--value"])
            value = _word(out)
            if value is not None:
                return ("yes" if value else "no"), "logind Remote", (
                    "logind marks only logins that came from elsewhere; a remote-desktop tool that "
                    "shares the local session is not detected")
        return "unknown", None, "could not read the session's Remote property"

    # -- doctor ---------------------------------------------------------------

    def doctor(self):
        methods = self.lock_methods()
        graphical = self.graphical()
        if not graphical:
            why = ("this is an ssh session" if self.ssh else
                   "no graphical session (%s)" % self.session_type)
            lock = cap(False, False, None, why + "; there is nothing here to lock")
            verification = cap(False, False, None, why)
        else:
            labels = [m[0] for m in methods]
            if self.desktop in ("gnome", "kde"):
                strong = bool(self.s.which("loginctl") and self.session_id())
                verification = cap(
                    strong, strong, "logind LockedHint" if strong else None,
                    "confirmed only from logind LockedHint; the screensaver's GetActive is used only "
                    "to refuse back, never to confirm a lock" if strong else
                    "no way to confirm the lock state (GetActive can only refuse back)")
            else:
                has_hint = bool(self.s.which("loginctl") and self.session_id())
                verification = cap(
                    None if has_hint else False, False, "logind LockedHint" if has_hint else None,
                    "works only if this desktop's screen locker sets the logind LockedHint; if it "
                    "does not, a lock cannot be confirmed and AFKLocker says so")
            if not methods:
                available = False
            elif verification["available"] is True:
                available = True
            else:
                available = None  # a request can be sent, but nothing can confirm it
            lock = cap(available, verification["available"] is True,
                       ", ".join(labels) if labels else None,
                       "requested through the desktop; confirmed only by the verification below"
                       if methods else "no lock command found")
        held_by, how = "systemd-inhibit --what=idle:sleep", "listed by systemd-inhibit --list"
        if self.desktop == "gnome" and self.desktop_inhibit_argv():
            held_by += ", gnome-session-inhibit --inhibit suspend"
            how += " and by gnome-session IsInhibited"
        elif self.desktop == "gnome":
            how += "; gnome-session-inhibit not found, so GNOME's automatic suspend may still suspend"
        inhibit = cap(self._systemd(), self._systemd(),
                      held_by if self._systemd() else None,
                      "held by a child that exits with AFKLocker; " + how
                      if self._systemd() else "systemd/logind not found (chroot, container or non-systemd)")
        argv, why_not = self.display_off_argv()
        verifiable = bool(argv) and self.session_type == "x11" and bool(self.s.which("xset"))
        display = cap(bool(argv), verifiable, " ".join(argv[:2]) if argv else None,
                      "requested only" if argv and not verifiable else
                      ("can be checked with xset q" if argv else why_not))
        remote, method, note = self.remote()
        remote_cap = cap(remote != "unknown", remote != "unknown", method, note, value=remote)
        return {
            "platform": "linux",
            "supported": True,
            "session": {"type": self.session_type, "desktop": self.desktop,
                        "graphical": graphical, "ssh": self.ssh},
            "capabilities": {
                "lock": lock,
                "lock_verification": verification,
                "idle_sleep_inhibit": inhibit,
                "low_battery_release": self.battery_capability(_SUPPLIES),
                "lid": self.lid(),
                "display_off": display,
                "remote_session": remote_cap,
                "local_privacy_during_remote": cap(False, False, None, PRIVACY_NOTE),
            },
        }


# ------------------------------------------------------------------- macOS --

class Mac(_Base):
    name = "macos"

    def lock_methods(self):
        methods = []
        if self.s.exists(MAC_CGSESSION):
            methods.append(("CGSession -suspend", [MAC_CGSESSION, "-suspend"]))
        if self.s.which("pmset"):
            methods.append(("pmset displaysleepnow", ["pmset", "displaysleepnow"]))
        return methods

    def lock_state(self):
        """Reads IOConsoleUsers[].CGSSessionScreenIsLocked from the IORegistry root."""
        out = self._ok(["ioreg", "-n", "Root", "-d1", "-a"])
        if not out:
            return None, None
        try:
            root = plistlib.loads(out.encode("utf-8"))
        except Exception:  # a plist that cannot be read tells us nothing
            return None, None
        if isinstance(root, list):
            root = root[0] if root else {}
        users = root.get("IOConsoleUsers") if isinstance(root, dict) else None
        if not isinstance(users, list) or not users:
            return None, None
        mine = [u for u in users if isinstance(u, dict) and self.s.uid is not None
                and u.get("kCGSSessionUserIDKey") == self.s.uid]
        if not mine:  # never answer with another user's session
            return None, None
        locked = any(u.get("CGSSessionScreenIsLocked") is True for u in mine)
        # switched away (fast user switching): no locked flag there does not mean somebody unlocked it
        if not locked and any(u.get("kCGSSessionOnConsoleKey") is False for u in mine):
            return None, None
        return locked, "IOConsoleUsers CGSSessionScreenIsLocked"

    def inhibit_argv(self, hold_lid=False):
        if not self.s.which("caffeinate"):
            return None
        return ["caffeinate", "-i", "-s", "-w", str(self.s.pid)]

    def battery(self):
        out = self._ok(["pmset", "-g", "batt"]) if self.s.which("pmset") else None
        if not out or "Now drawing from" not in out:
            return "unknown", None, None
        lines = [line for line in out.splitlines()
                 if "InternalBattery" in line and "present: false" not in line]
        if not lines:  # a desktop: only the power source, perhaps a UPS
            return "none", None, None
        found = [_PMSET_LEVEL.search(line) for line in lines]
        if not all(found):
            return "unknown", None, None
        percent = round(sum(int(m.group(1)) for m in found) / len(found))
        return "present", percent, any(m.group(2).strip() == "discharging" for m in found)

    def verify_inhibit(self, pid):
        if pid is None:
            return None
        out = self._ok(["pmset", "-g", "assertions"]) if self.s.which("pmset") else None
        if out is None:
            return None
        return any(m == str(pid) for m in re.findall(r"pid (\d+)\(caffeinate\)", out))

    def display_off_argv(self):
        if self.s.which("pmset"):
            return ["pmset", "displaysleepnow"], None
        return None, "pmset not found"

    def lid(self):
        code, out, _err = self.s.run(["ioreg", "-r", "-k", "AppleClamshellState", "-d", "1"], 5)
        if code != 0:
            return cap(None, False, None, "could not read the IORegistry", lid="unknown",
                       keep_running_with_lid_closed=None)
        if "AppleClamshellState" not in out:
            return cap(False, True, "ioreg AppleClamshellState", "no lid on this Mac", lid="absent",
                       keep_running_with_lid_closed=None)
        closed = _yes_no(out, "AppleClamshellState")
        sleeps = _yes_no(out, "AppleClamshellCausesSleep")
        note = ("closing the lid sleeps the Mac unless it is in clamshell mode (power, external "
                "display and an input device). AFKLocker cannot change that without administrator "
                "rights and never tries (no pmset disablesleep, no sudo).")
        if sleeps is not None:
            note += (" The system reports that closing the lid would %ssleep this Mac now "
                     "(AppleClamshellCausesSleep)." % ("" if sleeps else "not "))
        return cap(True, True, "ioreg AppleClamshellState", note, lid="present", lid_closed=closed,
                   keep_running_with_lid_closed=None if sleeps is None else not sleeps)

    def remote(self):
        if self.s.environ.get("SSH_CONNECTION") or self.s.environ.get("SSH_TTY"):
            return "yes", "SSH_CONNECTION", "this shell is an ssh session"
        return "unknown", None, "macOS has no public API to tell a screen-sharing session apart"

    def doctor(self):
        methods = self.lock_methods()
        verification_works = bool(self.s.which("ioreg"))
        cg = bool(self.s.exists(MAC_CGSESSION))
        lock = cap(bool(methods), verification_works,
                   ", ".join(m[0] for m in methods) if methods else None,
                   ("CGSession is present and will be tried first (reports say recent macOS versions "
                    "dropped it, so the request may do nothing); " if cg else
                    "CGSession not found; ")
                   + "pmset displaysleepnow locks only if the password is required immediately "
                     "after the display sleeps" if methods else "no lock command found")
        verification = cap(verification_works, verification_works,
                           "ioreg IOConsoleUsers CGSSessionScreenIsLocked" if verification_works else None,
                           "reads an undocumented IORegistry key (CGSSessionScreenIsLocked) that Apple "
                           "does not promise to keep; no answer is never treated as locked"
                           if verification_works else "ioreg not found")
        inhibit_ok = bool(self.s.which("caffeinate"))
        inhibit = cap(inhibit_ok, bool(inhibit_ok and self.s.which("pmset")),
                      "caffeinate -i -s -w <pid>" if inhibit_ok else None,
                      "-s holds off system sleep only on AC power" if inhibit_ok else "caffeinate not found")
        argv, why_not = self.display_off_argv()
        display = cap(bool(argv), False, "pmset displaysleepnow" if argv else None,
                      "requested only; it also locks only if a password is required immediately"
                      if argv else why_not)
        remote, method, note = self.remote()
        return {
            "platform": "macos",
            "supported": True,
            "session": {"ssh": remote == "yes"},
            "capabilities": {
                "lock": lock,
                "lock_verification": verification,
                "idle_sleep_inhibit": inhibit,
                "low_battery_release": self.battery_capability("pmset -g batt"),
                "lid": self.lid(),
                "display_off": display,
                "remote_session": cap(remote != "unknown", remote != "unknown", method, note, value=remote),
                "local_privacy_during_remote": cap(False, False, None, PRIVACY_NOTE),
            },
        }


def detect(system):
    family = system.os_family()
    if family == "linux":
        return Linux(system)
    if family == "macos":
        return Mac(system)
    if family == "windows":
        return WindowsPointer(system)
    return _Base(system)
