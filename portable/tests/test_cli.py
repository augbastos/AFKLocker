import json
import os
import plistlib
import random
import tempfile
import unittest

from fakes import Clock, Proc, Runner, SpyPresence, fake_system, hint, linux_env, run_cli
from afklocker import presence as P
from afklocker.platforms import MAC_CGSESSION

TOOLS = ("loginctl", "busctl", "systemd-inhibit", "gnome-session-inhibit", "xset")
SYSTEMD = {"/run/systemd/system": ""}
LOCK = ["loginctl", "lock-session", "2"]
LIST = ["systemd-inhibit", "--list", "--no-pager"]
GNOME_LOCK = ["busctl", "--user", "call", "org.gnome.ScreenSaver", "/org/gnome/ScreenSaver",
              "org.gnome.ScreenSaver", "Lock"]
HINT = ["loginctl", "show-session", "2", "-p", "LockedHint", "--value"]
SECRET = "SECRET-TOKEN-do-not-print"


class World:
    """A pretend session: locks `latency` seconds after the request, unlocks `unlock_after` later."""

    def __init__(self, clock, latency=0.0, unlock_after=None, never=False):
        self.clock, self.latency, self.unlock_after, self.never = clock, latency, unlock_after, never
        self.requested_at = None
        self.requests = 0

    def request(self):
        self.requests += 1
        if self.requested_at is None:
            self.requested_at = self.clock.now
        return 0, "", ""

    def locked(self):
        if self.never or self.requested_at is None:
            return False
        start = self.requested_at + self.latency
        if self.clock.now < start:
            return False
        return self.unlock_after is None or self.clock.now < start + self.unlock_after


def gnome(latency=0.0, unlock_after=None, never=False, tools=TOOLS, session_type="x11", files=None,
          spawn_error=None, proc_factory=None):
    clock = Clock()
    world = World(clock, latency, unlock_after, never)
    runner = Runner()
    runner.on(LOCK, world.request)
    runner.on(GNOME_LOCK, world.request)
    runner.on(["xdg-screensaver", "lock"], world.request)
    hint(runner, "2", lambda: (0, ("yes" if world.locked() else "no") + "\n", ""))
    runner.on(LIST, (0, "WHO UID USER PID COMM WHAT WHY MODE\nAFKLocker 1000 me 5151 systemd-inhibit idle:sleep why block\n", ""))
    runner.on(["busctl", "--user", "call", "org.gnome.SessionManager", "/org/gnome/SessionManager",
               "org.gnome.SessionManager", "IsInhibited", "u", "4"], (0, "b true\n", ""))
    procs = []

    def spawn(argv):
        if spawn_error:
            raise spawn_error
        proc = proc_factory(clock) if proc_factory else Proc(clock)
        proc.argv = argv
        procs.append(proc)
        return proc

    env = linux_env("GNOME", session_type, OP_SERVICE_ACCOUNT_TOKEN=SECRET)
    system = fake_system("linux", env=env, tools=tools, files=dict(SYSTEMD, **(files or {})),
                         runner=runner, clock=clock, spawn=spawn)
    return system, world, procs


