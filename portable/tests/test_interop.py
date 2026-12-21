"""Interop with the real AFKSwitch CLI. Skipped unless AFKSWITCH_CLI names the CLI script.

Every run uses a temporary state folder; the CLI is started with its own isolated
environment, so no real AFKSwitch state is read or written.
"""
import json
import os
import subprocess
import sys
import tempfile
import unittest

from fakes import Clock  # first: it sets sys.path
from afklocker import presence as P

CLI = os.environ.get("AFKSWITCH_CLI")


@unittest.skipUnless(CLI and os.path.isfile(CLI), "AFKSWITCH_CLI not set")
class WithTheRealCli(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.folder = os.path.join(self.tmp.name, "state")
        os.makedirs(self.folder)
        clock = Clock()
        self.ours = P.Presence(self.folder, os.path.join(self.tmp.name, "claim", "claim.json"),
                               monotonic=clock.monotonic, sleep=clock.sleep)

    def cli(self, *args):
        env = {"AFKSWITCH_STATE_DIR": self.folder, "HOME": self.tmp.name, "USERPROFILE": self.tmp.name,
               "SYSTEMROOT": os.environ.get("SYSTEMROOT", "")}
        done = subprocess.run([sys.executable, "-I", CLI] + list(args), env=env, capture_output=True,
                              text=True, timeout=60, stdin=subprocess.DEVNULL)
        self.assertEqual(done.returncode, 0, done.stdout + done.stderr)
        return json.loads(done.stdout)

    def present(self):
        return os.path.exists(os.path.join(self.folder, "present"))

    def test_our_away_is_read_by_the_cli_and_our_back_by_ours(self):
        self.assertEqual(self.ours.away().outcome, P.CHANGED)
        status = self.cli("status", "--json")
        self.assertEqual((status["status"], status["context"], status["generation"]), ("afk", None, 1))
        self.assertFalse(self.present())
        self.assertEqual(self.ours.back().outcome, P.CHANGED)
        status = self.cli("status", "--json")
        self.assertEqual((status["status"], status["generation"]), ("available", 2))
        self.assertTrue(self.present())

    def test_cli_back_then_our_away_and_back(self):
        self.cli("afk")
        self.cli("back")  # generation 2, available
        self.assertEqual(self.ours.away().outcome, P.CHANGED)
        status = self.cli("status", "--json")
        self.assertEqual((status["status"], status["generation"]), ("afk", 3))
        self.assertEqual(self.ours.back().outcome, P.CHANGED)
        status = self.cli("status", "--json")
        self.assertEqual((status["status"], status["generation"]), ("available", 4))
        self.assertTrue(self.present())
        # the CLI can carry on from our generation
        self.assertEqual(self.cli("afk", "lunch")["generation"], 5)

    def test_a_manual_cli_afk_note_is_left_untouched_by_our_back(self):
        self.ours.away()
        self.cli("back")
        self.cli("afk", "manual", "note")
        before = self.cli("status", "--json")
        self.assertEqual(self.ours.back().outcome, P.UNCHANGED)
        self.assertEqual(self.cli("status", "--json"), before)

    def test_a_cli_absence_already_there_is_not_replaced_and_not_ours(self):
        self.cli("afk", "already away")
        before = self.cli("status", "--json")
        self.assertEqual(self.ours.away().outcome, P.UNCHANGED)
        self.assertEqual(self.ours.back().outcome, P.UNCHANGED)
        self.assertEqual(self.cli("status", "--json"), before)

    def test_cli_repeat_after_our_away_changes_nothing(self):
        self.ours.away()
        again = self.cli("afk")
        self.assertFalse(again["changed"])
        self.assertEqual(again["generation"], 1)
        self.assertEqual(self.ours.back().outcome, P.CHANGED)


if __name__ == "__main__":
    unittest.main()
