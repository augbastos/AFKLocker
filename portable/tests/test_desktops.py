"""What GNOME and KDE Plasma change: the second hold, the lid, and `back` from outside the desktop."""
import unittest

from fakes import Clock, Proc, Runner, SpyPresence, fake_system, hint, linux_env, run_cli  # first: it sets sys.path
from afklocker.platforms import detect

SYSTEMD = {"/run/systemd/system": ""}
LID = {"/proc/acpi/button/lid/LID0/state": "state:      open\n"}
TOOLS = ("loginctl", "busctl", "systemd-inhibit", "gnome-session-inhibit")
LIST = ["systemd-inhibit", "--list", "--no-pager"]
ROW = "WHO UID USER PID COMM WHAT WHY MODE\nAFKLocker 1000 me 5151 systemd-inhibit idle:sleep why block\n"
SESSION_MANAGER = ["org.gnome.SessionManager", "/org/gnome/SessionManager", "org.gnome.SessionManager"]
IS_INHIBITED = ["busctl", "--user", "call"] + SESSION_MANAGER + ["IsInhibited", "u", "4"]
BUS = ["busctl", "get-property", "org.freedesktop.login1", "/org/freedesktop/login1",
       "org.freedesktop.login1.Manager"]


def locked_session(desktop="GNOME", tools=TOOLS, inhibited="b true\n", ends=None):
    """A session that locks when asked and unlocks 60 s later. `ends` maps a program to its Proc."""
    clock = Clock()
    runner = Runner()
    asked = []

    def lock():
        asked.append(clock.now)
        return 0, "", ""

    runner.on(["loginctl", "lock-session", "2"], lock)
    hint(runner, "2", lambda: (0, "yes\n" if asked and clock.now < asked[0] + 60 else "no\n", ""))
    runner.on(LIST, (0, ROW, ""))
    runner.on(IS_INHIBITED, (0, inhibited, ""))
    procs = []

    def spawn(argv):
        proc = (ends or {}).get(argv[0], Proc)(clock)
        proc.argv = argv
        procs.append(proc)
        return proc

    system = fake_system("linux", env=linux_env(desktop), tools=tools, files=dict(SYSTEMD),
                         runner=runner, clock=clock, spawn=spawn)
    return system, procs


def keep_awake(system, *extra):
    return run_cli(["lock", "--keep-awake"] + list(extra), system, SpyPresence())


class GnomeHold(unittest.TestCase):
    def test_both_holds_are_taken_and_given_back(self):
        system, procs = locked_session()
        code, out, err = keep_awake(system)
        self.assertEqual((code, err), (0, ""))
        self.assertEqual([p.argv[0] for p in procs], ["systemd-inhibit", "gnome-session-inhibit"])
        argv = procs[1].argv
        self.assertEqual(argv[argv.index("--inhibit") + 1], "suspend")
        self.assertEqual(argv[-1], "4242")  # tied to this process
        self.assertIn("keep-awake: held", out)
        self.assertTrue(all(p.terminated for p in procs))

    def test_without_the_program_it_warns_and_does_not_say_held(self):
        system, procs = locked_session(tools=TOOLS[:-1])
        code, out, err = keep_awake(system)
        self.assertEqual((code, len(procs)), (0, 1))
        self.assertNotIn("held (", out)
        self.assertIn("GNOME's automatic suspend is not confirmed held off", err)
        self.assertIn("not found", err)

    def test_not_confirmed_by_the_session_manager_is_not_held(self):
        system, procs = locked_session(inhibited="b false\n")
        code, out, err = keep_awake(system)
        self.assertNotIn("held (", out)
        self.assertIn("may still suspend", err)

    def test_a_gnome_hold_that_ends_at_once_is_not_held(self):
        system, procs = locked_session(ends={"gnome-session-inhibit": lambda c: Proc(c, exit_code=1)})
        code, out, err = keep_awake(system)
        self.assertNotIn("held (", out)
        self.assertIn("may still suspend", err)
        self.assertTrue(procs[0].terminated)  # the logind hold still ran until the unlock

    def test_a_refused_logind_hold_gives_the_gnome_one_back(self):
        system, procs = locked_session(ends={"systemd-inhibit": lambda c: Proc(c, exit_code=1)})
        code, out, err = keep_awake(system)
        self.assertIn("it is not held", err)
        self.assertTrue(procs[1].terminated)

    def test_a_gnome_hold_that_dies_later_ends_both_and_says_so(self):
        system, procs = locked_session(ends={"gnome-session-inhibit": lambda c: Proc(c, dies_at=c.now + 20)})
        code, out, err = keep_awake(system)
        self.assertIn("the keep-awake inhibitor ended", err)
        self.assertTrue(procs[0].terminated)

    def test_confirmed_through_gdbus(self):
        system, procs = locked_session(tools=("loginctl", "gdbus", "systemd-inhibit", "gnome-session-inhibit"))
        system.runner.on(["gdbus", "call", "--session", "--dest", SESSION_MANAGER[0], "--object-path",
                          SESSION_MANAGER[1], "--method", SESSION_MANAGER[2] + ".IsInhibited", "4"],
                         (0, "(true,)\n", ""))
        code, out, err = keep_awake(system)
        self.assertIn("keep-awake: held", out)

    def test_other_desktops_take_one_hold(self):
        system, procs = locked_session("sway")
        code, out, err = keep_awake(system)
        self.assertEqual((len(procs), err), (1, ""))

    def test_doctor_says_when_gnome_suspend_is_not_covered(self):
        system, procs = locked_session(tools=TOOLS[:-1])
        note = detect(system).doctor()["capabilities"]["idle_sleep_inhibit"]["note"]
        self.assertIn("may still suspend", note)


