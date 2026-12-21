import json
import plistlib
import unittest

from fakes import Runner, fake_system, hint, linux_env, run_cli  # first: it sets sys.path
from afklocker.platforms import MAC_CGSESSION, detect

BUS = ["busctl", "get-property", "org.freedesktop.login1", "/org/freedesktop/login1",
       "org.freedesktop.login1.Manager"]
SYSTEMD = {"/run/systemd/system": ""}
LID_FILE = {"/proc/acpi/button/lid/LID0/state": "state:      open\n"}
NO_LID_INPUT = {"/proc/bus/input/devices": "N: Name=\"Power Button\"\n"}
LID_INPUT = {"/proc/bus/input/devices": "N: Name=\"Lid Switch\"\n"}
BASE_TOOLS = ("loginctl", "busctl", "systemd-inhibit")

# A read-only run may use these programs; anything that acts is a failure.
FORBIDDEN = ("lock-session", "dpms", "displaysleepnow", "-suspend", "caffeinate", "xdg-screensaver", "Lock")


def linux(env=None, tools=BASE_TOOLS, files=None, runner=None, **kw):
    runner = runner or Runner()
    return fake_system("linux", env=env, tools=tools, files=files, runner=runner, **kw)


def doctor(system):
    return detect(system).doctor()


class DoctorIsReadOnly(unittest.TestCase):
    def test_no_probe_acts(self):
        scenarios = [
            linux(linux_env("GNOME"), files=dict(SYSTEMD, **LID_FILE)),
            linux(linux_env("KDE", "x11"), tools=BASE_TOOLS + ("xset", "xdg-screensaver", "kscreen-doctor")),
            linux(linux_env("sway", "wayland")),
            fake_system("darwin", env={"USER": "me"}, tools=("ioreg", "pmset", "caffeinate"),
                        files={MAC_CGSESSION: ""}),
        ]
        for system in scenarios:
            doctor(system)
            for call in system.runner.calls:
                text = " ".join(call)
                for word in FORBIDDEN:
                    self.assertNotIn(word, text, call)
                if call[0] == "systemd-inhibit":
                    self.assertIn("--list", call)


