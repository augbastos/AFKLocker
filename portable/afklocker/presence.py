"""Writer for the AFKSwitch presence state (spec/presence.md, version 2).

A port of the Windows app's AfkSwitchSignal. One-way: it never reads presence to
decide anything about locking, and it leaves any state it cannot judge alone.
It never creates the AFKSwitch folder, never breaks a lock it did not take, and
never prints or stores the note text of a state it reads.
"""
from __future__ import annotations

import datetime
import json
import os
import re
import time
import uuid

CHANGED = "changed"
UNCHANGED = "unchanged"
NOT_INSTALLED = "not_installed"
REFUSED = "refused"
FAILED = "failed"
BLOCKED = "blocked"  # the caller's guard said no, asked while the state lock was held

STATE_FILE = "state.json"
LOCK_FILE = "state.json.lock"
PRESENT_FILE = "present"
STALLED = "another change took over while this one was stalled; nothing was saved"
_NEWER = "the AFKSwitch state was written by a newer AFKSwitch; left alone"

_ABSOLUTE = re.compile(r"^([A-Za-z]:[\\/]|\\|/)")
_BARE_DRIVE = re.compile(r"^[A-Za-z]:$")
_SINCE = re.compile(
    r"(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(\.\d+)?(Z|[+-](\d{2}):(\d{2}))", re.ASCII)


class Result:
    def __init__(self, outcome, detail, warning=None, since=None):
        self.outcome = outcome
        self.detail = detail
        self.warning = warning
        self.since = since  # of the state that was written

    def __repr__(self):
        return "Result(%s, %r, %r)" % (self.outcome, self.detail, self.warning)


# ------------------------------------------------------------------ folders --

def resolve_state_dir(environ):
    """(folder, problem). A folder is returned only when it is usable; a problem says why not.

    Order from the spec: AFKSWITCH_STATE_DIR, then USERPROFILE on Windows, then HOME.
    """
    explicit = environ.get("AFKSWITCH_STATE_DIR")
    if explicit:
        trimmed = explicit.rstrip("/\\")
        if not trimmed or not _ABSOLUTE.match(trimmed) or _BARE_DRIVE.match(trimmed):
            return None, "AFKSWITCH_STATE_DIR must be an absolute path to a folder"
        if os.name != "nt" and not trimmed.startswith("/"):
            # The spec accepts drive-letter paths; on a POSIX system they would name a
            # folder relative to the working directory, so they are refused here.
            return None, "AFKSWITCH_STATE_DIR must be an absolute path to a folder"
        return trimmed, None
    home = environ.get("USERPROFILE") if environ.get("OS") == "Windows_NT" else None
    if not (home and _ABSOLUTE.match(home)):
        home = environ.get("HOME")
    if home and _ABSOLUTE.match(home):
        trimmed = home.rstrip("/\\")
        sep = "\\" if "\\" in home else "/"
        return trimmed + sep + ".afkswitch", None
    return None, None


def claim_path(environ, platform):
    """AFKLocker's own claim file (no secrets): where it records what it wrote."""
    home = environ.get("HOME")
    if not (home and home.startswith("/")):
        return None
    if platform == "darwin":
        return os.path.join(home, "Library", "Application Support", "AFKLocker", "claim.json")
    base = environ.get("XDG_CONFIG_HOME")
    if not (base and base.startswith("/")):
        base = os.path.join(home, ".config")
    return os.path.join(base, "afklocker", "claim.json")


# ------------------------------------------------------------------ reading --

def _is_valid_context(text):
    if len(text) > 2048:
        return False
    for ch in text:
        code = ord(ch)
        if 0xD800 <= code <= 0xDFFF:
            return False
        if (code < 0x20 and ch not in "\n\t") or 0x7F <= code <= 0x9F:
            return False
    return True


def _is_valid_since(text):
    found = _SINCE.fullmatch(text)
    if not found:
        return False
    year, month, day, hour, minute, second = (int(found.group(i)) for i in range(1, 7))
    try:
        datetime.date(year, month, day)
    except ValueError:
        return False
    if hour > 23 or minute > 59 or second > 59:
        return False
    if found.group(9) is not None and (int(found.group(9)) > 23 or int(found.group(10)) > 59):
        return False
    return True


