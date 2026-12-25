using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    /// <summary>
    /// AFKLocker started again while protected AFK is still active: a quick visit,
    /// then the icon once more on the way out.
    /// </summary>
    internal static class OverlappingAfkTests
    {
        private sealed class NoSleep : IExecutionStateController
        {
            public void PreventSystemSleep() { }
            public void RestoreDefault() { }
        }

        private sealed class NoInput : IUserInputMonitor
        {
            public uint LastInputTick { get { return 0; } }
        }

        private sealed class FakeLockState : ISessionLockState
        {
            public bool? Locked = true;
            public bool? IsLocked() { return Locked; }
        }

        private sealed class FakePrompt : IReturnPrompt
        {
            public event EventHandler Confirmed;
            public event EventHandler Dismissed;
            public event EventHandler Tick;
            public void Show(string message, bool canDismiss) { }
            public void Press() { if (Confirmed != null) Confirmed(this, EventArgs.Empty); }
            public void OneSecond() { if (Tick != null) Tick(this, EventArgs.Empty); }
            public void Close() { if (Dismissed != null) Dismissed(this, EventArgs.Empty); }
            public void Dispose() { }
        }

        private sealed class FakeSignal : IPresenceSignal
        {
            public DateTime? BackAt;
            public bool BackFails;
            public Action DuringBack;
            public bool WroteAway { get { return true; } }
            public DateTime? BackSinceUtc() { return BackAt; }

            public PresenceSignalResult Away()
            {
                return new PresenceSignalResult(PresenceSignalOutcome.Changed, "away");
            }

            public PresenceSignalResult Back()
            {
                if (DuringBack != null) DuringBack();
                return new PresenceSignalResult(BackFails ? PresenceSignalOutcome.Failed : PresenceSignalOutcome.Unchanged, "back");
            }
        }

        private sealed class Rig : IDisposable
        {
            private readonly string _path = Path.Combine(Path.GetTempPath(),
                "afklocker-overlap-test-" + Guid.NewGuid().ToString("N") + ".txt");
            private readonly string _returned = @"Local\AFKLocker.Test." + Guid.NewGuid().ToString("N");
            public readonly FakePowerConfiguration Power = new FakePowerConfiguration();
            public readonly FakeLockState LockState = new FakeLockState();

            public Rig()
            {
                Power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Sleep);
                Power.Set(PowerSettings.LidCloseDc, (uint)LidAction.Sleep);
            }

            public AfkSession Start(FakePrompt prompt, IPresenceSignal signal = null, AfkMode mode = AfkMode.Protected)
            {
                var options = new AfkOptions(mode, signal, delegate { return prompt; }, LockState)
                {
                    ReturnEventName = _returned
                };
                return AfkSession.Start(new FakeSessionLocker(), new FakeDisplayController(), new NoInput(),
                    new TemporaryPowerMode(Power, new NoSleep(), _path), null, null, true, options);
            }

            /// <summary>Lets the real once-a-second check see the lock state it is given.</summary>
            public void Unlock(params AfkSession[] sessions)
            {
                LockState.Locked = true;
                foreach (AfkSession s in sessions) ((DisplayBlanker)s.ScreensForTest).TickForTest();
                LockState.Locked = false;
                foreach (AfkSession s in sessions)
                {
                    ((DisplayBlanker)s.ScreensForTest).TickForTest();
                    ((DisplayBlanker)s.ScreensForTest).TickForTest();
                }
            }

            public void Dispose()
            {
                foreach (string path in new[] { _path, _path + ".lock", _path + ".tmp" }) File.Delete(path);
            }
        }

        [Test("one I'm back ends every AFK session that was left open, whichever window it is pressed in")]
        private static void OneReturnEndsAll()
        {
            foreach (bool pressFirst in new[] { true, false })
            {
                FakePrompt one = new FakePrompt(), two = new FakePrompt();
                using (var rig = new Rig())
                using (AfkSession first = rig.Start(one))
                {
                    rig.Unlock(first);
                    using (AfkSession second = rig.Start(two))
                    {
                        rig.Unlock(first, second);
                        (pressFirst ? one : two).Press();
                        (pressFirst ? two : one).OneSecond();
                        Assert.True(first.HasFinished, "the first session ended, first pressed: " + pressFirst);
                        Assert.True(second.HasFinished, "the second session ended, first pressed: " + pressFirst);
                        Assert.Equal((uint)LidAction.Sleep, rig.Power.Get(PowerSettings.LidCloseAc), "the lid is the user's again");
                    }
                }
            }
        }

        [Test("a return is over once made: the next absence does not end with it")]
        private static void AnOldReturnDoesNotEndTheNextAbsence()
        {
            FakePrompt one = new FakePrompt(), two = new FakePrompt(), three = new FakePrompt();
            using (var rig = new Rig())
            using (AfkSession first = rig.Start(one))
            using (AfkSession second = rig.Start(two))
            {
                rig.Unlock(first, second);
                one.Press();
                using (AfkSession next = rig.Start(three)) // away again while the second one has not looked yet
                {
                    rig.Unlock(next);
                    three.OneSecond();
                    Assert.False(next.HasFinished, "still away");
                }
            }
        }

        [Test("an absence started while the last return is still being saved does not end with it")]
        private static void AReturnBeingSavedDoesNotEndTheNextAbsence()
        {
            foreach (bool fails in new[] { false, true })
            {
                FakePrompt one = new FakePrompt(), two = new FakePrompt();
                AfkSession next = null;
                using (var rig = new Rig())
                {
                    var signal = new FakeSignal { BackFails = fails };
                    signal.DuringBack = delegate { if (next == null) next = rig.Start(two); };
                    using (AfkSession first = rig.Start(one, signal))
                    {
                        rig.Unlock(first);
                        one.Press();
                        using (next)
                        {
                            rig.Unlock(next);
                            two.OneSecond();
                            Assert.False(next.HasFinished, "still away, the save failed: " + fails);
                        }
                    }
                }
            }
        }

        [Test("a standard window left open does not pass on a return made behind the next lock")]
        private static void AStandardWindowDoesNotEndTheNextAbsence()
        {
            FakePrompt one = new FakePrompt(), two = new FakePrompt();
            var signal = new FakeSignal();
            using (var rig = new Rig())
            using (AfkSession first = rig.Start(one, signal, AfkMode.Standard))
            {
                rig.Unlock(first); // standard AFK is over; its window asks about the presence
                Assert.False(first.HasFinished, "asking");
                using (AfkSession next = rig.Start(two, signal))
                {
                    signal.BackAt = DateTime.UtcNow; // from a phone, behind the lock screen
                    Thread.Sleep(30);
                    rig.Unlock(next);
                    one.OneSecond();
                    two.OneSecond();
                    Assert.True(first.HasFinished, "nothing left to ask");
                    Assert.False(next.HasFinished, "still away");
                }
            }
        }

        [Test("with a real AFKSwitch state file: a return written by the switch ends protected AFK and is left as it is")]
        private static void TheRealStateFileEndsIt()
        {
            string folder = Path.Combine(Path.GetTempPath(), "afklocker-state-test-" + Guid.NewGuid().ToString("N"));
            string state = Path.Combine(folder, "state.json");
            Directory.CreateDirectory(folder);
            try
            {
                File.WriteAllText(state, "{\"version\":2,\"status\":\"available\",\"since\":\"2026-01-01T00:00:00.000Z\",\"context\":null,\"generation\":5}");
                var prompt = new FakePrompt();
                using (var rig = new Rig())
                using (AfkSession session = rig.Start(prompt, new AfkSwitchSignal(folder)))
                {
                    ((DisplayBlanker)session.ScreensForTest).TickForTest();
                    Assert.True(SpinWait.SpinUntil(delegate { return session.PresenceResult != null; }, 5000), "away written");
                    Assert.True(File.ReadAllText(state).Contains("afk"), "in the file");
                    rig.Unlock(session);
                    prompt.OneSecond();
                    Assert.False(session.HasFinished, "still away");

                    Thread.Sleep(30);
                    string back = "{\"version\":2,\"status\":\"available\",\"since\":\""
                        + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") + "\",\"context\":null,\"generation\":7}";
                    File.WriteAllText(state, back);
                    prompt.OneSecond();
                    Assert.True(session.HasFinished, "back");
                    Assert.Equal(back, File.ReadAllText(state), "the switch's own record");
                }
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        [Test("a window left open after a return that could not be saved never ends the next absence")]
        private static void ALeftoverWindowDoesNotEndTheNextAbsence()
        {
            foreach (bool closed in new[] { true, false })
            {
                FakePrompt one = new FakePrompt(), two = new FakePrompt();
                var signal = new FakeSignal { BackFails = true };
                using (var rig = new Rig())
                using (AfkSession first = rig.Start(one, signal))
                {
                    rig.Unlock(first);
                    one.Press(); // not saved: the window stays
                    Assert.False(first.HasFinished, "still asking");
                    using (AfkSession next = rig.Start(two, signal))
                    {
                        signal.BackAt = DateTime.UtcNow; // from a phone, behind the lock screen
                        Thread.Sleep(30);
                        rig.Unlock(next);
                        if (closed) one.Close();
                        else one.OneSecond();
                        two.OneSecond();
                        Assert.True(first.HasFinished, "the old window is done");
                        Assert.False(next.HasFinished, "still away, old window closed by hand: " + closed);
                    }
                }
            }
        }

        [Test("a damaged recovery file is set aside, so AFK still starts and still restores the lid")]
        private static void DamagedSnapshotIsSetAside()
        {
            string path = Path.Combine(Path.GetTempPath(), "afklocker-damaged-test-" + Guid.NewGuid().ToString("N") + ".txt");
            var power = new FakePowerConfiguration();
            power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Sleep);
            power.Set(PowerSettings.LidCloseDc, (uint)LidAction.Sleep);
            try
            {
                File.WriteAllText(path, new string('\0', 40)); // what a power cut can leave
                using (var mode = new TemporaryPowerMode(power, new NoSleep(), path))
                {
                    mode.Enter();
                    Assert.Equal((uint)LidAction.DoNothing, power.Get(PowerSettings.LidCloseAc), "AFK holds the lid");
                }
                Assert.Equal((uint)LidAction.Sleep, power.Get(PowerSettings.LidCloseAc), "and gives it back");

                // The repair at sign-in has nobody else to tell: it says so once, and only once.
                File.WriteAllText(path, "not a snapshot");
                var repair = new TemporaryPowerMode(power, new NoSleep(), path);
                Assert.Throws<PowerConfigurationException>(delegate { repair.Recover(); }, "the loss is reported");
                repair.Recover();
                Assert.False(repair.HasPendingRestore, "nothing is pending any more");
                Assert.True(File.Exists(path + ".damaged"), "the file is kept for a look");
            }
            finally
            {
                foreach (string p in new[] { path, path + ".lock", path + ".tmp", path + ".damaged" }) File.Delete(p);
            }
        }

        [Test("the I'm back window comes back at the next unlock even when something closed it")]
        private static void PromptIsRebuiltWhenGone()
        {
            using (var prompt = new ReturnPromptWindow { KeepHidden = true })
            {
                prompt.Show(AfkSession.ProtectedMessage, false);
                prompt.FormForTest.Dispose();
                prompt.Show(AfkSession.ProtectedMessage, false);
                Assert.False(prompt.FormForTest.IsDisposed, "a new window");
                Assert.False(prompt.FormForTest.Visible, "never visible");
            }
        }

        [Test("AFK times do not follow a changed PC clock")]
        private static void MonotonicClock()
        {
            DateTime before = AfkClock.Now();
            Thread.Sleep(60);
            TimeSpan passed = AfkClock.Now() - before;
            Assert.True(passed > TimeSpan.Zero && passed < TimeSpan.FromSeconds(30), "it moves forward: " + passed);
            // Counted from the start of Windows, not read from the calendar.
            Assert.True(Math.Abs((AfkClock.Now() - DateTime.MinValue).TotalMilliseconds - AfkClock.TicksForTest()) < 1000,
                "milliseconds since Windows started");
        }
    }
}