class LinuxSessions(unittest.TestCase):
    def test_gnome_wayland_with_locked_hint(self):
        runner = Runner()
        hint(runner, "2", "no")
        runner.on(["loginctl", "show-session", "2", "-p", "Remote", "--value"], (0, "no\n", ""))
        system = linux(linux_env("ubuntu:GNOME"), files=dict(SYSTEMD, **NO_LID_INPUT), runner=runner)
        report = doctor(system)
        caps = report["capabilities"]
        self.assertEqual(report["session"]["desktop"], "gnome")
        self.assertTrue(caps["lock"]["available"])
        self.assertTrue(caps["lock"]["verifiable"])
        self.assertIn("loginctl lock-session", caps["lock"]["method"])
        self.assertIn("org.gnome.ScreenSaver.Lock", caps["lock"]["method"])
        self.assertTrue(caps["lock_verification"]["available"])
        self.assertTrue(caps["idle_sleep_inhibit"]["available"])
        self.assertFalse(caps["display_off"]["available"])
        self.assertIn("not forced", caps["display_off"]["note"])
        self.assertEqual(caps["remote_session"]["value"], "no")
        self.assertEqual(caps["lid"]["lid"], "absent")
        self.assertFalse(caps["local_privacy_during_remote"]["available"])
        self.assertEqual(caps["local_privacy_during_remote"]["note"], "not provided by AFKLocker")

    def test_gnome_lock_state_reads_the_hint_then_the_screensaver(self):
        runner = Runner()
        hint(runner, "2", "yes")
        adapter = detect(linux(linux_env("GNOME"), runner=runner))
        self.assertEqual(adapter.lock_state(), (True, "logind LockedHint"))
        # no logind answer: GetActive never confirms a lock; it can only refuse back
        runner2 = Runner()
        runner2.on(["busctl", "--user", "call", "org.gnome.ScreenSaver", "/org/gnome/ScreenSaver",
                    "org.gnome.ScreenSaver", "GetActive"], (0, "b true\n", ""))
        adapter2 = detect(linux(linux_env("GNOME"), runner=runner2))
        self.assertEqual(adapter2.lock_state(), (None, None))
        self.assertTrue(adapter2.maybe_locked())
        self.assertFalse(adapter.maybe_locked())

    def test_kde(self):
        runner = Runner()
        hint(runner, "2", "no")
        system = linux(linux_env("KDE", "wayland"), tools=BASE_TOOLS + ("kscreen-doctor",), runner=runner)
        adapter = detect(system)
        labels = [m[0] for m in adapter.lock_methods()]
        self.assertEqual(labels, ["loginctl lock-session", "org.freedesktop.ScreenSaver.Lock"])
        dbus = adapter.lock_methods()[1][1]
        self.assertIn("/ScreenSaver", dbus)
        self.assertEqual(adapter.display_off_argv()[0], ["kscreen-doctor", "--dpms", "off"])
        self.assertTrue(adapter.doctor()["capabilities"]["lock_verification"]["available"])

    def test_generic_x11(self):
        runner = Runner()
        hint(runner, "2", "no")
        system = linux(linux_env(None, "x11"), tools=BASE_TOOLS + ("xset", "xdg-screensaver"), runner=runner)
        adapter = detect(system)
        self.assertEqual(adapter.desktop, "unknown")
        labels = [m[0] for m in adapter.lock_methods()]
        self.assertEqual(labels, ["loginctl lock-session", "xdg-screensaver lock"])
        self.assertEqual(adapter.display_off_argv()[0], ["xset", "dpms", "force", "off"])
        caps = adapter.doctor()["capabilities"]
        self.assertIsNone(caps["lock_verification"]["available"])  # depends on the locker
        self.assertTrue(caps["display_off"]["available"])
        self.assertTrue(caps["display_off"]["verifiable"])

    def test_sway(self):
        runner = Runner()
        hint(runner, "2", "no")
        adapter = detect(linux(linux_env("sway", "wayland"), runner=runner))
        self.assertEqual(adapter.desktop, "wlroots")
        argv, why = adapter.display_off_argv()
        self.assertIsNone(argv)
        self.assertIn("wake", why)
        caps = adapter.doctor()["capabilities"]
        self.assertIsNone(caps["lock"]["available"])
        self.assertFalse(caps["lock"]["verifiable"])

    def test_headless_has_nothing_to_lock(self):
        for env in ({}, {"XDG_SESSION_TYPE": "tty", "XDG_SESSION_ID": "5"}):
            system = linux(dict(env, HOME="/h/u"), tools=("loginctl", "busctl"))
            adapter = detect(system)
            report = adapter.doctor()
            self.assertFalse(report["session"]["graphical"])
            self.assertEqual(adapter.lock_methods(), [])
            self.assertFalse(report["capabilities"]["lock"]["available"])
            self.assertFalse(report["capabilities"]["idle_sleep_inhibit"]["available"])  # no systemd dir

    def test_ssh_is_remote_and_not_graphical(self):
        runner = Runner()
        system = linux(linux_env("GNOME", "x11", SSH_CONNECTION="1.2.3.4 5 6.7.8.9 22"), runner=runner)
        adapter = detect(system)
        self.assertEqual(adapter.lock_methods(), [])
        caps = adapter.doctor()["capabilities"]
        self.assertEqual(caps["remote_session"]["value"], "yes")
        self.assertFalse(caps["lock"]["available"])

    def test_remote_from_logind(self):
        runner = Runner()
        runner.on(["loginctl", "show-session", "2", "-p", "Remote", "--value"], (0, "yes\n", ""))
        caps = doctor(linux(linux_env("GNOME"), runner=runner))["capabilities"]
        self.assertEqual(caps["remote_session"]["value"], "yes")
        self.assertIn("local session", caps["remote_session"]["note"])

    def test_session_found_through_the_users_display_session(self):
        runner = Runner()
        runner.on(["loginctl", "show-user", "1000", "-p", "Display", "--value"], (0, "c3\n", ""))
        hint(runner, "c3", "yes")
        env = {"XDG_SESSION_TYPE": "x11", "HOME": "/h/u"}
        adapter = detect(linux(env, runner=runner))
        self.assertEqual(adapter.lock_state(), (True, "logind LockedHint"))

    def test_no_answer_is_never_a_yes(self):
        adapter = detect(linux(linux_env("GNOME"), runner=Runner()))
        self.assertEqual(adapter.lock_state(), (None, None))


