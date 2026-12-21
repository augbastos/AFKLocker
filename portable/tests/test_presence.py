import datetime
import json
import os
import stat
import tempfile
import threading
import unittest
from unittest import mock

from fakes import Clock  # first: it sets sys.path
from afklocker import presence as P


def make(root, clock=None, **kw):
    clock = clock or Clock()
    folder = os.path.join(root, "afkswitch")
    claim = os.path.join(root, "own", "claim.json")
    if not kw.pop("no_folder", False):
        os.makedirs(folder, exist_ok=True)
    return P.Presence(folder, claim, monotonic=clock.monotonic, sleep=clock.sleep, **kw), folder, claim


def read_state(folder):
    with open(os.path.join(folder, "state.json"), encoding="utf-8") as handle:
        return json.load(handle)


def put_state(folder, **fields):
    state = {"version": 2, "status": "available", "since": "2026-12-13T14:02:00+00:00",
             "context": None, "generation": 5}
    state.update(fields)
    with open(os.path.join(folder, "state.json"), "w", encoding="utf-8") as handle:
        json.dump(state, handle)
    return state


def leftovers(folder):
    return [n for n in os.listdir(folder) if n.endswith(".tmp") or n == "state.json.lock"]


class StateDirectory(unittest.TestCase):
    def test_rules(self):
        resolve = P.resolve_state_dir
        self.assertEqual(resolve({"AFKSWITCH_STATE_DIR": "/data/s///", "HOME": "/h"}), ("/data/s", None))
        for bad in ("relative/x", "/", "///", "C:", "C:\\", ".", "~/x"):
            folder, problem = resolve({"AFKSWITCH_STATE_DIR": bad, "HOME": "/h"})
            self.assertIsNone(folder, bad)
            self.assertIn("absolute", problem)
        self.assertEqual(resolve({"HOME": "/h/u/"}), ("/h/u/.afkswitch", None))
        self.assertEqual(resolve({"HOME": "relative"}), (None, None))
        self.assertEqual(resolve({}), (None, None))
        self.assertEqual(resolve({"OS": "Windows_NT", "USERPROFILE": "D:\\P\\u", "HOME": "/h"}),
                         ("D:\\P\\u\\.afkswitch", None))

    def test_claim_locations(self):
        self.assertEqual(P.claim_path({"HOME": "/h/u", "XDG_CONFIG_HOME": "/cfg"}, "linux"),
                         os.path.join("/cfg", "afklocker", "claim.json"))
        self.assertEqual(P.claim_path({"HOME": "/h/u", "XDG_CONFIG_HOME": "rel"}, "linux"),
                         os.path.join("/h/u", ".config", "afklocker", "claim.json"))
        self.assertEqual(P.claim_path({"HOME": "/h/u"}, "darwin"),
                         os.path.join("/h/u", "Library", "Application Support", "AFKLocker", "claim.json"))
        self.assertIsNone(P.claim_path({}, "linux"))


class Classify(unittest.TestCase):
    def kind(self, text):
        return P.classify(text if isinstance(text, bytes) else text.encode("utf-8"))[0]

    def state(self, **over):
        s = {"version": 2, "status": "afk", "since": "2026-12-13T14:02:00+00:00", "context": None, "generation": 7}
        s.update(over)
        return json.dumps(s)

    def test_valid_and_invalid(self):
        self.assertEqual(self.kind(self.state()), "valid")
        self.assertEqual(self.kind(b"\xef\xbb\xbf" + self.state().encode()), "valid")
        self.assertEqual(self.kind(self.state(context="lunch\tbreak\n")), "valid")
        self.assertEqual(self.kind(self.state(since="2026-12-13T14:02:00.25Z")), "valid")
        self.assertEqual(self.kind(""), "empty")
        self.assertEqual(self.kind("  \n"), "empty")
        self.assertEqual(self.kind(self.state(version=3)), "future")
        self.assertEqual(self.kind(self.state(version=1)), "invalid")
        for bad in (self.state(status="away"), self.state(generation=0), self.state(generation=True),
                    self.state(generation=1.5), self.state(since="2026-02-30T00:00:00Z"),
                    self.state(since="2026-12-13T14:02:00"), self.state(since="2026-12-13T24:00:00Z"),
                    self.state(context="a\rb"), self.state(context="a\x7fb"), self.state(context="a\x85b"),
                    self.state(context="x" * 2049),
                    self.state(status="available", context="note"), "[]", "not json", "{}",
                    '{"version": 2, "version": 2}', '{"version": NaN}'):
            self.assertEqual(self.kind(bad), "invalid", bad)
        self.assertEqual(self.kind(self.state(context="x" * 2048)), "valid")
        raw = self.state().replace('"generation": 7', '"generation": 7, "extra": 1')
        self.assertEqual(self.kind(raw), "invalid")
        self.assertEqual(self.kind(r'{"version":2,"status":"afk","since":"2026-12-13T14:02:00Z","context":"\ud800","generation":1}'),
                         "invalid")