class LockCommand(unittest.TestCase):
    def test_confirmed_lock_without_flags_does_nothing_else(self):
        system, world, procs = gnome()
        spy = SpyPresence()
        code, out, err = run_cli(["lock"], system, spy)
        self.assertEqual(code, 0)
        self.assertIn("lock: confirmed (logind LockedHint)", out)
        self.assertEqual(spy.log, [])
        self.assertEqual(procs, [])
        self.assertNotIn(("xset", "dpms", "force", "off"), system.runner.calls)
        self.assertIn("A blank screen is not protection", out)
        self.assertIn("not provided by AFKLocker", out)

    def test_confirmation_polled_until_it_arrives(self):
        system, world, procs = gnome(latency=3.0)
        code, out, err = run_cli(["lock", "--signal-afkswitch"], system, SpyPresence())
        self.assertEqual(code, 0)
        self.assertIn("confirmed", out)

    def test_not_confirmed_signals_nothing_and_exits_3(self):
        system, world, procs = gnome(never=True)
        spy = SpyPresence()
        code, out, err = run_cli(["lock", "--signal-afkswitch", "--keep-awake", "--display-off"], system, spy)
        self.assertEqual(code, 3)
        self.assertIn("lock requested but not confirmed; nothing signalled", err)
        self.assertNotIn("confirmed (", out)
        self.assertEqual(spy.log, [])
        self.assertEqual(procs, [])
        self.assertNotIn(("xset", "dpms", "force", "off"), system.runner.calls)
        self.assertGreaterEqual(system.clock.now - 1000.0, 9.0)  # waited about the timeout

    def test_timeout_flag(self):
        system, world, procs = gnome(never=True)
        code, out, err = run_cli(["lock", "--timeout", "2"], system)
        self.assertEqual(code, 3)
        self.assertLess(system.clock.now - 1000.0, 5.0)

    def test_no_state_reader_means_not_confirmed(self):
        # a desktop that gives no lock state: the request goes out, nothing can confirm it
        runner = Runner()
        runner.on(["loginctl", "lock-session", "2"], (0, "", ""))
        system = fake_system("linux", env=linux_env("sway", "wayland"), tools=("loginctl",),
                             runner=runner, files=SYSTEMD)
        spy = SpyPresence()
        code, out, err = run_cli(["lock", "--signal-afkswitch"], system, spy)
        self.assertEqual(code, 3)
        self.assertEqual(spy.log, [])

    def test_request_that_cannot_run_is_not_confirmed(self):
        system, world, procs = gnome()
        for argv in (LOCK, GNOME_LOCK, ["xdg-screensaver", "lock"]):
            system.runner.on(argv, (1, "", "no listener"))
        code, out, err = run_cli(["lock"], system)
        self.assertEqual(code, 3)
        self.assertIn("could not be requested; nothing signalled", err)

    def test_falls_back_to_the_next_method(self):
        system, world, procs = gnome()
        system.runner.on(LOCK, (1, "", "no listener"))
        code, out, err = run_cli(["lock"], system)
        self.assertEqual(code, 0)
        self.assertIn("requested with org.gnome.ScreenSaver.Lock", out)

    def test_headless_and_ssh_never_run_a_lock_command(self):
        for env in ({"XDG_SESSION_TYPE": "tty", "XDG_SESSION_ID": "9", "HOME": "/h"},
                    linux_env("GNOME", "x11", SSH_CONNECTION="a b c d")):
            runner = Runner()
            system = fake_system("linux", env=env, tools=("loginctl", "busctl"), runner=runner, files=SYSTEMD)
            spy = SpyPresence()
            code, out, err = run_cli(["lock", "--signal-afkswitch"], system, spy)
            self.assertEqual(code, 3)
            self.assertIn("no lock method", err)
            self.assertEqual(spy.log, [])
            self.assertFalse([c for c in runner.calls if "lock-session" in c or "Lock" in c])

    def test_bad_arguments(self):
        system, *_ = gnome()
        self.assertEqual(run_cli(["frobnicate"], system)[0], 2)
        self.assertEqual(run_cli(["lock", "--timeout", "0"], system)[0], 2)
        for bad in ("nan", "inf", "-inf"):
            self.assertEqual(run_cli(["lock", "--timeout", bad], system)[0], 2, bad)
        self.assertEqual(run_cli(["lock", "--timeout", "abc"], system)[0], 2)
        self.assertEqual(run_cli([], system)[0], 2)


class Integrations(unittest.TestCase):
    def test_afkswitch_absent_lock_still_succeeds(self):
        with tempfile.TemporaryDirectory() as root:
            system, world, procs = gnome()
            system.environ["AFKSWITCH_STATE_DIR"] = os.path.join(root, "missing")
            system.environ["HOME"] = root
            code, out, err = run_cli(["lock", "--signal-afkswitch"], system)
            self.assertEqual(code, 0)
            self.assertIn("lock: confirmed", out)
            self.assertIn("AFKSwitch not found; nothing signalled", out)
            self.assertFalse(os.path.exists(os.path.join(root, "missing")))

    def test_bad_state_dir_override_is_reported_and_lock_stands(self):
        system, world, procs = gnome()
        system.environ["AFKSWITCH_STATE_DIR"] = "relative/dir"
        code, out, err = run_cli(["lock", "--signal-afkswitch"], system)
        self.assertEqual(code, 0)
        self.assertIn("lock: confirmed", out)
        self.assertIn("must be an absolute path", err)

    def test_presence_write_failure_lock_still_reported(self):
        with tempfile.TemporaryDirectory() as root:
            folder = os.path.join(root, "s")
            os.makedirs(folder)

            def broken(src, dst):
                raise OSError(28, "No space left on device")
            system, world, procs = gnome()
            presence = P.Presence(folder, os.path.join(root, "c", "claim.json"), replace=broken,
                                  monotonic=system.monotonic, sleep=system.sleep)
            code, out, err = run_cli(["lock", "--signal-afkswitch"], system, presence)
            self.assertEqual(code, 0)
            self.assertIn("lock: confirmed", out)
            self.assertIn("presence not signalled: No space left on device", err)
            self.assertIn("The lock is unaffected", err)
            self.assertFalse(os.path.exists(os.path.join(folder, "state.json")))

    def test_a_presence_writer_that_raises_cannot_hide_the_lock(self):
        system, world, procs = gnome()
        code, out, err = run_cli(["lock", "--signal-afkswitch"], system,
                                 SpyPresence(away_result=RuntimeError("x")))
        self.assertEqual(code, 0)
        self.assertIn("lock: confirmed", out)
        self.assertIn("The lock is unaffected", err)

    def test_signal_is_opt_in(self):
        system, world, procs = gnome(unlock_after=10)
        spy = SpyPresence()
        run_cli(["lock", "--keep-awake", "--display-off"], system, spy)
        self.assertEqual(spy.log, [])

    def test_signal_after_confirmation_only(self):
        system, world, procs = gnome()
        spy = SpyPresence()
        code, out, err = run_cli(["lock", "--signal-afkswitch"], system, spy)
        self.assertEqual(spy.log, ["away"])
        self.assertIn("presence: AFKSwitch marked away", out)