class LinuxLid(unittest.TestCase):
    def lid(self, files, policy=None, **kw):
        runner = Runner()
        for prop, value in (policy or {}).items():
            runner.on(BUS + [prop], (0, 's "%s"\n' % value, ""))
        system = linux(linux_env("GNOME"), files=dict(SYSTEMD, **files), runner=runner, **kw)
        return doctor(system)["capabilities"]["lid"]

    def test_laptop_that_suspends_on_close(self):
        lid = self.lid(LID_FILE, {"HandleLidSwitch": "suspend", "HandleLidSwitchExternalPower": "suspend"})
        self.assertEqual(lid["lid"], "present")
        self.assertIs(lid["keep_running_with_lid_closed"], False)
        self.assertIn("never changes it", lid["note"])

    def test_laptop_that_ignores_the_lid(self):
        lid = self.lid(LID_INPUT, {"HandleLidSwitch": "ignore", "HandleLidSwitchExternalPower": "lock"})
        self.assertEqual(lid["lid"], "present")
        self.assertIs(lid["keep_running_with_lid_closed"], True)

    def test_depends_on_power_source(self):
        lid = self.lid(LID_FILE, {"HandleLidSwitch": "suspend", "HandleLidSwitchExternalPower": "ignore"})
        self.assertIsNone(lid["keep_running_with_lid_closed"])

    def test_policy_unreadable(self):
        lid = self.lid(LID_FILE)
        self.assertEqual(lid["lid"], "present")
        self.assertIsNone(lid["keep_running_with_lid_closed"])
        self.assertFalse(lid["verifiable"])

    def test_desktop_without_a_lid(self):
        lid = self.lid(NO_LID_INPUT)
        self.assertEqual(lid["lid"], "absent")
        self.assertFalse(lid["available"])
        self.assertIn("no lid", lid["note"])

    def test_unknown_when_nothing_can_be_read(self):
        lid = self.lid({})
        self.assertEqual(lid["lid"], "unknown")
        self.assertIsNone(lid["available"])


def ioreg_root(users):
    return (0, plistlib.dumps([{"IOConsoleUsers": users}]).decode(), "") if users is not None else (0, plistlib.dumps([{}]).decode(), "")


