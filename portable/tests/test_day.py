"""A seeded, accelerated day: commands and events against one pretend machine.

Everything is simulated (fake clock, commands, batteries, display and lock; a temporary AFKSwitch
folder). One seed is one day of 24 hours. A failure names the seed; AFKLOCKER_SEED=<n> runs only it.
"""
import collections
import datetime
import json
import os
import random
import tempfile
import unittest

from fakes import Clock, Proc, Runner, fake_system, hint, linux_env, run_cli  # first: it sets sys.path
from afklocker import presence as P

SEEDS = (int(os.environ["AFKLOCKER_SEED"]),) if os.environ.get("AFKLOCKER_SEED") else (1, 7, 42, 99, 2024, 31337)
DAY = 24 * 3600
BAT = "/sys/class/power_supply/BAT0/"
EVENTS = {"lock": 24, "unlock": 14, "back": 14, "manual": 6, "drain": 8, "plug": 6, "suspend": 5,
          "child_dies": 3, "unreadable": 3, "readable": 6, "monitor": 4}


class EventClock(Clock):
    """Every wait of 0.5 s or more is time in which the world moves on."""

    def __init__(self, day):
        super().__init__()
        self.day = day

    def sleep(self, seconds):
        self.sleeps += 1
        target = self.now + seconds
        if seconds >= 0.5:  # shorter waits are inside the presence lock
            if seconds == 5:
                self.day.hold_poll()
            while self.day.depth < 3 and self.day.next_event <= target:
                self.now = max(self.now, self.day.next_event)
                self.day.event()
                target = max(target, self.now)
        self.now = max(self.now, target)


class Command:
    def __init__(self, argv):
        self.argv, self.saw_locked, self.writes, self.procs, self.xset = argv, False, [], [], None