class Away(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = self.tmp.name
        self.addCleanup(self.tmp.cleanup)

    def test_missing_folder_is_not_installed_and_never_created(self):
        presence, folder, claim = make(self.root, no_folder=True)
        result = presence.away()
        self.assertEqual(result.outcome, P.NOT_INSTALLED)
        self.assertFalse(os.path.exists(folder))
        self.assertFalse(os.path.exists(claim))

    def test_no_folder_resolved_and_bad_override(self):
        self.assertEqual(P.Presence(None, "/x/c").away().outcome, P.NOT_INSTALLED)
        refused = P.Presence(None, "/x/c", problem="AFKSWITCH_STATE_DIR must be an absolute path to a folder")
        self.assertEqual(refused.away().outcome, P.REFUSED)
        self.assertEqual(refused.back().outcome, P.REFUSED)

    def test_first_away_then_back(self):
        presence, folder, claim = make(self.root)
        open(os.path.join(folder, "present"), "w").close()
        result = presence.away()
        self.assertEqual(result.outcome, P.CHANGED)
        self.assertIsNone(result.warning)
        state = read_state(folder)
        self.assertEqual((state["status"], state["generation"], state["context"]), ("afk", 1, None))
        self.assertFalse(os.path.exists(os.path.join(folder, "present")))
        self.assertEqual(leftovers(folder), [])
        back = presence.back()
        self.assertEqual(back.outcome, P.CHANGED)
        state = read_state(folder)
        self.assertEqual((state["status"], state["generation"]), ("available", 2))
        self.assertTrue(os.path.exists(os.path.join(folder, "present")))
        self.assertFalse(os.path.exists(claim))
        self.assertEqual(leftovers(folder), [])

    def test_since_with_a_trailing_newline_is_not_valid(self):
        good = ('{"version": 2, "status": "afk", "since": "2026-12-13T14:02:00+00:00", '
                '"context": null, "generation": 1}')
        self.assertEqual(P.classify(good.encode())[0], "valid")
        self.assertNotEqual(P.classify(good.replace('00:00"', '00:00\\n"').encode())[0], "valid")

    def test_old_leftovers_are_swept_and_recent_ones_kept(self):
        presence, folder, claim = make(self.root)
        old = ["state.json.1-abcd.tmp", "state.json.lock.stale-99"]
        new = ["state.json.2-efgh.tmp", "state.json.lock.stale-100", "other.tmp"]
        for name in old + new:
            path = os.path.join(folder, name)
            open(path, "w").close()
        for name in old + ["other.tmp"]:
            os.utime(os.path.join(folder, name), (1000, 1000))
        self.assertEqual(presence.away().outcome, P.CHANGED)
        for name in old:
            self.assertFalse(os.path.exists(os.path.join(folder, name)), name)
        for name in new:
            self.assertTrue(os.path.exists(os.path.join(folder, name)), name)

    def test_generation_goes_up_by_one(self):
        presence, folder, claim = make(self.root)
        put_state(folder, generation=5)
        presence.away()
        self.assertEqual(read_state(folder)["generation"], 6)

    def test_already_afk_is_left_alone(self):
        presence, folder, claim = make(self.root)
        before = put_state(folder, status="afk", context="lunch", generation=9)
        self.assertEqual(presence.away().outcome, P.UNCHANGED)
        self.assertEqual(read_state(folder), before)
        self.assertFalse(os.path.exists(claim))

    def test_unreadable_states_are_refused_untouched(self):
        for text in ("", "garbage", json.dumps({"version": 9, "status": "afk"}), '{"version": 1}'):
            presence, folder, claim = make(self.root)
            path = os.path.join(folder, "state.json")
            with open(path, "w") as handle:
                handle.write(text)
            result = presence.away()
            self.assertEqual(result.outcome, P.REFUSED, text)
            with open(path) as handle:
                self.assertEqual(handle.read(), text)
            self.assertEqual(leftovers(folder), [])

    def test_a_lock_held_by_someone_else_is_waited_for_and_never_broken(self):
        clock = Clock()
        presence, folder, claim = make(self.root, clock)
        lock = os.path.join(folder, "state.json.lock")
        with open(lock, "w") as handle:
            handle.write("someone-else")
        before = put_state(folder)
        started = clock.now
        result = presence.away()
        self.assertEqual(result.outcome, P.FAILED)
        self.assertIn("in progress", result.detail)
        self.assertGreaterEqual(clock.now - started, 6.0)
        with open(lock) as handle:
            self.assertEqual(handle.read(), "someone-else")
        self.assertEqual(read_state(folder), before)

    def test_unwritable_folder_fails_after_about_a_second(self):
        clock = Clock()
        presence, folder, claim = make(self.root, clock)
        presence.dir = os.path.join(self.root, "afkswitch")  # exists
        # the folder vanishes after the check: creating the lock keeps failing and no lock file exists
        os.rmdir(folder)
        os.makedirs(os.path.join(self.root, "x"), exist_ok=True)
        presence._gate = lambda: None
        result = presence.away()
        self.assertEqual(result.outcome, P.FAILED)
        self.assertIn("cannot be written", result.detail)
        self.assertLess(clock.now - 1000.0, 3.0)

    def test_replace_failure_keeps_the_last_state_and_present_follows_disk(self):
        def broken(src, dst):
            raise OSError(13, "Permission denied")
        presence, folder, claim = make(self.root, replace=broken)
        before = put_state(folder, status="available")
        result = presence.away()
        self.assertEqual(result.outcome, P.FAILED)
        self.assertEqual(read_state(folder), before)
        self.assertTrue(os.path.exists(os.path.join(folder, "present")))  # disk says available
        self.assertEqual(leftovers(folder), [])
        self.assertFalse(os.path.exists(claim))

    def test_a_different_state_on_read_back_is_a_failure(self):
        def rival(src, dst):
            os.replace(src, dst)
            put_state(os.path.dirname(dst), status="afk", context="theirs", generation=77)
        presence, folder, claim = make(self.root, replace=rival)
        put_state(folder)
        result = presence.away()
        self.assertEqual(result.outcome, P.FAILED)
        self.assertIn("another writer", result.detail)
        self.assertFalse(os.path.exists(os.path.join(folder, "present")))
        self.assertFalse(os.path.exists(claim))

    def test_claim_failure_is_a_warning_and_the_away_stands(self):
        presence, folder, claim = make(self.root)
        os.makedirs(os.path.dirname(claim))
        os.makedirs(claim)  # a folder where the claim file should be
        result = presence.away()
        self.assertEqual(result.outcome, P.CHANGED)
        self.assertIn("claim could not be saved", result.warning)
        self.assertEqual(read_state(folder)["status"], "afk")

    def test_no_claim_location_means_nothing_is_written(self):
        presence, folder, _ = make(self.root)
        presence.claim = None
        before = put_state(folder)
        self.assertEqual(presence.away().outcome, P.REFUSED)
        self.assertEqual(read_state(folder), before)

    def test_a_read_only_folder_is_reported_and_left_alone(self):
        clock = Clock()
        presence, folder, claim = make(self.root, clock)
        before = put_state(folder)
        real_open = os.open

        def read_only(path, *args, **kw):
            if str(path).startswith(folder):
                raise PermissionError(13, "Permission denied")
            return real_open(path, *args, **kw)
        with mock.patch.object(P.os, "open", read_only):
            result = presence.away()
        self.assertEqual(result.outcome, P.FAILED)
        self.assertIn("cannot be written", result.detail)
        self.assertEqual(read_state(folder), before)
        self.assertFalse(os.path.exists(claim))

    @unittest.skipIf(os.name == "nt" or (hasattr(os, "geteuid") and os.geteuid() == 0), "POSIX modes, not root")
    def test_a_really_read_only_folder(self):
        presence, folder, claim = make(self.root)
        before = put_state(folder)
        os.chmod(folder, 0o500)
        self.addCleanup(os.chmod, folder, 0o700)
        self.assertEqual(presence.away().outcome, P.FAILED)
        self.assertEqual(read_state(folder), before)

    def test_two_away_at_the_same_time_write_once(self):
        presence, folder, claim = make(self.root)
        put_state(folder)
        writers = [P.Presence(folder, claim) for _ in range(2)]  # real clock: real threads wait
        results = []
        threads = [threading.Thread(target=lambda w=w: results.append(w.away())) for w in writers]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join(20)
        self.assertEqual(sorted(r.outcome for r in results), sorted([P.CHANGED, P.UNCHANGED]))
        self.assertEqual((read_state(folder)["status"], read_state(folder)["generation"]), ("afk", 6))
        self.assertEqual(writers[0].back().outcome, P.CHANGED)

    @unittest.skipIf(os.name == "nt", "POSIX modes")
    def test_claim_file_is_private_and_holds_no_secret(self):
        presence, folder, claim = make(self.root)
        presence.away()
        self.assertEqual(stat.S_IMODE(os.stat(claim).st_mode), 0o600)
        with open(claim) as handle:
            body = json.load(handle)
        self.assertEqual(sorted(body), ["directory", "generation", "since"])


class Back(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = self.tmp.name
        self.addCleanup(self.tmp.cleanup)

    def test_without_a_claim_nothing_changes(self):
        presence, folder, claim = make(self.root)
        before = put_state(folder, status="afk", generation=3)
        self.assertEqual(presence.back().outcome, P.UNCHANGED)
        self.assertEqual(read_state(folder), before)

    def test_a_manual_change_in_between_is_left_alone(self):
        presence, folder, claim = make(self.root)
        presence.away()
        manual = put_state(folder, status="afk", context="back in 5", generation=2)
        result = presence.back()
        self.assertEqual(result.outcome, P.UNCHANGED)
        self.assertEqual(read_state(folder), manual)
        self.assertFalse(os.path.exists(claim))  # the claim is spent

    def test_the_user_already_back_is_left_alone(self):
        presence, folder, claim = make(self.root)
        presence.away()
        manual = put_state(folder, status="available", generation=2)
        self.assertEqual(presence.back().outcome, P.UNCHANGED)
        self.assertEqual(read_state(folder), manual)

    def test_same_note_same_status_but_newer_generation_is_not_ours(self):
        presence, folder, claim = make(self.root)
        presence.away()
        manual = put_state(folder, status="afk", context=None, generation=3)
        self.assertEqual(presence.back().outcome, P.UNCHANGED)
        self.assertEqual(read_state(folder), manual)

    def test_busy_lock_keeps_the_claim_for_a_retry(self):
        clock = Clock()
        presence, folder, claim = make(self.root, clock)
        presence.away()
        lock = os.path.join(folder, "state.json.lock")
        with open(lock, "w") as handle:
            handle.write("other")
        self.assertEqual(presence.back().outcome, P.FAILED)
        self.assertTrue(os.path.exists(claim))
        os.remove(lock)
        self.assertEqual(presence.back().outcome, P.CHANGED)

    def test_folder_gone_keeps_the_claim_and_changes_nothing(self):
        presence, folder, claim = make(self.root)
        presence.away()
        for name in os.listdir(folder):
            os.remove(os.path.join(folder, name))
        os.rmdir(folder)
        self.assertEqual(presence.back().outcome, P.UNCHANGED)
        self.assertFalse(os.path.exists(folder))
        self.assertTrue(os.path.exists(claim))  # the folder may only be unmounted for now

    def test_claim_for_another_folder_is_not_used(self):
        presence, folder, claim = make(self.root)
        presence.away()
        other = os.path.join(self.root, "other")
        os.makedirs(other)
        put_state(other, status="afk", generation=1)
        elsewhere = P.Presence(other, claim)
        self.assertEqual(elsewhere.back().outcome, P.UNCHANGED)
        self.assertEqual(read_state(other)["status"], "afk")
        self.assertEqual(presence.back().outcome, P.CHANGED)  # the right folder still works

    def test_damaged_claim_is_no_claim(self):
        presence, folder, claim = make(self.root)
        presence.away()
        with open(claim, "w") as handle:
            handle.write("{not json")
        self.assertEqual(presence.back().outcome, P.UNCHANGED)
        self.assertEqual(read_state(folder)["status"], "afk")

    def test_a_recreated_state_with_the_same_generation_is_not_ours(self):
        presence, folder, claim = make(self.root)
        presence.away()  # generation 1
        theirs = put_state(folder, status="afk", generation=1)  # e.g. deleted, then /afk again
        self.assertEqual(presence.back().outcome, P.UNCHANGED)
        self.assertEqual(read_state(folder), theirs)

    def test_an_absence_recreated_within_the_same_second_is_not_ours(self):
        presence, folder, claim = make(self.root)
        presence.utcnow = lambda: datetime.datetime(2026, 12, 13, 14, 2, 0, 250000, datetime.timezone.utc)
        presence.away()
        theirs = put_state(folder, status="afk", generation=1, since="2026-12-13T14:02:00+00:00")
        self.assertEqual(presence.back().outcome, P.UNCHANGED)
        self.assertEqual(read_state(folder), theirs)

    def test_away_over_an_absence_removes_a_stray_present_file(self):
        presence, folder, claim = make(self.root)
        put_state(folder, status="afk", generation=3)
        present = os.path.join(folder, "present")
        open(present, "w").close()
        self.assertEqual(presence.away().outcome, P.UNCHANGED)
        self.assertFalse(os.path.exists(present))

    def test_a_write_that_stalled_past_its_lock_does_not_replace_a_newer_state(self):
        presence, folder, claim = make(self.root)
        put_state(folder, status="available", generation=5)
        lock, newer = os.path.join(folder, "state.json.lock"), []

        def stall(fd):
            with open(lock, "w") as handle:
                handle.write("someone-else")
            newer.append(put_state(folder, status="afk", context="gone home", generation=7))
        with mock.patch.object(P.os, "fsync", stall):
            self.assertEqual(presence.away().outcome, P.FAILED)
        self.assertEqual(read_state(folder), newer[0])
        self.assertEqual(sorted(n for n in os.listdir(folder) if n.endswith(".tmp")), [])

    def test_a_claim_written_while_back_waits_for_the_lock_is_used_and_kept(self):
        presence, folder, claim = make(self.root)
        presence.away()                                   # ours: generation 1
        put_state(folder, status="available", generation=2)  # the person used AFKSwitch
        other, _f, _c = make(self.root)
        take = presence._take_lock

        def another_lock_first():
            self.assertEqual(other.away().outcome, P.CHANGED)  # generation 3, new claim
            return take()
        presence._take_lock = another_lock_first
        self.assertEqual(presence.back().outcome, P.CHANGED)
        self.assertEqual((read_state(folder)["status"], read_state(folder)["generation"]), ("available", 4))

    def test_an_unreadable_state_keeps_the_claim_for_a_retry(self):
        presence, folder, claim = make(self.root)
        presence.away()
        read = presence._read
        presence._read = lambda: ("unreadable", None)
        result = presence.back()
        self.assertEqual(result.outcome, P.FAILED)
        self.assertIn("run back again", result.detail)
        self.assertTrue(os.path.exists(claim))
        presence._read = read
        self.assertEqual(presence.back().outcome, P.CHANGED)

    def test_a_state_from_a_newer_afkswitch_is_said_to_be_one(self):
        presence, folder, claim = make(self.root)
        presence.away()
        path = os.path.join(folder, "state.json")
        with open(path, "w") as handle:
            handle.write('{"version": 3, "anything": 1}')
        for result in (presence.away(), presence.back()):
            self.assertEqual(result.outcome, P.REFUSED)
            self.assertIn("newer AFKSwitch", result.detail)
        with open(path) as handle:
            self.assertEqual(handle.read(), '{"version": 3, "anything": 1}')

    def test_results_never_carry_the_note_text(self):
        presence, folder, claim = make(self.root)
        put_state(folder, status="afk", context="PRIVATE-NOTE-TEXT", generation=4)
        for result in (presence.away(), presence.back()):
            self.assertNotIn("PRIVATE-NOTE-TEXT", repr(result))


if __name__ == "__main__":
    unittest.main()
