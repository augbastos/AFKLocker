"""The seams: every contact with the operating system goes through a System.

Tests build a System out of fakes; nothing else in the package touches
subprocess, the clock, the environment or the file system of the machine.
"""
from __future__ import annotations

import glob as _glob
import os
import shutil
import subprocess
import sys
import time

_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def _run(argv, timeout):
    """Run a program, return (code, stdout, stderr). Never raises."""
    try:
        done = subprocess.run(
            list(argv), stdin=subprocess.DEVNULL, capture_output=True, timeout=timeout,
            creationflags=_NO_WINDOW,
        )
    except FileNotFoundError:
        return 127, "", "not found"
    except subprocess.TimeoutExpired:
        return 124, "", "timed out"
    except OSError as exc:
        return 126, "", exc.strerror or "could not start"
    return (done.returncode, done.stdout.decode("utf-8", "replace"),
            done.stderr.decode("utf-8", "replace"))


def _spawn(argv):
    """Start a long-lived child (an inhibitor). Raises OSError when it cannot start."""
    return subprocess.Popen(
        list(argv), stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL, creationflags=_NO_WINDOW,
    )


def _read_text(path):
    with open(path, "r", encoding="utf-8", errors="replace") as handle:
        return handle.read()


class System:
    """platform: sys.platform. environ: mapping. run(argv, timeout) -> (code, out, err).
    which(name) -> path or None. exists/read_text/glob: file system reads.
    monotonic/sleep: clock. spawn(argv) -> object with poll/terminate/wait/kill.
    pid, uid: this process. python: interpreter for helper children."""

    def __init__(self, platform=None, environ=None, run=None, which=None, exists=None,
                 read_text=None, glob=None, monotonic=None, sleep=None, spawn=None,
                 pid=None, uid=None, python=None):
        self.platform = sys.platform if platform is None else platform
        self.environ = os.environ if environ is None else environ
        self.run = run or _run
        self.which = which or shutil.which
        self.exists = exists or os.path.exists
        self.read_text = read_text or _read_text
        self.glob = glob or (lambda pattern: sorted(_glob.glob(pattern)))
        self.monotonic = monotonic or time.monotonic
        self.sleep = sleep or time.sleep
        self.spawn = spawn or _spawn
        self.pid = os.getpid() if pid is None else pid
        self.uid = uid if uid is not None else (os.getuid() if hasattr(os, "getuid") else None)
        self.python = python or sys.executable or "python3"

    def os_family(self):
        if self.platform.startswith("linux"):
            return "linux"
        if self.platform == "darwin":
            return "macos"
        if self.platform in ("win32", "cygwin", "msys"):
            return "windows"
        return "other"