class KeepAwake(unittest.TestCase):
    def test_hold_until_unlock_after_20_simulated_hours(self):
        system, world, procs = gnome(unlock_after=20 * 3600)
        spy = SpyPresence()
        code, out, err = run_cli(["lock", "--signal-afkswitch", "--keep-awake"], system, spy)
        self.assertEqual(code, 0)
        self.assertEqual(len(procs), 2)  # logind's hold and GNOME's
        self.assertTrue(all(p.terminated for p in procs))
        self.assertGreaterEqual(system.clock.now - 1000.0, 20 * 3600)
        self.assertLess(system.clock.now - 1000.0, 20 * 3600 + 30)
        self.assertIn("keep-awake: held (the system lists the inhibitor)", out)
        self.assertIn("unlocked: keep-awake released", out)
        self.assertIn("Run 'back'", out)
        self.assertEqual(spy.log, ["away"])  # never back by itself
        argv = procs[0].argv
        self.assertEqual(argv[:2], ["systemd-inhibit", "--what=idle:sleep"])
        self.assertIn("--who=AFKLocker", argv)
        self.assertIn("--mode=block", argv)
        self.assertEqual(argv[-1], "4242")  # tied to this process

    def test_inhibitor_that_cannot_start_does_not_touch_the_lock(self):
        system, world, procs = gnome(spawn_error=OSError(2, "No such file"))
        spy = SpyPresence()
        code, out, err = run_cli(["lock", "--signal-afkswitch", "--keep-awake"], system, spy)
        self.assertEqual(code, 0)
        self.assertIn("lock: confirmed", out)
        self.assertEqual(spy.log, ["away"])
        self.assertIn("keep-awake could not start", err)
        self.assertLess(system.clock.now - 1000.0, 5.0)  # no hold loop without an inhibitor

    def test_inhibitor_that_exits_at_once_is_reported_as_not_held(self):
        created = []

        def factory(clock):
            created.append(1)
            return Proc(clock, exit_code=1)
        system, world, procs = gnome(proc_factory=factory)
        code, out, err = run_cli(["lock", "--keep-awake", "--hold-lid"], system)
        self.assertEqual(code, 0)
        self.assertIn("not held", err)
        self.assertIn("lock: confirmed", out)
        self.assertIn("--what=idle:sleep:handle-lid-switch", procs[0].argv)

    def test_inhibitor_dying_midway_is_reported(self):
        system, world, procs = gnome(proc_factory=lambda clock: Proc(clock, dies_at=clock.now + 100))
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertEqual(code, 0)
        self.assertIn("the keep-awake inhibitor ended", err)

    def test_not_listed_is_a_warning_not_a_claim(self):
        system, world, procs = gnome(unlock_after=60)
        system.runner.on(LIST, (0, "no inhibitors\n", ""))
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertIn("does not list it", err)
        self.assertNotIn("keep-awake: held", out)

    def test_another_afklocker_inhibitor_is_not_ours(self):
        system, world, procs = gnome(unlock_after=60)
        system.runner.on(LIST, (0, "WHO UID USER PID COMM WHAT WHY MODE\n"
                                   "AFKLocker 1000 me 9999 systemd-inhibit idle:sleep why block\n", ""))
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertIn("does not list it", err)
        self.assertNotIn("keep-awake: held", out)

    def test_no_systemd_no_keep_awake(self):
        system, world, procs = gnome(tools=("loginctl", "busctl"))
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertEqual(code, 0)
        self.assertEqual(procs, [])
        self.assertIn("keep-awake is not available here", err)

    def test_lock_state_unreadable_midway_keeps_holding_and_says_so(self):
        system, world, procs = gnome()
        reads = {"n": 0}

        def flaky():
            reads["n"] += 1
            if reads["n"] <= 2:
                return 0, "yes\n", ""
            if reads["n"] <= 5:
                return 1, "", "bus gone"
            return 0, "no\n", ""
        system.runner.on(HINT, flaky)
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertEqual(code, 0)
        self.assertIn("cannot be read now; still holding", err)
        self.assertIn("unlocked", out)

    def test_interrupt_releases(self):
        system, world, procs = gnome()
        original = system.sleep
        state = {"n": 0}

        def sleeper(seconds):
            state["n"] += 1
            if state["n"] > 4 and seconds == 5:
                raise KeyboardInterrupt
            original(seconds)
        system.sleep = sleeper
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertEqual(code, 0)
        self.assertTrue(procs[0].terminated)
        self.assertIn("interrupted", out)


