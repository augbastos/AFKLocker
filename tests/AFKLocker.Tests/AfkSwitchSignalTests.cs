using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    internal static class AfkSwitchSignalTests
    {
        private const string Available5 =
            "{\"version\": 2, \"status\": \"available\", \"since\": \"2026-12-13T14:02:00+00:00\", \"context\": null, \"generation\": 5}";
        private const string AfkWithNote =
            "{\"version\": 2, \"status\": \"afk\", \"since\": \"2026-12-13T14:02:00+00:00\", \"context\": \"lunch\", \"generation\": 7}";

        private sealed class Folder : IDisposable
        {
            public readonly string Path;

            public Folder()
            {
                Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "afklocker-signal-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path);
            }

            public string StatePath { get { return System.IO.Path.Combine(Path, "state.json"); } }
            public string PresentPath { get { return System.IO.Path.Combine(Path, "present"); } }
            public string LockPath { get { return System.IO.Path.Combine(Path, "state.json.lock"); } }

            public void WriteState(string text)
            {
                File.WriteAllBytes(StatePath, new UTF8Encoding(false).GetBytes(text));
            }

            public byte[] StateBytes() { return File.ReadAllBytes(StatePath); }

            public string[] Names()
            {
                return Directory.GetFileSystemEntries(Path)
                    .Select(p => System.IO.Path.GetFileName(p)).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            }

            public string StateText() { return File.ReadAllText(StatePath); }

            public void Dispose()
            {
                try { Directory.Delete(Path, true); } catch (IOException) { }
            }
        }

        private static AfkSwitchSignal SignalFor(Folder folder)
        {
            return new AfkSwitchSignal(folder.Path);
        }

        [Test("AFKSwitch signal: a missing folder is NotInstalled and is never created")]
        private static void MissingFolder()
        {
            string path = Path.Combine(Path.GetTempPath(), "afklocker-signal-" + Guid.NewGuid().ToString("N"));
            var signal = new AfkSwitchSignal(path);
            Assert.Equal(PresenceSignalOutcome.NotInstalled, signal.Away().Outcome, "away");
            Assert.Equal(PresenceSignalOutcome.Unchanged, signal.Back().Outcome, "back");
            Assert.False(Directory.Exists(path), "folder must not be created");
            Assert.False(signal.WroteAway, "nothing written");
            Assert.Equal(PresenceSignalOutcome.NotInstalled, new AfkSwitchSignal(null).Away().Outcome, "null folder");
        }

        [Test("AFKSwitch signal: a missing state becomes afk generation 1 with exactly five keys and no present file")]
        private static void MissingState()
        {
            using (var folder = new Folder())
            {
                var signal = SignalFor(folder);
                PresenceSignalResult result = signal.Away();
                Assert.Equal(PresenceSignalOutcome.Changed, result.Outcome, result.Detail);
                Assert.True(signal.WroteAway, "WroteAway");
                string text = folder.StateText();
                Assert.True(text.StartsWith("{\"version\": 2, \"status\": \"afk\", \"since\": \""), text);
                Assert.True(text.EndsWith("+00:00\", \"context\": null, \"generation\": 1}"), text);
                Assert.Equal(0xEF != folder.StateBytes()[0], true, "no BOM");
                Assert.Equal("state.json", string.Join(",", folder.Names()), "only the state file remains");
            }
        }

        [Test("AFKSwitch signal: available generation 5 with present becomes afk generation 6 and drops present")]
        private static void AvailableToAway()
        {
            using (var folder = new Folder())
            {
                folder.WriteState(Available5);
                File.WriteAllBytes(folder.PresentPath, new byte[0]);
                var signal = SignalFor(folder);
                Assert.Equal(PresenceSignalOutcome.Changed, signal.Away().Outcome, "away");
                Assert.True(folder.StateText().EndsWith("\"context\": null, \"generation\": 6}"), folder.StateText());
                Assert.True(folder.StateText().Contains("\"status\": \"afk\""), "afk");
                Assert.False(File.Exists(folder.PresentPath), "present removed");
                Assert.Equal("state.json", string.Join(",", folder.Names()), "no tmp or lock left");
            }
        }

        [Test("AFKSwitch signal: an absence already set, with a note, is left byte for byte")]
        private static void AlreadyAfkKeepsNote()
        {
            using (var folder = new Folder())
            {
                folder.WriteState(AfkWithNote);
                byte[] before = folder.StateBytes();
                var signal = SignalFor(folder);
                Assert.Equal(PresenceSignalOutcome.Unchanged, signal.Away().Outcome, "away");
                Assert.True(signal.WroteAway, "the return can answer it");
                Assert.True(before.SequenceEqual(folder.StateBytes()), "bytes");
                Assert.Equal("state.json", string.Join(",", folder.Names()), "nothing else created");
            }
        }

        private static void RefusedLeavesAlone(string content)
        {
            using (var folder = new Folder())
            {
                folder.WriteState(content);
                byte[] before = folder.StateBytes();
                var signal = SignalFor(folder);
                PresenceSignalResult result = signal.Away();
                Assert.Equal(PresenceSignalOutcome.Refused, result.Outcome, result.Detail);
                Assert.False(signal.WroteAway, "WroteAway");
                Assert.True(before.SequenceEqual(folder.StateBytes()), "bytes");
                Assert.Equal("state.json", string.Join(",", folder.Names()), "no backup or other file");
            }
        }

        [Test("AFKSwitch signal: an empty state file is refused and untouched")]
        private static void EmptyRefused() { RefusedLeavesAlone("  \n"); }

        [Test("AFKSwitch signal: wrong keys are refused and untouched")]
        private static void WrongKeysRefused() { RefusedLeavesAlone("{\"version\": 2, \"status\": \"afk\"}"); }

        [Test("AFKSwitch signal: invalid values (float generation, boolean, bad since, note on available) are refused")]
        private static void InvalidValuesRefused()
        {
            RefusedLeavesAlone(Available5.Replace("\"generation\": 5", "\"generation\": 5.0"));
            RefusedLeavesAlone(Available5.Replace("\"generation\": 5", "\"generation\": true"));
            RefusedLeavesAlone(Available5.Replace("+00:00", ""));
            RefusedLeavesAlone(Available5.Replace("2026-12-13", "2026-02-30"));
            RefusedLeavesAlone(Available5.Replace("\"context\": null", "\"context\": \"x\""));
            RefusedLeavesAlone(AfkWithNote.Replace("lunch", "a\\rb"));
            RefusedLeavesAlone("not json");
        }

        [Test("AFKSwitch signal: a version 1 file is refused and untouched")]
        private static void Version1Refused()
        {
            RefusedLeavesAlone("{\"version\": 1, \"status\": \"afk\", \"since\": \"2026-12-13T14:02:00+00:00\", \"context\": null, \"generation\": 5}");
        }

        [Test("AFKSwitch signal: a future version is refused and untouched")]
        private static void FutureRefused()
        {
            RefusedLeavesAlone(Available5.Replace("\"version\": 2", "\"version\": 3"));
        }

        [Test("AFKSwitch signal: a BOM and fractional seconds with Z are accepted")]
        private static void BomAndFractionAccepted()
        {
            using (var folder = new Folder())
            {
                File.WriteAllBytes(folder.StatePath, new UTF8Encoding(true).GetPreamble()
                    .Concat(Encoding.UTF8.GetBytes(Available5.Replace("+00:00", ".5Z"))).ToArray());
                Assert.Equal(PresenceSignalOutcome.Changed, SignalFor(folder).Away().Outcome, "away");
                Assert.True(folder.StateText().Contains("\"generation\": 6"), "generation");
            }
        }

        [Test("AFKSwitch signal: Back after our own Away marks available with generation +1 and creates present")]
        private static void BackAfterAway()
        {
            using (var folder = new Folder())
            {
                folder.WriteState(Available5);
                var signal = SignalFor(folder);
                signal.Away();
                PresenceSignalResult result = signal.Back();
                Assert.Equal(PresenceSignalOutcome.Changed, result.Outcome, result.Detail);
                Assert.False(signal.WroteAway, "answered");
                string text = folder.StateText();
                Assert.True(text.Contains("\"status\": \"available\""), text);
                Assert.True(text.EndsWith("\"context\": null, \"generation\": 7}"), text);
                Assert.True(File.Exists(folder.PresentPath), "present created");
                Assert.Equal("present,state.json", string.Join(",", folder.Names()), "no tmp or lock left");
            }
        }

        [Test("AFKSwitch signal: BackSinceUtc says only what a valid state says, and touches nothing")]
        private static void BackSinceReadsOnly()
        {
            using (var folder = new Folder())
            {
                AfkSwitchSignal signal = SignalFor(folder);
                Assert.Null(signal.BackSinceUtc(), "no state yet");
                folder.WriteState(Available5);
                Assert.True(signal.BackSinceUtc().HasValue, "available");
                folder.WriteState("{\"version\":2,\"status\":\"available\",\"since\":\"2026-12-24T16:14:13.593Z\",\"context\":null,\"generation\":114}");
                Assert.Equal(new DateTime(2026, 12, 24, 16, 14, 13, 593, DateTimeKind.Utc), signal.BackSinceUtc(), "as the mod writes it");
                folder.WriteState("{\"version\":2,\"status\":\"available\",\"since\":\"2026-12-24T18:14:13+02:00\",\"context\":null,\"generation\":114}");
                Assert.Equal(new DateTime(2026, 12, 24, 16, 14, 13, DateTimeKind.Utc), signal.BackSinceUtc(), "with an offset");
                folder.WriteState(Available5.Replace("available", "afk"));
                byte[] before = folder.StateBytes();
                Assert.Null(signal.BackSinceUtc(), "afk, whoever wrote it");
                using (new FileStream(folder.StatePath, FileMode.Open, FileAccess.Read, FileShare.None))
                    Assert.Null(signal.BackSinceUtc(), "while another program holds it");
                Assert.True(before.SequenceEqual(folder.StateBytes()), "bytes");
                Assert.Equal("state.json", string.Join(",", folder.Names()), "no files made");
                foreach (string odd in new[] { "", "{}", "not json", Available5.Replace("\"version\": 2", "\"version\": 3") })
                {
                    folder.WriteState(odd);
                    Assert.Null(signal.BackSinceUtc(), "cannot be judged: " + odd);
                }
            }
            Assert.Null(new AfkSwitchSignal(null).BackSinceUtc(), "no folder");
        }

        [Test("AFKSwitch signal: Back also ends an absence that was there before the lock, with or without a note")]
        private static void BackEndsAnEarlierAbsence()
        {
            foreach (string earlier in new[] { AfkWithNote, Available5.Replace("\"available\"", "\"afk\"") })
            {
                using (var folder = new Folder())
                {
                    folder.WriteState(earlier);
                    var signal = SignalFor(folder);
                    signal.Away();
                    Assert.Equal(PresenceSignalOutcome.Changed, signal.Back().Outcome, earlier);
                    Assert.True(folder.StateText().Contains("\"status\": \"available\""), folder.StateText());
                    Assert.True(folder.StateText().Contains("\"context\": null"), folder.StateText());

                    folder.WriteState(earlier);
                    signal.Away();
                    string later = earlier.Replace("\"generation\": ", "\"generation\": 9");
                    folder.WriteState(later);
                    Assert.Equal(PresenceSignalOutcome.Unchanged, signal.Back().Outcome, "changed after the lock");
                    Assert.Equal(later, folder.StateText(), "left alone");
                }
            }
        }

        private static void BackLeavesManualChange(Func<string, string> change)
        {
            using (var folder = new Folder())
            {
                var signal = SignalFor(folder);
                signal.Away();
                folder.WriteState(change(folder.StateText()));
                byte[] before = folder.StateBytes();
                string[] names = folder.Names();
                PresenceSignalResult result = signal.Back();
                Assert.Equal(PresenceSignalOutcome.Unchanged, result.Outcome, result.Detail);
                Assert.False(signal.WroteAway, "claim dropped");
                Assert.True(before.SequenceEqual(folder.StateBytes()), "bytes");
                Assert.Equal(string.Join(",", names), string.Join(",", folder.Names()), "no files changed");
            }
        }

        [Test("AFKSwitch signal: Back after a generation bump leaves the file alone")]
        private static void BackAfterGenerationBump()
        {
            BackLeavesManualChange(t => t.Replace("\"generation\": 1}", "\"generation\": 2}"));
        }

        [Test("AFKSwitch signal: Back after a note was added leaves the file alone")]
        private static void BackAfterNote()
        {
            BackLeavesManualChange(t => t.Replace("\"context\": null", "\"context\": \"dinner\""));
        }

        [Test("AFKSwitch signal: Back after the user already went available leaves the file alone")]
        private static void BackAfterManualAvailable()
        {
            BackLeavesManualChange(t => t.Replace("\"status\": \"afk\"", "\"status\": \"available\"")
                .Replace("\"generation\": 1}", "\"generation\": 2}"));
        }

        [Test("AFKSwitch signal: Back leaves an absence set again after the state was deleted")]
        private static void BackAfterRecreatedState()
        {
            BackLeavesManualChange(t => System.Text.RegularExpressions.Regex.Replace(
                t, "\"since\": \"[^\"]+\"", "\"since\": \"2026-12-13T14:02:00+00:00\""));
        }

        [Test("AFKSwitch signal: Back tries again after the state could not be read for a moment")]
        private static void BackAfterUnreadableState()
        {
            using (var folder = new Folder())
            {
                var signal = SignalFor(folder);
                signal.Away();
                using (new FileStream(folder.StatePath, FileMode.Open, FileAccess.Read, FileShare.None))
                    Assert.Equal(PresenceSignalOutcome.Failed, signal.Back().Outcome, "while another program holds it");
                Assert.True(signal.WroteAway, "claim kept");
                Assert.Equal(PresenceSignalOutcome.Changed, signal.Back().Outcome, "second try");
            }
        }

        [Test("AFKSwitch signal: Away over an absence already set removes a stray present file")]
        private static void AwayRepairsPresent()
        {
            using (var folder = new Folder())
            {
                folder.WriteState(AfkWithNote);
                File.WriteAllBytes(folder.PresentPath, new byte[0]);
                Assert.Equal(PresenceSignalOutcome.Unchanged, SignalFor(folder).Away().Outcome, "away");
                Assert.Equal("state.json", string.Join(",", folder.Names()), "present removed, state kept");
                Assert.Equal(AfkWithNote, folder.StateText(), "state untouched");
            }
        }

        [Test("AFKSwitch signal: a new lock over an absence the user set answers that one, not the earlier one")]
        private static void AwayOverAnotherAbsenceMovesTheClaim()
        {
            using (var folder = new Folder())
            {
                folder.WriteState(Available5);
                var signal = SignalFor(folder);
                signal.Away();
                Assert.Equal(PresenceSignalOutcome.Unchanged, signal.Away().Outcome, "our own absence");
                Assert.True(signal.WroteAway, "still ours");

                folder.WriteState(AfkWithNote);
                Assert.Equal(PresenceSignalOutcome.Unchanged, signal.Away().Outcome, "the user's absence");
                Assert.Equal(PresenceSignalOutcome.Changed, signal.Back().Outcome, "the one in force at the last lock");
            }
        }

        [Test("AFKSwitch signal: a write that stalled past its lock does not replace a newer state")]
        private static void StalledWriteSavesNothing()
        {
            using (var folder = new Folder())
            {
                folder.WriteState(Available5);
                var signal = SignalFor(folder);
                signal.BeforeReplaceForTest = delegate
                {
                    File.WriteAllText(folder.LockPath, "someone-else");
                    folder.WriteState(AfkWithNote);
                };
                Assert.Equal(PresenceSignalOutcome.Failed, signal.Away().Outcome, "away");
                Assert.False(signal.WroteAway, "nothing claimed");
                Assert.Equal(AfkWithNote, folder.StateText(), "the newer state stays");
                Assert.Equal("someone-else", File.ReadAllText(folder.LockPath), "their lock stays");
                Assert.Equal("state.json,state.json.lock", string.Join(",", folder.Names()), "no temporary file left");
            }
        }

        [Test("Replacing a file never leaves a moment without one")]
        private static void ReplaceIsOneStep()
        {
            using (var folder = new Folder())
            {
                AtomicFile.WriteAllText(folder.StatePath, "0");
                int missing = 0, looks = 0;
                bool done = false;
                var reader = new System.Threading.Thread(delegate()
                {
                    while (!System.Threading.Volatile.Read(ref done))
                    {
                        looks++;
                        if (!File.Exists(folder.StatePath)) missing++;
                    }
                });
                reader.Start();
                try
                {
                    for (int i = 0; i < 500; i++) AtomicFile.WriteAllText(folder.StatePath, i.ToString());
                }
                finally
                {
                    System.Threading.Volatile.Write(ref done, true);
                    reader.Join();
                }
                Assert.True(looks > 500, "looked while it was being replaced");
                Assert.Equal(0, missing, "times the file was not there, of " + looks);
            }
        }

        [Test("AFKSwitch signal: Back without Away does nothing")]
        private static void BackWithoutAway()
        {
            using (var folder = new Folder())
            {
                folder.WriteState(AfkWithNote);
                byte[] before = folder.StateBytes();
                Assert.Equal(PresenceSignalOutcome.Unchanged, SignalFor(folder).Back().Outcome, "back");
                Assert.True(before.SequenceEqual(folder.StateBytes()), "bytes");
                Assert.Equal("state.json", string.Join(",", folder.Names()), "nothing created");
            }
        }

        [Test("AFKSwitch signal: a held fresh lock fails Away within the injected wait and stays untouched")]
        private static void HeldLock()
        {
            using (var folder = new Folder())
            {
                folder.WriteState(Available5);
                File.WriteAllText(folder.LockPath, "someone-else");
                byte[] before = folder.StateBytes();
                var signal = new AfkSwitchSignal(folder.Path, TimeSpan.FromMilliseconds(200));
                var timer = System.Diagnostics.Stopwatch.StartNew();
                PresenceSignalResult result = signal.Away();
                Assert.Equal(PresenceSignalOutcome.Failed, result.Outcome, result.Detail);
                Assert.Equal("another presence change is in progress", result.Detail, "detail");
                Assert.True(timer.ElapsedMilliseconds < 3000, "gave up quickly");
                Assert.Equal("someone-else", File.ReadAllText(folder.LockPath), "lock untouched");
                Assert.True(before.SequenceEqual(folder.StateBytes()), "state untouched");
                Assert.False(signal.WroteAway, "WroteAway");
            }
        }

        private static Func<string, string> Env(params string[] pairs)
        {
            var map = new Dictionary<string, string>();
            for (int i = 0; i < pairs.Length; i += 2) map[pairs[i]] = pairs[i + 1];
            return name => { string v; return map.TryGetValue(name, out v) ? v : null; };
        }

        [Test("AFKSwitch signal: state directory comes from AFKSWITCH_STATE_DIR with trailing slashes removed")]
        private static void EnvDirectory()
        {
            Assert.Equal("C:\\data\\sw", AfkSwitchSignal.ResolveStateDirectory(Env("AFKSWITCH_STATE_DIR", "C:\\data\\sw\\\\")), "windows");
            Assert.Equal("/var/sw", AfkSwitchSignal.ResolveStateDirectory(Env("AFKSWITCH_STATE_DIR", "/var/sw/")), "posix");
        }

        [Test("AFKSwitch signal: relative, root and bare drive state directories are refused without a fallback")]
        private static void EnvDirectoryRefused()
        {
            foreach (string bad in new[] { "relative\\dir", "/", "\\", "C:", "C:\\", "C:/" })
                Assert.Null(AfkSwitchSignal.ResolveStateDirectory(
                    Env("AFKSWITCH_STATE_DIR", bad, "OS", "Windows_NT", "USERPROFILE", "D:\\P\\a", "HOME", "/h/a")),
                    "refused: " + bad);
        }

        [Test("AFKSwitch signal: Windows uses USERPROFILE and other systems use HOME")]
        private static void ProfileAndHome()
        {
            Assert.Equal("D:\\P\\a\\.afkswitch", AfkSwitchSignal.ResolveStateDirectory(
                Env("OS", "Windows_NT", "USERPROFILE", "D:\\P\\a\\", "HOME", "/h/a")), "userprofile");
            Assert.Equal("/h/a/.afkswitch", AfkSwitchSignal.ResolveStateDirectory(
                Env("USERPROFILE", "D:\\P\\a", "HOME", "/h/a")), "home when OS is not Windows_NT");
            Assert.Equal("/h/a/.afkswitch", AfkSwitchSignal.ResolveStateDirectory(
                Env("OS", "Windows_NT", "USERPROFILE", "relative", "HOME", "/h/a")), "home when profile is not absolute");
            Assert.Null(AfkSwitchSignal.ResolveStateDirectory(Env()), "nothing set");
        }
    }
}