class MacOS(unittest.TestCase):
    ROOT = ["ioreg", "-n", "Root", "-d1", "-a"]
    LID = ["ioreg", "-r", "-k", "AppleClamshellState", "-d", "1"]

    def mac(self, files=None, tools=("ioreg", "pmset", "caffeinate"), runner=None):
        return fake_system("darwin", env={"USER": "me"}, tools=tools, files=files or {},
                           runner=runner or Runner(), pid=77)

    def test_cgsession_preferred_and_pmset_fallback(self):
        adapter = detect(self.mac({MAC_CGSESSION: ""}))
        self.assertEqual([m[0] for m in adapter.lock_methods()], ["CGSession -suspend", "pmset displaysleepnow"])
        adapter = detect(self.mac())
        self.assertEqual([m[0] for m in adapter.lock_methods()], ["pmset displaysleepnow"])
        self.assertIn("password", adapter.doctor()["capabilities"]["lock"]["note"])

    def test_no_lock_command_at_all(self):
        adapter = detect(self.mac(tools=("ioreg",)))
        self.assertEqual(adapter.lock_methods(), [])
        self.assertFalse(adapter.doctor()["capabilities"]["lock"]["available"])

    def test_locked_and_unlocked_plist(self):
        runner = Runner()
        runner.on(self.ROOT, ioreg_root([{"kCGSSessionUserIDKey": 1000, "CGSSessionScreenIsLocked": True}]))
        self.assertEqual(detect(self.mac(runner=runner)).lock_state()[0], True)
        runner = Runner()
        runner.on(self.ROOT, ioreg_root([{"kCGSSessionUserIDKey": 1000}]))
        self.assertEqual(detect(self.mac(runner=runner)).lock_state()[0], False)
        # someone else's locked session does not count for me
        runner = Runner()
        runner.on(self.ROOT, ioreg_root([{"kCGSSessionUserIDKey": 1000},
                                         {"kCGSSessionUserIDKey": 501, "CGSSessionScreenIsLocked": True}]))
        self.assertEqual(detect(self.mac(runner=runner)).lock_state()[0], False)

    def test_no_session_of_mine_is_unknown_never_another_users_state(self):
        runner = Runner()
        runner.on(self.ROOT, ioreg_root([{"kCGSSessionUserIDKey": 501, "CGSSessionScreenIsLocked": True}]))
        self.assertEqual(detect(self.mac(runner=runner)).lock_state(), (None, None))

    def test_unreadable_plist_is_not_a_yes(self):
        for answer in ((0, "not a plist", ""), (1, "", "boom"), ioreg_root(None), ioreg_root([])):
            runner = Runner()
            runner.on(self.ROOT, answer)
            self.assertEqual(detect(self.mac(runner=runner)).lock_state(), (None, None))

    def test_laptop_and_desktop(self):
        runner = Runner()
        runner.on(self.LID, (0, '| "AppleClamshellState" = No\n', ""))
        lid = detect(self.mac(runner=runner)).doctor()["capabilities"]["lid"]
        self.assertEqual(lid["lid"], "present")
        self.assertIsNone(lid["keep_running_with_lid_closed"])
        self.assertIn("clamshell", lid["note"])
        self.assertIn("never tries", lid["note"])
        runner = Runner()
        runner.on(self.LID, (0, "", ""))
        lid = detect(self.mac(runner=runner)).doctor()["capabilities"]["lid"]
        self.assertEqual(lid["lid"], "absent")
        self.assertIn("no lid", lid["note"])

    def test_inhibitor_and_display(self):
        adapter = detect(self.mac())
        self.assertEqual(adapter.inhibit_argv(), ["caffeinate", "-i", "-s", "-w", "77"])
        self.assertEqual(adapter.display_off_argv()[0], ["pmset", "displaysleepnow"])
        caps = adapter.doctor()["capabilities"]
        self.assertFalse(caps["display_off"]["verifiable"])
        self.assertEqual(caps["remote_session"]["value"], "unknown")


SUPPLY = "/sys/class/power_supply"


def supply(name, **attrs):
    return {"%s/%s/%s" % (SUPPLY, name, key): "%s\n" % value for key, value in attrs.items()}