def battery(system, percent, status="Discharging"):
    """Give the pretend machine a battery; call again to change it."""
    folder = "/sys/class/power_supply/BAT0/"
    files = {"/sys/class/power_supply": "", folder + "type": "Battery",
             folder + "status": status, folder + "capacity": str(percent)}
    system.files.update(files)


def at(system, seconds, action):
    """Run `action` once, inside the first sleep that reaches `seconds` after the start."""
    original = system.sleep
    due = system.clock.now + seconds
    done = []

    def sleep(length):
        original(length)
        if not done and system.clock.now >= due:
            done.append(1)
            action()
    system.sleep = sleep


class LowBattery(unittest.TestCase):
    def test_released_once_when_discharging_at_ten_percent(self):
        system, world, procs = gnome(unlock_after=5000)
        battery(system, 50)
        at(system, 1000, lambda: battery(system, 10))
        code, out, err = run_cli(["lock", "--signal-afkswitch", "--keep-awake"], system, SpyPresence())
        self.assertEqual(code, 0)
        self.assertTrue(procs[0].terminated)
        self.assertEqual(out.count("keep-awake released"), 1)
        self.assertIn("battery at 10%", out)
        self.assertIn("The session is locked", out)
        self.assertIn("Run 'back'", out)
        self.assertLess(system.clock.now - 1000.0, 1020)  # the hold ended, long before the unlock

    def test_held_on_external_power_at_a_low_level(self):
        system, world, procs = gnome(unlock_after=600)
        battery(system, 3, "Charging")
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertNotIn("battery at", out + err)
        self.assertIn("unlocked: keep-awake released", out)

    def test_not_taken_when_already_low(self):
        system, world, procs = gnome()
        battery(system, 4)
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertEqual((code, procs), (0, []))
        self.assertIn("lock: confirmed", out)
        self.assertIn("keep-awake not taken", err)

    def test_an_unreadable_battery_never_releases(self):
        system, world, procs = gnome(unlock_after=600)
        battery(system, "?")
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertEqual(code, 0)
        self.assertIn("unlocked: keep-awake released", out)

    def test_released_even_while_the_lock_state_cannot_be_read(self):
        system, world, procs = gnome()
        battery(system, 50)

        def break_and_drain():
            system.runner.on(HINT, (1, "", "bus gone"))
            battery(system, 7)
        at(system, 100, break_and_drain)
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertTrue(procs[0].terminated)
        self.assertIn("lock state cannot be read", out + err)


class SuspendDuringHold(unittest.TestCase):
    def test_a_clock_jump_of_a_night_keeps_the_hold(self):
        system, world, procs = gnome(unlock_after=10 * 3600)

        def night():
            system.clock.now += 8 * 3600
        at(system, 60, night)
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertEqual(code, 0)
        self.assertEqual(err, "")
        self.assertIn("unlocked: keep-awake released", out)

    def test_inhibitor_gone_after_resume_and_already_unlocked(self):
        system, world, procs = gnome(unlock_after=50)

        def resume():
            system.clock.now += 3600
            procs[0].code = 1
        at(system, 20, resume)
        code, out, err = run_cli(["lock", "--signal-afkswitch", "--keep-awake"], system, SpyPresence())
        self.assertEqual(code, 0)
        self.assertIn("inhibitor ended", err)
        self.assertNotIn("may still be locked", err)
        self.assertIn("Run 'back'", err)