class Machine:
    def __init__(self, seed, root, seen):
        self.seed, self.seen, self.rng = seed, seen, random.Random(seed)
        self.violations, self.stack, self.procs = [], [], []
        self.locked, self.lock_due, self.readable = False, None, True
        self.monitor_on = True
        self.owner = None  # generation of an away that lock wrote and nobody has touched since
        self.clock = EventClock(self)
        self.start = self.clock.now
        self.next_event = self.start + 1
        self.folder = os.path.join(root, "afkswitch")
        os.makedirs(self.folder)
        epoch = datetime.datetime(2026, 1, 1, tzinfo=datetime.timezone.utc)
        self.presence = P.Presence(
            self.folder, os.path.join(root, "own", "claim.json"), monotonic=self.clock.monotonic,
            sleep=self.clock.sleep, replace=self.replace,
            utcnow=lambda: epoch + datetime.timedelta(seconds=self.clock.now))
        runner = Runner()
        runner.on(["loginctl", "lock-session", "2"], self.request_lock)
        hint(runner, "2", self.locked_hint)
        runner.on(["systemd-inhibit", "--list", "--no-pager"], (0, "", ""))
        runner.on(["xset", "dpms", "force", "off"], self.display_off)
        runner.on(["xset", "q"], self.xset_q)
        self.system = fake_system(
            "linux", env=linux_env("sway", "x11"), tools=("loginctl", "systemd-inhibit", "xset"),
            files={"/run/systemd/system": "", "/sys/class/power_supply": "", BAT + "type": "Battery",
                   BAT + "status": "Charging", BAT + "capacity": "100"},
            runner=runner, clock=self.clock, spawn=self.spawn)

    def check(self, ok, what):
        if not ok:
            self.violations.append("seed %d at %d s: %s" % (self.seed, self.clock.now - self.start, what))

    # -- the pretend machine ---------------------------------------------------

    def is_locked(self):
        if self.lock_due is not None and self.clock.now >= self.lock_due:
            self.locked, self.lock_due = True, None
        return self.locked

    def request_lock(self):
        if not self.is_locked() and self.rng.random() > 0.1:  # sometimes the locker ignores it
            self.lock_due = self.clock.now + self.rng.choice((0, 0, 1, 3))
        return 0, "", ""

    def locked_hint(self):
        if not self.readable:
            return 1, "", "bus gone"
        locked = self.is_locked()
        if locked and self.stack:
            self.stack[-1].saw_locked = True
        return 0, "yes\n" if locked else "no\n", ""

    def display_off(self):
        self.monitor_on = self.rng.random() < 0.2  # sometimes another output keeps the server on
        return 0, "", ""

    def xset_q(self):
        self.stack[-1].xset = "On" if self.monitor_on else "Off"
        return 0, "  Monitor is %s\n" % self.stack[-1].xset, ""

    def level(self):
        """(percent or None, discharging)."""
        text = self.system.files[BAT + "capacity"]
        return (int(text) if text.isdigit() else None), self.system.files[BAT + "status"] == "Discharging"

    def low(self):
        percent, discharging = self.level()
        return discharging and percent is not None and percent <= 10

    def battery(self, percent, status):
        self.system.files.update({BAT + "capacity": str(percent), BAT + "status": status})

    def spawn(self, argv):
        self.check(not self.low(), "keep-awake taken on a low battery")
        proc = Proc(self.clock)
        proc.polled = False
        self.procs.append(proc)
        self.stack[-1].procs.append(proc)
        return proc

    def hold_poll(self):
        """The hold loop is about to wait again: what it saw last time was good enough to go on."""
        for proc in self.procs:
            if proc.code is None and proc.polled:
                self.check(not self.readable or self.is_locked(), "still held after an unlock")
                self.check(not self.low(), "still held on a low battery")
            proc.polled = True

    # -- presence --------------------------------------------------------------

    def disk(self):
        try:
            with open(os.path.join(self.folder, "state.json"), encoding="utf-8") as handle:
                return json.load(handle)
        except FileNotFoundError:
            return None

    def replace(self, src, dst):
        with open(src, encoding="utf-8") as handle:
            new = json.load(handle)
        command = self.stack[-1]
        if new["status"] == "afk":
            self.check("--signal-afkswitch" in command.argv, "away written by %s" % command.argv)
            self.check(command.saw_locked, "away without a confirmed lock")
            self.check(not self.readable or self.is_locked(), "away while the session is unlocked")
            self.owner = new["generation"]
            self.seen["away"] += 1
        else:
            self.check(command.argv == ["back"], "back written by %s" % command.argv)
            self.check(not self.readable or not self.is_locked(), "back while the session is locked")
            old = self.disk()
            self.check(old is not None and old["generation"] == self.owner and old["context"] is None,
                       "back over a state that lock did not write")
            self.owner = None
            self.seen["back"] += 1
        command.writes.append(new["status"])
        os.replace(src, dst)

    def manual(self):
        """The person uses AFKSwitch itself."""
        old = self.disk()
        status = self.rng.choice(("afk", "available"))
        with open(os.path.join(self.folder, "state.json"), "w", encoding="utf-8") as handle:
            json.dump({"version": 2, "status": status, "since": "2026-12-13T14:02:00+00:00",
                       "context": self.rng.choice((None, "note")) if status == "afk" else None,
                       "generation": old["generation"] + 1 if old else 1}, handle)
        self.owner = None

    # -- commands --------------------------------------------------------------

    @property
    def depth(self):
        return len(self.stack)

    def command(self, argv):
        command = Command(argv)
        if self.stack:
            self.seen["overlapping " + argv[0]] += 1
        self.stack.append(command)
        try:
            code, out, err = run_cli(argv, self.system, self.presence)
        finally:
            self.stack.pop()
        self.check(all(p.code is not None for p in command.procs), "a command left its inhibitor running")
        return command, code, out, err

    def back(self):
        refuse = self.readable and self.is_locked()
        expected = [] if refuse or self.owner is None else ["available"]
        command, code, out, _err = self.command(["back"])
        self.check(code == (4 if refuse else 0), "back exit %d" % code)
        self.check(command.writes == expected, "back wrote %r, expected %r" % (command.writes, expected))
        self.seen["back refused"] += code == 4

    def lock(self):
        flags = [f for f in ("--signal-afkswitch", "--keep-awake", "--display-off") if self.rng.random() < 0.7]
        if self.stack and "--keep-awake" in flags:
            flags.remove("--keep-awake")  # one hold at a time keeps the run short
        command, code, out, err = self.command(["lock"] + flags)
        text = out + err
        self.check(code in (0, 3), "lock exit %d" % code)
        if code == 3:
            self.seen["not confirmed"] += 1
            self.check(not command.writes and not command.procs, "an unconfirmed lock did something")
            return
        self.check(command.saw_locked, "confirmed without the system saying locked")
        self.check("presence not signalled" not in err or "unlocked before presence" in err, err)
        self.check("display-off: confirmed off" not in out or command.xset == "Off", "display claim")
        if command.procs:
            ends = [w for w in ("unlocked: keep-awake released", "low battery: ", "inhibitor ended") if w in text]
            self.check(len(ends) == 1, "a hold ended without one reason: %r" % text)
            self.seen.update(ends)
        self.seen["not taken on low battery"] += "keep-awake not taken" in err

    def event(self):
        self.next_event = self.clock.now + self.rng.expovariate(1 / 240.0)
        kind = self.rng.choices(list(EVENTS), list(EVENTS.values()))[0]
        if kind == "lock":
            self.lock()
        elif kind == "back":
            self.back()
        elif kind == "unlock":
            self.locked, self.lock_due = False, None
        elif kind == "manual":
            self.manual()
        elif kind == "drain":
            percent = self.level()[0]
            self.battery(max((100 if percent is None else percent) - self.rng.randint(5, 45), 0), "Discharging")
        elif kind == "plug":
            self.battery(self.rng.choice((3, 9, 11, 60, 100, "?")),
                         self.rng.choice(("Charging", "Full", "Discharging")))
        elif kind == "suspend":
            self.clock.now += self.rng.uniform(60, 2 * 3600)  # the monotonic clock jumps
            self.seen["suspend"] += 1
            if self.rng.random() < 0.3:
                self.kill_child()
        elif kind == "child_dies":
            self.kill_child()
        elif kind in ("unreadable", "readable"):
            self.readable = kind == "readable"
        elif kind == "monitor":
            self.monitor_on = True  # a second screen wakes or is plugged in

    def kill_child(self):
        for proc in self.procs:
            if proc.code is None:
                proc.code = 1


class AcceleratedDay(unittest.TestCase):
    def test_presence_and_inhibitor_rules_hold_for_whole_days(self):
        seen = collections.Counter()
        for seed in SEEDS:
            with self.subTest(seed=seed), tempfile.TemporaryDirectory() as root:
                machine = Machine(seed, root, seen)
                while machine.clock.now - machine.start < DAY:
                    machine.clock.sleep(60)
                self.assertEqual(machine.violations[:5], [], "seed %d" % seed)
        if len(SEEDS) > 1:  # the days are not empty: each of these happened at least once
            for what in ("away", "back", "back refused", "not confirmed", "unlocked: keep-awake released",
                         "low battery: ", "inhibitor ended", "not taken on low battery", "suspend",
                         "overlapping back", "overlapping lock"):
                self.assertGreater(seen[what], 0, "%s never happened: %r" % (what, dict(seen)))


if __name__ == "__main__":
    unittest.main()