def _no_duplicates(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate key")
        result[key] = value
    return result


def _no_constant(_name):
    raise ValueError("not JSON")


def classify(raw):
    """-> (kind, state). kind: missing is decided by the caller; here empty, invalid, future, valid."""
    text = raw.decode("utf-8", "replace")
    if text.startswith("\ufeff"):
        text = text[1:]
    if not text.strip():
        return "empty", None
    try:
        obj = json.loads(text, object_pairs_hook=_no_duplicates, parse_constant=_no_constant)
    except (ValueError, RecursionError):
        return "invalid", None
    if not isinstance(obj, dict):
        return "invalid", None
    version = obj.get("version")
    if isinstance(version, int) and not isinstance(version, bool) and version > 2:
        return "future", None
    if set(obj) != {"version", "status", "since", "context", "generation"}:
        return "invalid", None
    status, since, context, generation = obj["status"], obj["since"], obj["context"], obj["generation"]
    if isinstance(version, bool) or version != 2 or not isinstance(version, int):
        return "invalid", None
    if status not in ("available", "afk"):
        return "invalid", None
    if not isinstance(since, str) or not _is_valid_since(since):
        return "invalid", None
    if context is not None and (not isinstance(context, str) or not _is_valid_context(context)):
        return "invalid", None
    if status == "available" and context is not None:
        return "invalid", None
    if (isinstance(generation, bool) or not isinstance(generation, int)
            or generation < 1 or generation >= 2 ** 63 - 1):
        return "invalid", None
    return "valid", {"status": status, "since": since, "context": context, "generation": generation}


# ------------------------------------------------------------------- writer --

class Presence:
    """Marks away once the lock is confirmed, and back only for what it wrote itself.

    directory: the AFKSwitch folder, or None. problem: why there is none, if known.
    claim: path of AFKLocker's own claim file. The other arguments are seams for tests.
    """

    def __init__(self, directory, claim, problem=None, lock_wait=6.0, monotonic=None, sleep=None,
                 replace=None, utcnow=None):
        self.dir = directory
        self.claim = claim
        self.problem = problem
        self.lock_wait = lock_wait
        self.mono = monotonic or time.monotonic
        self.sleep = sleep or time.sleep
        self.replace = replace or os.replace
        self.utcnow = utcnow or (lambda: datetime.datetime.now(datetime.timezone.utc))

    # -- public ---------------------------------------------------------------

    # guard: asked with the state lock held, so nothing changes presence between the answer and the
    # write. It returns why the change must not happen now, or None.

    def away(self, guard=None):
        try:
            return self._away(guard)
        except Exception as exc:  # an integration failure never escapes
            return Result(FAILED, _reason(exc))

    def back(self, guard=None):
        try:
            return self._back(guard)
        except Exception as exc:
            return Result(FAILED, _reason(exc))

    # -- flow -----------------------------------------------------------------

    def _gate(self):
        if self.problem:
            return Result(REFUSED, self.problem)
        if self.dir is None:
            return Result(NOT_INSTALLED, "no AFKSwitch folder could be resolved")
        if not os.path.isdir(self.dir):
            return Result(NOT_INSTALLED, "AFKSwitch is not used on this machine")
        return None

    def _away(self, guard):
        gate = self._gate()
        if gate:
            return gate
        if not self.claim:
            return Result(REFUSED, "no home folder for AFKLocker's own state; AFKSwitch left alone")
        token, failure = self._take_lock()
        if failure:
            return failure
        try:
            why = guard() if guard else None
            if why:
                return Result(BLOCKED, why)
            kind, state = self._read()
            if kind == "future":
                return Result(REFUSED, _NEWER)
            if kind == "valid":
                if state["status"] == "afk":
                    self._follow_disk(token)
                    return Result(UNCHANGED, "an absence is already recorded; left as it is")
            elif kind != "missing":
                return Result(REFUSED, "the AFKSwitch state file is %s; left alone" % kind)
            generation = state["generation"] + 1 if kind == "valid" else 1
            result = self._write(token, "afk", generation)
            if result.outcome == CHANGED:
                try:
                    self._write_claim(generation, result.since)
                except OSError as exc:
                    result.warning = _join(result.warning,
                                           "the claim could not be saved (%s); run the AFKSwitch "
                                           "CLI to mark yourself back" % _reason(exc))
            return result
        finally:
            self._release(token)

    def _back(self, guard):
        gate = self._gate()
        if gate and gate.outcome != NOT_INSTALLED:
            return gate
        claim = self._read_claim()
        if claim is None:
            return Result(UNCHANGED, "AFKLocker did not mark you away")
        if gate or claim["directory"] != self.dir:
            # kept: the folder may only be unmounted, or named differently in this shell
            return Result(UNCHANGED, "the AFKSwitch folder is gone or has changed; left alone")
        token, failure = self._take_lock()
        if failure:
            return failure  # busy is transient: the claim stays so back can be run again
        try:
            why = guard() if guard else None
            if why:
                return Result(BLOCKED, why)
            claim = self._read_claim()  # again: a lock command may have written one while we waited
            if claim is None or claim["directory"] != self.dir:
                return Result(UNCHANGED, "AFKLocker did not mark you away")
            kind, state = self._read()
            if kind == "unreadable":
                return Result(FAILED, "the AFKSwitch state cannot be read now; run back again")
            if kind == "future":
                return Result(REFUSED, _NEWER)
            if (kind != "valid" or state["status"] != "afk" or state["context"] is not None
                    or state["generation"] != claim["generation"] or state["since"] != claim["since"]):
                self._drop_claim()
                return Result(UNCHANGED, "changed since AFKLocker marked you away; left alone")
            result = self._write(token, "available", state["generation"] + 1)
            if result.outcome == CHANGED:
                self._drop_claim()
            return result
        finally:
            self._release(token)

    # -- claim ----------------------------------------------------------------

    def _write_claim(self, generation, since):
        folder = os.path.dirname(self.claim)
        os.makedirs(folder, mode=0o700, exist_ok=True)
        tmp = "%s.%s.tmp" % (self.claim, uuid.uuid4().hex[:8])
        body = json.dumps({"generation": generation, "since": since,
                           "directory": self.dir}).encode("ascii", "backslashreplace")
        fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        try:
            with os.fdopen(fd, "wb") as handle:
                handle.write(body)
            os.replace(tmp, self.claim)
        except BaseException:
            _quiet_remove(tmp)
            raise

    def _read_claim(self):
        if not self.claim:
            return None
        try:
            with open(self.claim, "rb") as handle:
                obj = json.loads(handle.read().decode("utf-8", "replace"))
        except (OSError, ValueError):
            return None
        if (isinstance(obj, dict) and isinstance(obj.get("generation"), int)
                and not isinstance(obj.get("generation"), bool)
                and isinstance(obj.get("since"), str) and isinstance(obj.get("directory"), str)):
            return obj
        return None

    def _drop_claim(self):
        if self.claim:
            _quiet_remove(self.claim)

    # -- lock -----------------------------------------------------------------

    def _take_lock(self):
        token = uuid.uuid4().hex
        path = os.path.join(self.dir, LOCK_FILE)
        started = self.mono()
        missing_since = None
        while True:
            try:
                fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
                try:
                    os.write(fd, token.encode("ascii"))
                except OSError:
                    os.close(fd)
                    _quiet_remove(path)
                    raise
                os.close(fd)
                return token, None
            except OSError:
                pass
            if os.path.exists(path):
                missing_since = None
            else:
                if missing_since is None:
                    missing_since = self.mono()
                if self.mono() - missing_since >= 1.0:
                    return None, Result(FAILED, "the AFKSwitch folder cannot be written")
            # shortcut: never breaks a dead lock (the Switch's own writers do); upgrade if users report AFKLocker giving up
            if self.mono() - started >= self.lock_wait:
                return None, Result(FAILED, "another presence change is in progress")
            self.sleep(0.05)

    def _is_ours(self, token):
        try:
            with open(os.path.join(self.dir, LOCK_FILE), "rb") as handle:
                return handle.read().decode("ascii", "replace") == token
        except OSError:
            return False

    def _release(self, token):
        path = os.path.join(self.dir, LOCK_FILE)
        for _ in range(20):
            try:
                if not os.path.exists(path) or not self._is_ours(token):
                    return
                os.remove(path)
                return
            except OSError:
                pass
            self.sleep(0.01)

    # -- write ----------------------------------------------------------------

    def _write(self, token, status, generation):
        state_path = os.path.join(self.dir, STATE_FILE)
        present_path = os.path.join(self.dir, PRESENT_FILE)
        if status == "afk":
            if not self._is_ours(token):
                return Result(FAILED, STALLED)
            try:
                if os.path.exists(present_path):
                    os.remove(present_path)
            except OSError as exc:
                return Result(FAILED, "the present file could not be removed: " + _reason(exc))
        if not self._is_ours(token):
            return Result(FAILED, STALLED)

        now = self.utcnow()
        # To the millisecond: back tells its own absence from another one of the same generation by this.
        since = now.strftime("%Y-%m-%dT%H:%M:%S") + ".%03d+00:00" % (now.microsecond // 1000)
        body = ('{"version": 2, "status": "%s", "since": "%s", "context": null, "generation": %d}'
                % (status, since, generation))
        tmp = os.path.join(self.dir, "state.json.%d-%s.tmp" % (os.getpid(), uuid.uuid4().hex[:8]))
        try:
            fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
            with os.fdopen(fd, "wb") as handle:
                handle.write(body.encode("utf-8"))
                handle.flush()
                os.fsync(handle.fileno())
            # Again here: writing the file can stall long enough for another writer to take over.
            if not self._is_ours(token):
                _quiet_remove(tmp)
                return Result(FAILED, STALLED)
            self._replace(tmp, state_path)
        except Exception as exc:
            _quiet_remove(tmp)
            self._follow_disk(token)
            return Result(FAILED, _reason(exc))

        warning = None
        kind, back = self._read_safely()
        if kind == "unreadable":
            warning = "saved, but it could not be read back to check it"
        elif (kind != "valid" or back["status"] != status or back["generation"] != generation
              or back["since"] != since or back["context"] is not None):
            self._follow_disk(token)
            return Result(FAILED, "another writer changed it")

        if not self._is_ours(token):
            warning = _join(warning, "saved, but another change now holds the lock; the present file was left to it")
        else:
            try:
                self._set_present(status == "available")
            except OSError as exc:
                warning = _join(warning, "saved, but the present file could not be updated: " + _reason(exc))
        self._sweep()
        detail = "%s (generation %d)" % ("marked away" if status == "afk" else "marked back", generation)
        return Result(CHANGED, detail, warning, since)

    def _sweep(self):
        """Spec step 9: remove temp and stale-lock leftovers over an hour old. Never fails."""
        try:
            cutoff = time.time() - 3600
            for name in os.listdir(self.dir):
                if (name.startswith("state.json.") and name.endswith(".tmp")) or ".lock.stale-" in name:
                    path = os.path.join(self.dir, name)
                    try:
                        if os.path.isfile(path) and os.path.getmtime(path) < cutoff:
                            os.remove(path)
                    except OSError:
                        pass
        except OSError:
            pass

    def _replace(self, tmp, target):
        last = None
        for _ in range(20):
            try:
                self.replace(tmp, target)
                return
            except OSError as exc:
                last = exc
                self.sleep(0.05)
        raise last

    def _set_present(self, here):
        path = os.path.join(self.dir, PRESENT_FILE)
        if here:
            if not os.path.exists(path):
                with open(path, "wb"):
                    pass
        elif os.path.exists(path):
            os.remove(path)

    def _follow_disk(self, token):
        """After a failed change, make `present` match whatever is on disk (best effort)."""
        try:
            if not self._is_ours(token):
                return
            kind, state = self._read_safely()
            if kind == "valid":
                self._set_present(state["status"] == "available")
            elif kind == "missing":
                self._set_present(False)
        except Exception:
            pass

    # -- read -----------------------------------------------------------------

    def _read_safely(self):
        try:
            return self._read()
        except Exception:
            return "unreadable", None

    def _read(self):
        path = os.path.join(self.dir, STATE_FILE)
        for _ in range(5):
            try:
                with open(path, "rb") as handle:
                    raw = handle.read()
            except FileNotFoundError:
                return "missing", None
            except OSError:
                self.sleep(0.02)
                continue
            return classify(raw)
        return "unreadable", None


def _reason(exc):
    return getattr(exc, "strerror", None) or type(exc).__name__


def _join(first, second):
    return second if first is None else first + "; " + second


def _quiet_remove(path):
    try:
        os.remove(path)
    except OSError:
        pass