class Concurrent(unittest.TestCase):
    """Two commands at once: the second runs in the middle of the first (injected)."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.folder = os.path.join(self.tmp.name, "s")
        os.makedirs(self.folder)

    def presence(self, system):
        return P.Presence(self.folder, os.path.join(self.tmp.name, "c", "claim.json"),
                          monotonic=system.monotonic, sleep=system.sleep)

    def state(self):
        with open(os.path.join(self.folder, "state.json")) as handle:
            return json.load(handle)

    def test_back_cannot_overtake_a_lock_that_is_confirmed_meanwhile(self):
        system, world, procs = gnome()
        first = self.presence(system)
        self.assertEqual(run_cli(["lock", "--signal-afkswitch"], system, first)[0], 0)
        world.requested_at = None  # unlocked again; now `back` starts, and a new lock overtakes it
        back = self.presence(system)
        take = back._take_lock

        def lock_first():
            self.assertEqual(run_cli(["lock", "--signal-afkswitch"], system, self.presence(system))[0], 0)
            return take()
        back._take_lock = lock_first
        code, out, err = run_cli(["back"], system, back)
        self.assertEqual(code, 4)
        self.assertIn("back refused", err)
        self.assertEqual(self.state()["status"], "afk")

    def test_unlocked_and_back_before_presence_could_be_written(self):
        system, world, procs = gnome()
        presence = self.presence(system)
        take = presence._take_lock

        def unlock_first():  # e.g. another writer held the state for a few seconds
            world.requested_at = None
            return take()
        presence._take_lock = unlock_first
        code, out, err = run_cli(["lock", "--signal-afkswitch"], system, presence)
        self.assertEqual(code, 0)
        self.assertIn("unlocked before presence", err)
        self.assertFalse(os.path.exists(os.path.join(self.folder, "state.json")))

    def test_back_while_lock_is_still_waiting_does_not_cancel_that_lock(self):
        system, world, procs = gnome(latency=3.0)
        seen = []
        at(system, 1, lambda: seen.append(run_cli(["back"], system, self.presence(system))))
        code, out, err = run_cli(["lock", "--signal-afkswitch"], system, self.presence(system))
        self.assertEqual((code, seen[0][0]), (0, 0))
        self.assertIn("did not mark you away", seen[0][1])
        self.assertEqual(self.state()["status"], "afk")


class DisplayOff(unittest.TestCase):
    def test_x11_requested_and_verified(self):
        system, world, procs = gnome()
        system.runner.on(["xset", "dpms", "force", "off"], (0, "", ""))
        system.runner.on(["xset", "q"], (0, "DPMS is Enabled\n  Monitor is Off\n", ""))
        code, out, err = run_cli(["lock", "--display-off"], system)
        self.assertEqual(code, 0)
        self.assertIn("display-off: confirmed off", out)

    def test_x11_still_on_is_said_so(self):
        system, world, procs = gnome()
        system.runner.on(["xset", "dpms", "force", "off"], (0, "", ""))
        system.runner.on(["xset", "q"], (0, "  Monitor is On\n", ""))
        code, out, err = run_cli(["lock", "--display-off"], system)
        self.assertIn("the display still reports on", out)

    def test_request_failure_never_undoes_the_lock(self):
        system, world, procs = gnome()
        system.runner.on(["xset", "dpms", "force", "off"], (1, "", "cannot open display"))
        spy = SpyPresence()
        code, out, err = run_cli(["lock", "--signal-afkswitch", "--display-off"], system, spy)
        self.assertEqual(code, 0)
        self.assertIn("lock: confirmed", out)
        self.assertIn("display-off request failed", err)
        self.assertEqual(spy.log, ["away"])

    def test_wayland_gnome_is_not_forced(self):
        system, world, procs = gnome(session_type="wayland")
        code, out, err = run_cli(["lock", "--display-off"], system)
        self.assertEqual(code, 0)
        self.assertIn("display-off: not requested", out)
        self.assertFalse([c for c in system.runner.calls if "dpms" in c])


class BackCommand(unittest.TestCase):
    def test_refused_while_verifiably_locked(self):
        system, world, procs = gnome()
        world.request()
        spy = SpyPresence()
        code, out, err = run_cli(["back"], system, spy)
        self.assertEqual(code, 4)
        self.assertIn("back refused", err)
        self.assertEqual(spy.log, [])

    def test_screensaver_active_refuses_back_but_never_confirms_a_lock(self):
        system, world, procs = gnome()
        system.runner.on(["busctl", "--user", "call", "org.gnome.ScreenSaver", "/org/gnome/ScreenSaver",
                          "org.gnome.ScreenSaver", "GetActive"], (0, "b true\n", ""))
        spy = SpyPresence()
        code, out, err = run_cli(["back"], system, spy)
        self.assertEqual(code, 4)
        self.assertEqual(spy.log, [])
        system2, world2, procs2 = gnome(never=True)
        system2.runner.on(["busctl", "--user", "call", "org.gnome.ScreenSaver", "/org/gnome/ScreenSaver",
                           "org.gnome.ScreenSaver", "GetActive"], (0, "b true\n", ""))
        system2.runner.on(HINT, (1, "", "no logind"))
        code, out, err = run_cli(["lock", "--timeout", "2"], system2)
        self.assertEqual(code, 3)
        self.assertNotIn("lock: confirmed", out)

    def test_allowed_when_unlocked_or_unverifiable(self):
        system, world, procs = gnome()
        spy = SpyPresence()
        self.assertEqual(run_cli(["back"], system, spy)[0], 0)
        blind = fake_system("linux", env=linux_env("sway", "wayland"), tools=("loginctl",), runner=Runner())
        spy2 = SpyPresence()
        self.assertEqual(run_cli(["back"], blind, spy2)[0], 0)
        self.assertEqual(spy.log + spy2.log, ["back", "back"])

    def test_back_after_a_manual_change_leaves_it(self):
        with tempfile.TemporaryDirectory() as root:
            folder = os.path.join(root, "s")
            os.makedirs(folder)
            system, world, procs = gnome()
            presence = P.Presence(folder, os.path.join(root, "c", "claim.json"),
                                  monotonic=system.monotonic, sleep=system.sleep)
            self.assertEqual(run_cli(["lock", "--signal-afkswitch"], system, presence)[0], 0)
            manual = {"version": 2, "status": "afk", "since": "2026-12-13T14:02:00+00:00",
                      "context": "a manual note", "generation": 2}
            with open(os.path.join(folder, "state.json"), "w") as handle:
                json.dump(manual, handle)
            world.unlock_after = 0  # the session is unlocked now
            code, out, err = run_cli(["back"], system, presence)
            self.assertEqual(code, 0)
            self.assertIn("Unchanged", out)
            with open(os.path.join(folder, "state.json")) as handle:
                self.assertEqual(json.load(handle), manual)

    def test_full_round_trip(self):
        with tempfile.TemporaryDirectory() as root:
            folder = os.path.join(root, "s")
            os.makedirs(folder)
            system, world, procs = gnome(unlock_after=1000)
            presence = P.Presence(folder, os.path.join(root, "c", "claim.json"),
                                  monotonic=system.monotonic, sleep=system.sleep)
            self.assertEqual(run_cli(["lock", "--signal-afkswitch", "--keep-awake"], system, presence)[0], 0)
            with open(os.path.join(folder, "state.json")) as handle:
                self.assertEqual(json.load(handle)["status"], "afk")  # still away: no automatic back
            code, out, err = run_cli(["back"], system, presence)
            self.assertEqual(code, 0)
            self.assertIn("marked back", out)
            with open(os.path.join(folder, "state.json")) as handle:
                self.assertEqual(json.load(handle)["status"], "available")


class Secrets(unittest.TestCase):
    def test_no_note_or_secret_in_any_output(self):
        with tempfile.TemporaryDirectory() as root:
            folder = os.path.join(root, "s")
            os.makedirs(folder)
            with open(os.path.join(folder, "state.json"), "w") as handle:
                json.dump({"version": 2, "status": "afk", "since": "2026-12-13T14:02:00+00:00",
                           "context": "PRIVATE-NOTE-TEXT", "generation": 3}, handle)
            system, world, procs = gnome(unlock_after=100)
            system.environ["AFKSWITCH_STATE_DIR"] = folder
            system.environ["HOME"] = root
            everything = ""
            for argv in (["lock", "--signal-afkswitch", "--keep-awake", "--display-off"], ["back"],
                         ["doctor"], ["doctor", "--json"]):
                world.requested_at = None
                code, out, err = run_cli(argv, system)
                everything += out + err
            self.assertNotIn("PRIVATE-NOTE-TEXT", everything)
            self.assertNotIn(SECRET, everything)
            self.assertNotIn(root, everything)


class MacFlow(unittest.TestCase):
    ROOT = ["ioreg", "-n", "Root", "-d1", "-a"]

    def mac(self, world, clock, runner, files=None):
        def plist():
            user = {"kCGSSessionUserIDKey": 1000}
            if world.locked():
                user["CGSSessionScreenIsLocked"] = True
            return 0, plistlib.dumps([{"IOConsoleUsers": [user]}]).decode(), ""
        runner.on(self.ROOT, plist)
        runner.on(["pmset", "-g", "assertions"], (0, "pid 5151(caffeinate): PreventUserIdleSystemSleep\n", ""))
        spawned = []

        def spawn(argv):
            proc = Proc(clock)
            spawned.append((argv, proc))
            return proc
        system = fake_system("darwin", env={"USER": "me", "HOME": "/h/me"},
                             tools=("ioreg", "pmset", "caffeinate"), files=files or {}, runner=runner,
                             clock=clock, pid=77, spawn=spawn)
        return system, spawned

    def test_lock_with_cgsession_verified_by_ioreg(self):
        clock = Clock()
        runner = Runner()
        world = World(clock, latency=1.0, unlock_after=3600)
        runner.on([MAC_CGSESSION, "-suspend"], world.request)
        system, spawned = self.mac(world, clock, runner, {MAC_CGSESSION: ""})
        spy = SpyPresence()
        code, out, err = run_cli(["lock", "--signal-afkswitch", "--keep-awake"], system, spy)
        self.assertEqual(code, 0)
        self.assertIn("requested with CGSession -suspend", out)
        self.assertIn("lock: confirmed (IOConsoleUsers CGSSessionScreenIsLocked)", out)
        self.assertEqual(spawned[0][0], ["caffeinate", "-i", "-s", "-w", "77"])
        self.assertTrue(spawned[0][1].terminated)
        self.assertEqual(spy.log, ["away"])

    def test_another_caffeinate_is_not_ours(self):
        clock = Clock()
        runner = Runner()
        world = World(clock, latency=1.0, unlock_after=60)
        runner.on([MAC_CGSESSION, "-suspend"], world.request)
        system, spawned = self.mac(world, clock, runner, {MAC_CGSESSION: ""})
        runner.on(["pmset", "-g", "assertions"], (0, "pid 99(caffeinate): PreventUserIdleSystemSleep\n", ""))
        code, out, err = run_cli(["lock", "--keep-awake"], system)
        self.assertIn("does not list it", err)
        self.assertNotIn("keep-awake: held", out)

    def test_pmset_without_immediate_password_is_not_confirmed(self):
        clock = Clock()
        runner = Runner()
        runner.on(["pmset", "displaysleepnow"], (0, "", ""))
        system, spawned = self.mac(World(clock, never=True), clock, runner)
        spy = SpyPresence()
        code, out, err = run_cli(["lock", "--signal-afkswitch"], system, spy)
        self.assertEqual(code, 3)
        self.assertIn("not confirmed", err)
        self.assertEqual(spy.log, [])

    def test_hold_lid_without_keep_awake_is_a_usage_error(self):
        runner = Runner()
        system, spawned = self.mac(World(Clock()), Clock(), runner)
        code, out, err = run_cli(["lock", "--hold-lid"], system)
        self.assertEqual(code, 2)
        self.assertIn("--hold-lid needs --keep-awake", err)
        self.assertNotIn("lock:", out + err)

    def test_hold_lid_is_linux_only(self):
        clock = Clock()
        runner = Runner()
        world = World(clock, unlock_after=30)
        runner.on(["pmset", "displaysleepnow"], world.request)
        system, spawned = self.mac(world, clock, runner)
        code, out, err = run_cli(["lock", "--keep-awake", "--hold-lid"], system)
        self.assertEqual(code, 0)
        self.assertIn("--hold-lid exists only on Linux", err)


# ----------------------------------------------------------- random sequences --

SEEDS = (1, 2, 3, 7, 42, 99, 2024, 31337)


class Randomised(unittest.TestCase):
    def test_away_only_after_a_confirmed_locked_observation(self):
        for seed in SEEDS:
            rng = random.Random(seed)
            for round_ in range(25):
                seq = [rng.choice([True, False, None, True, False]) for _ in range(rng.randint(0, 30))]
                clock = Clock()
                runner = Runner()
                runner.on(LOCK, (0, "", ""))
                seen = []

                def state():
                    index = len(seen)
                    value = seq[index] if index < len(seq) else False
                    seen.append(value)
                    if value is None:
                        return 1, "", "no answer"
                    return 0, ("yes" if value else "no") + "\n", ""
                runner.on(HINT, state)
                events = []

                class Spy(SpyPresence):
                    def away(inner, guard=None):
                        events.append(("away", len(seen)))
                        return super().away()

                    def back(inner, guard=None):
                        events.append(("back", len(seen)))
                        return super().back()
                procs = []
                system = fake_system("linux", env=linux_env("sway", "wayland"),
                                     tools=("loginctl", "systemd-inhibit"), files=SYSTEMD, runner=runner,
                                     clock=clock, spawn=lambda argv: procs.append(Proc(clock)) or procs[-1])
                code, out, err = run_cli(["lock", "--signal-afkswitch", "--keep-awake", "--timeout", "10"],
                                         system, Spy())
                label = "seed %d round %d seq %r" % (seed, round_, seq)
                first_true = next((i for i, v in enumerate(seq) if v is True), None)
                aways = [e for e in events if e[0] == "away"]
                self.assertNotIn("back", [e[0] for e in events], label)
                self.assertLessEqual(len(aways), 1, label)
                if first_true is None or first_true >= 20:  # a 10 s window holds about 20 observations
                    self.assertEqual(code, 3, label)
                    self.assertEqual(aways, [], label)
                    self.assertEqual(procs, [], label)
                else:
                    self.assertEqual(code, 0, label)
                    self.assertEqual(len(aways), 1, label)
                    self.assertGreater(aways[0][1], first_true, label)  # after the confirming read
                for proc in procs:
                    self.assertTrue(proc.terminated or proc.code is not None, label)

    def test_only_lock_marks_away_and_only_back_marks_back_for_its_own_away(self):
        for seed in SEEDS:
            rng = random.Random(seed * 17)
            with tempfile.TemporaryDirectory() as root:
                folder = os.path.join(root, "s")
                claim = os.path.join(root, "c", "claim.json")
                os.makedirs(folder)
                clock = Clock()
                writes = []
                current = {"cmd": None}

                def spy_replace(src, dst):
                    with open(src) as handle:
                        writes.append((current["cmd"], json.load(handle)["status"]))
                    os.replace(src, dst)
                presence = P.Presence(folder, claim, replace=spy_replace,
                                      monotonic=clock.monotonic, sleep=clock.sleep)
                path = os.path.join(folder, "state.json")

                def load():
                    if not os.path.exists(path):
                        return None
                    with open(path) as handle:
                        return json.load(handle)
                claim_gen = None  # the model of what the claim should hold
                for step in range(40):
                    op = rng.choice(["lock", "lock_never", "back_locked", "back", "manual_afk",
                                     "manual_back", "manual_note"])
                    writes.clear()
                    current["cmd"] = op
                    before = load()
                    if op.startswith("manual"):
                        with open(path, "w") as handle:
                            json.dump({"version": 2, "status": "available" if op == "manual_back" else "afk",
                                       "since": "2026-12-13T14:02:00+00:00",
                                       "context": "n" if op == "manual_note" else None,
                                       "generation": (before["generation"] if before else 0) + 1}, handle)
                        continue
                    system, world, procs = gnome(never=(op == "lock_never"))
                    system.clock = clock
                    system.monotonic, system.sleep = clock.monotonic, clock.sleep
                    if op == "back_locked":
                        world.request()
                    argv = ["lock", "--signal-afkswitch"] if op.startswith("lock") else ["back"]
                    code, out, err = run_cli(argv, system, presence)
                    after = load()
                    label = "seed %d step %d op %s" % (seed, step, op)
                    if op == "lock_never":
                        self.assertEqual((code, writes, after), (3, [], before), label)
                    elif op == "lock":
                        self.assertEqual(code, 0, label)
                        if before and before["status"] == "afk":
                            self.assertEqual((writes, after), ([], before), label)
                        else:
                            self.assertEqual(writes, [("lock", "afk")], label)
                            claim_gen = after["generation"]
                    elif op == "back_locked":
                        self.assertEqual((code, writes, after), (4, [], before), label)
                    else:
                        owned = (claim_gen is not None and before is not None and before["status"] == "afk"
                                 and before["context"] is None and before["generation"] == claim_gen)
                        if owned:
                            self.assertEqual(writes, [("back", "available")], label)
                        else:
                            self.assertEqual((writes, after), ([], before), label)
                        claim_gen = None


if __name__ == "__main__":
    unittest.main()