class LinuxBattery(unittest.TestCase):
    def battery(self, *supplies, exists=True):
        files = {SUPPLY: ""} if exists else {}
        for entry in supplies:
            files.update(entry)
        return detect(linux(linux_env("GNOME"), files=files)).battery()

    def test_one_battery(self):
        ac = supply("AC", type="Mains", online=0)
        bat = supply("BAT0", type="Battery", status="Discharging", capacity=9)
        self.assertEqual(self.battery(ac, bat), ("present", 9, True))
        bat = supply("BAT0", type="Battery", status="Charging", capacity=9)
        self.assertEqual(self.battery(bat), ("present", 9, False))

    def test_a_peripheral_battery_is_ignored(self):
        mouse = supply("hidpp_battery_0", type="Battery", scope="Device", status="Discharging", capacity=2)
        self.assertEqual(self.battery(mouse)[0], "none")
        bat = supply("BAT0", type="Battery", scope="System", status="Discharging", capacity=80)
        self.assertEqual(self.battery(mouse, bat), ("present", 80, True))

    def test_several_batteries_are_weighed_by_size(self):
        small = supply("BAT0", type="Battery", status="Unknown", capacity=0, energy_full=10000000)
        big = supply("BAT1", type="Battery", status="Discharging", capacity=50, energy_full=40000000)
        self.assertEqual(self.battery(small, big), ("present", 40, True))
        plain = supply("BAT0", type="Battery", status="Full", capacity=100)
        other = supply("BAT1", type="Battery", status="Discharging", capacity=10)
        self.assertEqual(self.battery(plain, other), ("present", 55, True))

    def test_an_empty_bay_is_skipped(self):
        bay = supply("BAT1", type="Battery", present=0)
        bat = supply("BAT0", type="Battery", status="Discharging", capacity=8)
        self.assertEqual(self.battery(bay, bat), ("present", 8, True))

    def test_missing_files_mean_unknown_never_low(self):
        for bat in (supply("BAT0", type="Battery", status="Discharging"),
                    supply("BAT0", type="Battery", status="Discharging", capacity="n/a"),
                    supply("BAT0", type="Battery", status="Discharging", capacity=-1)):
            self.assertEqual(self.battery(bat), ("unknown", None, None), bat)
        self.assertEqual(self.battery(supply("BAT0", type="Battery", capacity=5)), ("present", 5, None))

    def test_a_desktop_with_none_and_a_system_without_sysfs(self):
        self.assertEqual(self.battery(supply("AC", type="Mains", online=1))[0], "none")
        self.assertEqual(self.battery()[0], "none")
        self.assertEqual(self.battery(exists=False)[0], "unknown")

    def test_doctor_reports_it(self):
        files = dict(SYSTEMD, **supply("BAT0", type="Battery", status="Discharging", capacity=64))
        entry = doctor(linux(linux_env("GNOME"), files=files))["capabilities"]["low_battery_release"]
        self.assertEqual((entry["available"], entry["battery"], entry["percent"]), (True, "present", 64))
        self.assertIn("10%", entry["note"])
        no_systemd = supply("BAT0", type="Battery", status="Discharging", capacity=64)
        entry = doctor(linux(files=no_systemd))["capabilities"]["low_battery_release"]
        self.assertEqual((entry["available"], entry["percent"]), (False, 64))
        entry = doctor(linux(files={SUPPLY: ""}))["capabilities"]["low_battery_release"]
        self.assertEqual((entry["available"], entry["battery"]), (False, "absent"))
        entry = doctor(linux())["capabilities"]["low_battery_release"]
        self.assertEqual((entry["available"], entry["battery"]), (None, "unknown"))


class LinuxLidSwitches(unittest.TestCase):
    def lid(self, devices):
        files = {"/proc/bus/input/devices": devices}
        return doctor(linux(linux_env("GNOME"), files=files))["capabilities"]["lid"]

    def test_a_lid_switch_under_another_device_name(self):
        # many ARM laptops report the lid through gpio-keys: SW_LID is bit 0 of the switch bitmap
        lid = self.lid('N: Name="gpio-keys"\nB: EV=21\nB: SW=1\n')
        self.assertEqual(lid["lid"], "present")

    def test_other_switches_are_not_a_lid(self):
        lid = self.lid('N: Name="Headphone Jack"\nB: EV=21\nB: SW=d4\n\nN: Name="Tablet"\nB: SW=2\n')
        self.assertEqual(lid["lid"], "absent")


