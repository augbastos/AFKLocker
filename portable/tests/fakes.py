"""Fakes for every seam. Nothing here touches the real operating system."""
import fnmatch
import io
import os
import sys

# Run from portable/ with "python -I -m unittest discover -s tests": the package is one folder up.
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

from afklocker.system import System  # noqa: E402


class Clock:
    def __init__(self, start=1000.0):
        self.now = start
        self.sleeps = 0

    def monotonic(self):
        return self.now

    def sleep(self, seconds):
        self.sleeps += 1
        self.now += seconds
        if self.now > 1000.0 + 100 * 3600:  # a test that never unlocks must fail, not hang
            raise AssertionError("simulated clock ran past 100 hours")


class Proc:
    """A fake long-lived child. Ends on its own at `dies_at` (clock time), or exit_code at once."""

    def __init__(self, clock, dies_at=None, exit_code=None):
        self.clock = clock
        self.dies_at = dies_at
        self.code = exit_code
        self.terminated = False
        self.killed = False
        self.pid = 5151

    def poll(self):
        if self.code is None and self.dies_at is not None and self.clock.now >= self.dies_at:
            self.code = 1
        return self.code

    def terminate(self):
        self.terminated = True
        self.code = -15

    def wait(self, timeout=None):
        return self.code

    def kill(self):
        self.killed = True
        self.code = -9


class Runner:
    """run(argv, timeout). Responses are exact argv tuples -> (code, out, err) or a callable."""

    def __init__(self):
        self.table = {}
        self.calls = []

    def on(self, argv, result):
        self.table[tuple(argv)] = result
        return self

    def __call__(self, argv, timeout):
        key = tuple(argv)
        self.calls.append(key)
        result = self.table.get(key)
        if result is None:
            return 127, "", "not found"
        return result() if callable(result) else result


def fake_system(platform="linux", env=None, tools=(), files=None, runner=None, clock=None,
                spawn=None, uid=1000, pid=4242):
    clock = clock or Clock()
    runner = runner or Runner()
    files = dict(files or {})
    tool_set = set(tools)

    def exists(path):
        return path in files or any(k.startswith(path.rstrip("/") + "/") for k in files)

    def read_text(path):
        if path not in files:
            raise FileNotFoundError(path)
        return files[path]

    def glob(pattern):
        return sorted(k for k in files if fnmatch.fnmatch(k, pattern))

    system = System(
        platform=platform, environ=dict(env or {}), run=runner,
        which=lambda name: ("/usr/bin/" + name) if name in tool_set else None,
        exists=exists, read_text=read_text, glob=glob,
        monotonic=clock.monotonic, sleep=clock.sleep,
        spawn=spawn or (lambda argv: Proc(clock)), pid=pid, uid=uid, python="python3")
    system.clock = clock
    system.runner = runner
    system.files = files  # tests may change them while a command runs
    return system


def run_cli(argv, system, presence=None):
    from afklocker.cli import main
    out, err = io.StringIO(), io.StringIO()
    code = main(argv, system=system, out=out, err=err, presence=presence)
    return code, out.getvalue(), err.getvalue()


class SpyPresence:
    """Records the calls; `now` is the lock observation count when it was called."""

    def __init__(self, away_result=None, back_result=None, log=None):
        from afklocker.presence import Result, CHANGED
        self.log = log if log is not None else []
        self._away = away_result or Result(CHANGED, "marked away (generation 1)")
        self._back = back_result or Result(CHANGED, "marked back (generation 2)")

    def away(self, guard=None):
        self.log.append("away")
        if isinstance(self._away, Exception):
            raise self._away
        return self._away

    def back(self, guard=None):
        self.log.append("back")
        return self._back


LOGIN = "loginctl"


def linux_env(desktop="GNOME", session_type="wayland", sid="2", **extra):
    env = {"XDG_SESSION_TYPE": session_type, "XDG_SESSION_ID": sid, "HOME": "/h/u"}
    if desktop:
        env["XDG_CURRENT_DESKTOP"] = desktop
    env.update(extra)
    return env


def hint(runner, sid, value):
    """Make `loginctl show-session <sid> -p LockedHint --value` answer; value may be a callable."""
    runner.on(["loginctl", "show-session", sid, "-p", "LockedHint", "--value"],
              value if callable(value) else (0, value + "\n", ""))