class Kde(unittest.TestCase):
    def test_hold_lid_says_it_has_no_effect(self):
        system, procs = locked_session("KDE")
        code, out, err = keep_awake(system, "--hold-lid")
        self.assertIn("--hold-lid has no effect on KDE Plasma", err)
        self.assertEqual(procs[0].argv[1], "--what=idle:sleep")

    def test_doctor_does_not_answer_the_lid_from_the_logind_policy(self):
        runner = Runner()
        for prop in ("HandleLidSwitch", "HandleLidSwitchExternalPower"):
            runner.on(BUS + [prop], (0, 's "ignore"\n', ""))
        system = fake_system("linux", env=linux_env("KDE"), tools=TOOLS, files=dict(LID), runner=runner)
        lid = detect(system).doctor()["capabilities"]["lid"]
        self.assertIsNone(lid["keep_running_with_lid_closed"])
        self.assertIn("--hold-lid has no effect", lid["note"])


class LidPolicy(unittest.TestCase):
    def test_an_unset_external_power_action_follows_the_other(self):
        for action, expected in (("ignore", True), ("suspend", False)):
            runner = Runner()
            runner.on(BUS + ["HandleLidSwitch"], (0, 's "%s"\n' % action, ""))
            runner.on(BUS + ["HandleLidSwitchExternalPower"], (0, 's ""\n', ""))
            system = fake_system("linux", env=linux_env("GNOME"), tools=TOOLS, files=dict(LID),
                                 runner=runner)
            lid = detect(system).doctor()["capabilities"]["lid"]
            self.assertIs(lid["keep_running_with_lid_closed"], expected, action)


class BackFromOutsideTheDesktop(unittest.TestCase):
    def back(self, desktop_locked, env):
        runner = Runner()
        hint(runner, "c7", "no")
        hint(runner, "2", desktop_locked)
        runner.on(["loginctl", "show-user", "1000", "-p", "Display", "--value"], (0, "2\n", ""))
        system = fake_system("linux", env=env, tools=TOOLS, runner=runner)
        spy = SpyPresence()
        return run_cli(["back"], system, spy) + (spy.log,)

    SSH = {"XDG_SESSION_ID": "c7", "XDG_SESSION_TYPE": "tty", "SSH_CONNECTION": "a b c d"}
    CONSOLE = {"XDG_SESSION_ID": "c7", "XDG_SESSION_TYPE": "tty"}

    def test_refused_while_the_desktop_is_locked(self):
        for env in (self.SSH, self.CONSOLE):
            code, out, err, log = self.back("yes", env)
            self.assertEqual((code, log), (4, []), env)
            self.assertIn("desktop session is verified locked", err)

    def test_allowed_while_the_desktop_is_unlocked(self):
        code, out, err, log = self.back("no", self.SSH)
        self.assertEqual((code, log), (0, ["back"]))


if __name__ == "__main__":
    unittest.main()