class MacBattery(unittest.TestCase):
    BATT = ["pmset", "-g", "batt"]

    def adapter(self, answer, tools=("ioreg", "pmset")):
        runner = Runner()
        runner.on(self.BATT, answer)
        return detect(fake_system("darwin", env={"USER": "me"}, tools=tools, runner=runner))

    def battery(self, text, source="Battery Power"):
        return self.adapter((0, "Now drawing from '%s'\n%s" % (source, text), "")).battery()

    def test_parsing(self):
        line = " -InternalBattery-0 (id=1234)\t%d%%; %s; 0:20 remaining present: true\n"
        self.assertEqual(self.battery(line % (8, "discharging")), ("present", 8, True))
        self.assertEqual(self.battery(line % (8, "charging"), "AC Power"), ("present", 8, False))
        self.assertEqual(self.battery(line % (80, "AC attached"), "AC Power"), ("present", 80, False))
        self.assertEqual(self.battery(" -InternalBattery-0\t9%; discharging; (no estimate)\n"),
                         ("present", 9, True))

    def test_no_battery_and_unreadable(self):
        self.assertEqual(self.battery("", "AC Power")[0], "none")
        self.assertEqual(self.battery(" -Some UPS (id=1)\t3%; discharging; present: true\n", "UPS Power")[0], "none")
        self.assertEqual(self.battery(" -InternalBattery-0\t(removed) present: true\n")[0], "unknown")
        self.assertEqual(self.adapter((1, "", "boom")).battery()[0], "unknown")
        self.assertEqual(self.adapter((0, "something else\n", "")).battery()[0], "unknown")
        self.assertEqual(self.adapter((0, "", ""), tools=("ioreg",)).battery()[0], "unknown")


class MacClamshell(unittest.TestCase):
    LID = ["ioreg", "-r", "-k", "AppleClamshellState", "-d", "1"]

    def lid(self, text):
        runner = Runner()
        runner.on(self.LID, (0, text, ""))
        system = fake_system("darwin", env={"USER": "me"}, tools=("ioreg",), runner=runner)
        return detect(system).doctor()["capabilities"]["lid"]

    def test_only_what_the_system_reports(self):
        lid = self.lid('  "AppleClamshellState" = Yes\n  "AppleClamshellCausesSleep" = No\n')
        self.assertIs(lid["lid_closed"], True)
        self.assertIs(lid["keep_running_with_lid_closed"], True)
        lid = self.lid('  "AppleClamshellState" = No\n  "AppleClamshellCausesSleep" = Yes\n')
        self.assertIs(lid["lid_closed"], False)
        self.assertIs(lid["keep_running_with_lid_closed"], False)
        lid = self.lid('  "AppleClamshellState" = No\n')
        self.assertIsNone(lid["keep_running_with_lid_closed"])


class MacFastUserSwitching(unittest.TestCase):
    ROOT = ["ioreg", "-n", "Root", "-d1", "-a"]

    def state(self, user):
        runner = Runner()
        runner.on(self.ROOT, ioreg_root([dict({"kCGSSessionUserIDKey": 1000}, **user)]))
        return detect(fake_system("darwin", env={"USER": "me"}, tools=("ioreg",), runner=runner)).lock_state()

    def test_a_session_off_the_console_is_never_reported_unlocked(self):
        self.assertEqual(self.state({"kCGSSessionOnConsoleKey": False}), (None, None))
        self.assertEqual(self.state({"kCGSSessionOnConsoleKey": False, "CGSSessionScreenIsLocked": True})[0], True)
        self.assertEqual(self.state({"kCGSSessionOnConsoleKey": True})[0], False)


class OtherSystems(unittest.TestCase):
    def test_windows_points_to_the_app(self):
        system = fake_system("win32")
        code, out, err = run_cli(["doctor", "--json"], system)
        self.assertEqual(code, 0)
        report = json.loads(out)
        self.assertEqual(report["platform"], "windows")
        self.assertIn("AFKLocker app", report["note"])
        self.assertEqual(system.runner.calls, [])
        code, out, err = run_cli(["lock"], system)
        self.assertEqual(code, 1)
        self.assertEqual(system.runner.calls, [])


if __name__ == "__main__":
    unittest.main()
