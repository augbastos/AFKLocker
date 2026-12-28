using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    /// <summary>
    /// The presence signal inside an AFK session: away only after the lock is
    /// confirmed, back only after the explicit button. Fakes only: no real
    /// lock, display, prompt window or AFKSwitch folder.
    /// </summary>
    internal static class PresenceReturnTests
    {
        private sealed class FakeSignal : IPresenceSignal
        {
            public int AwayCount;
            public int BackCount;
            public int AwayDelay;
            public bool BackFails;
            private volatile bool _wroteAway;
            public DateTime? BackAt;

            public bool WroteAway { get { return _wroteAway; } }
            public DateTime? BackSinceUtc() { return BackAt; }

            public PresenceSignalResult Away()
            {
                Interlocked.Increment(ref AwayCount);
                Thread.Sleep(AwayDelay);
                _wroteAway = true;
                return new PresenceSignalResult(PresenceSignalOutcome.Changed, "away");
            }

            public PresenceSignalResult Back()
            {
                BackCount++;
                if (BackFails) return new PresenceSignalResult(PresenceSignalOutcome.Failed, "busy");
                _wroteAway = false;
                return new PresenceSignalResult(PresenceSignalOutcome.Changed, "back");
            }
        }

        private sealed class FakePrompt : IReturnPrompt
        {
            public int ShowCount;
            public bool LastCanDismiss;
            public string LastMessage;
            public bool Disposed;

            public event EventHandler Confirmed;
            public event EventHandler Dismissed;
            public event EventHandler Tick;
            public IntPtr Handle { get { return IntPtr.Zero; } }

            public void Show(string message, bool canDismiss)
            {
                ShowCount++;
                LastMessage = message;
                LastCanDismiss = canDismiss;
            }

            public void Confirm() { Confirmed(this, EventArgs.Empty); }
            public void Dismiss() { Dismissed(this, EventArgs.Empty); }
            public void Second() { Tick(this, EventArgs.Empty); }
            public void Dispose() { Disposed = true; }
        }

        private sealed class FakeLockState : ISessionLockState
        {
            public bool? Locked = true;
            public bool? IsLocked() { return Locked; }
        }

        private sealed class FakeExecutionState : IExecutionStateController
        {
            public void PreventSystemSleep() { }
            public void RestoreDefault() { }
        }

        private sealed class FakeInputMonitor : IUserInputMonitor
        {
            public uint LastInputTick { get { return 0; } }
        }

        private sealed class Rig : IDisposable
        {
            public readonly FakeSignal Signal = new FakeSignal();
            public readonly FakePrompt Prompt = new FakePrompt();
            public readonly FakeLockState LockState = new FakeLockState();
            public readonly FakeSessionLocker Locker = new FakeSessionLocker();
            public readonly string SnapshotPath = Path.Combine(Path.GetTempPath(),
                "afklocker-presence-test-" + Guid.NewGuid().ToString("N") + ".txt");
            public readonly FakePowerConfiguration Power = new FakePowerConfiguration();
            public readonly FakeAutostartRegistry SignIn = new FakeAutostartRegistry();
            public readonly string EventName = @"Local\AFKLocker.Test." + Guid.NewGuid().ToString("N");
            public AfkSession Session;
            public bool Finished;

            public Rig(AfkMode mode, bool withPrompt) : this(mode, withPrompt, true)
            {
            }

            /// <param name="lockSession">False: the lid path, which leaves power alone.</param>
            public Rig(AfkMode mode, bool withPrompt, bool lockSession)
            {
                FakePowerConfiguration power = Power;
                power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Sleep);
                power.Set(PowerSettings.LidCloseDc, (uint)LidAction.Sleep);
                FakePrompt prompt = Prompt;
                var options = new AfkOptions(mode, Signal,
                    withPrompt ? (Func<IReturnPrompt>)delegate { return prompt; } : null, LockState)
                {
                    ReturnEventName = EventName
                };
                Session = AfkSession.Start(Locker, new FakeDisplayController(), new FakeInputMonitor(),
                    new TemporaryPowerMode(power, new FakeExecutionState(), SnapshotPath),
                    null, new AfkRecovery(SignIn, @"C:\Tools\AFKLocker.exe"), lockSession, options);
                Session.Finished += delegate { Finished = true; };
            }

            public void ConfirmLockAndWaitForAway()
            {
                Session.OnLockConfirmed();
                for (int i = 0; i < 200 && Signal.AwayCount == 0; i++) Thread.Sleep(10);
            }

            public void Dispose()
            {
                Session.Dispose();
                foreach (string path in new[] { SnapshotPath, SnapshotPath + ".lock", SnapshotPath + ".tmp" })
                {
                    try { File.Delete(path); } catch (IOException) { }
                }
            }
        }

        [Test("away is written only once Windows confirms the lock")]
        private static void AwayWaitsForConfirmedLock()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                Assert.Equal(1, rig.Locker.LockCount, "the session locked");
                Thread.Sleep(50);
                Assert.Equal(0, rig.Signal.AwayCount, "nothing before the confirmation");

                rig.ConfirmLockAndWaitForAway();
                Assert.Equal(1, rig.Signal.AwayCount, "away after the confirmation");
            }
        }

        [Test("standard AFK ending on a signed-in desktop offers I'm back, and pressing it writes back once")]
        private static void StandardReturnNeedsTheButton()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.ConfirmLockAndWaitForAway();
                rig.LockState.Locked = false;

                rig.Session.OnScreensFinishedForTest();
                Assert.Equal(1, rig.Prompt.ShowCount, "offered");
                Assert.True(rig.Prompt.LastCanDismiss, "the standard prompt can be closed");
                Assert.Equal(0, rig.Signal.BackCount, "an unlock alone is not a return");
                Assert.False(rig.Finished, "waits for the answer");

                rig.Prompt.Confirm();
                Assert.Equal(1, rig.Signal.BackCount, "back written");
                Assert.True(rig.Finished, "done");
                Assert.True(rig.Prompt.Disposed, "prompt closed");
            }
        }

        [Test("I'm back stays on screen when the change could not be saved, and works on the next press")]
        private static void FailedReturnCanBeTriedAgain()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.ConfirmLockAndWaitForAway();
                rig.LockState.Locked = false;
                rig.Session.OnScreensFinishedForTest();

                rig.Signal.BackFails = true;
                rig.Prompt.Confirm();
                Assert.False(rig.Finished, "still waiting for the answer");
                Assert.Equal(AfkSession.PresenceFailedMessage, rig.Prompt.LastMessage, "says why");
                Assert.True(rig.Prompt.LastCanDismiss, "can be left as it is");

                rig.Signal.BackFails = false;
                rig.Prompt.Confirm();
                Assert.Equal(2, rig.Signal.BackCount, "tried again");
                Assert.True(rig.Finished, "done");
            }
        }

        [Test("AFK that ends while away is still being written offers I'm back too")]
        private static void SlowAwayStillOffersReturn()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.Signal.AwayDelay = 300;
                rig.LockState.Locked = false;
                rig.ConfirmLockAndWaitForAway();
                rig.Session.OnScreensFinishedForTest();
                Assert.Equal(1, rig.Prompt.ShowCount, "offered");
            }
        }

        [Test("closing the standard prompt leaves presence as it is")]
        private static void DismissLeavesPresence()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.ConfirmLockAndWaitForAway();
                rig.LockState.Locked = false;
                rig.Session.OnScreensFinishedForTest();

                rig.Prompt.Dismiss();
                Assert.Equal(0, rig.Signal.BackCount, "no back");
                Assert.True(rig.Finished, "done");
            }
        }

        [Test("standard AFK ended by input on the lock screen does not offer the button yet")]
        private static void LockScreenWaitsForSignIn()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.ConfirmLockAndWaitForAway();
                rig.Session.OnScreensFinishedForTest();

                Assert.Equal(0, rig.Prompt.ShowCount, "nothing on the lock screen");
                Assert.False(rig.Finished, "waiting for sign-in");
            }
        }

        [Test("an unknown lock state offers the button rather than waiting for an unlock that already happened")]
        private static void UnknownLockStateOffers()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.ConfirmLockAndWaitForAway();
                rig.LockState.Locked = null;
                rig.Session.OnScreensFinishedForTest();

                Assert.Equal(1, rig.Prompt.ShowCount, "offered");
                Assert.False(rig.Finished, "waits for the answer, not for an event");
            }
        }

        // A WTSINFOEXW buffer laid out as measured on Windows 11 x64.
        private static byte[] WtsBuffer(int level, int sessionState, int sessionFlags)
        {
            var data = new byte[20];
            BitConverter.GetBytes(level).CopyTo(data, 0);
            BitConverter.GetBytes(1).CopyTo(data, 8);            // SessionId
            BitConverter.GetBytes(sessionState).CopyTo(data, 12); // WTSActive = 0
            BitConverter.GetBytes(sessionFlags).CopyTo(data, 16);
            return data;
        }

        [Test("the lock flag is read at offset 16, not from the connect state at 12")]
        private static void LockFlagOffset()
        {
            Assert.Equal(false, WindowsSessionLockState.FromBuffer(WtsBuffer(1, 0, 1)), "active and unlocked");
            Assert.Equal(true, WindowsSessionLockState.FromBuffer(WtsBuffer(1, 0, 0)), "active and locked");
            Assert.Equal(null, WindowsSessionLockState.FromBuffer(WtsBuffer(1, 0, -1)), "unknown");
            Assert.Equal(null, WindowsSessionLockState.FromBuffer(WtsBuffer(2, 0, 1)), "undocumented level");
            Assert.Equal(null, WindowsSessionLockState.FromBuffer(new byte[12]), "short buffer");
        }

        [Test("the real lock query never calls the desktop running these tests locked")]
        private static void RealQueryOnThisDesktop()
        {
            // Read-only. A signed-in desktop is unlocked or, on a service host, unknown,
            // unless its lock screen is up: these tests also run on a PC left locked.
            int session = Process.GetCurrentProcess().SessionId;
            bool lockScreen = Array.Exists(Process.GetProcessesByName("LogonUI"),
                delegate(Process p) { return p.SessionId == session; });
            Assert.True(lockScreen || new WindowsSessionLockState().IsLocked() != true, "not locked");
        }

        [Test("without the signal, standard AFK finishes at once with no prompt")]
        private static void NoSignalNoPrompt()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.LockState.Locked = false;
                rig.Session.OnScreensFinishedForTest();

                Assert.Equal(0, rig.Prompt.ShowCount, "nothing to offer");
                Assert.True(rig.Finished, "done");
            }
        }

        [Test("protected AFK offers a prompt that cannot be dismissed, and refuses a return while locked")]
        private static void ProtectedPromptIsSticky()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.ConfirmLockAndWaitForAway();
                rig.Session.OnReturnOffered();

                Assert.Equal(1, rig.Prompt.ShowCount, "offered");
                Assert.False(rig.Prompt.LastCanDismiss, "closing only minimizes");

                rig.Prompt.Confirm(); // the screens still believe the session is locked
                Assert.False(rig.Finished, "no return from a locked session");
                Assert.Equal(0, rig.Signal.BackCount, "presence unchanged");
            }
        }

        /// <summary>The user comes back in the other product, at a time no other look shares.</summary>
        private static void MarkBack(Rig rig)
        {
            Thread.Sleep(30);
            rig.Signal.BackAt = DateTime.UtcNow;
            Thread.Sleep(30);
        }

        /// <summary>Protected AFK, away written, then signed in with the prompt on screen.</summary>
        private static Rig Unlocked(bool backWhileLocked)
        {
            return Unlocked(backWhileLocked, true);
        }

        /// <param name="readable">What Windows answers just before the unlock: locked, or null for no answer.</param>
        private static Rig Unlocked(bool backWhileLocked, bool? readable)
        {
            var rig = new Rig(AfkMode.Protected, true);
            var screens = (DisplayBlanker)rig.Session.ScreensForTest;
            screens.TickForTest(); // Windows reports locked: away is written
            for (int i = 0; i < 200 && !rig.Signal.WroteAway; i++) Thread.Sleep(10);
            if (backWhileLocked || readable == null) MarkBack(rig);
            rig.LockState.Locked = readable;
            screens.TickForTest(); // still locked a second later
            rig.LockState.Locked = false;
            screens.TickForTest();
            screens.TickForTest(); // an unlock counts on the second answer: the prompt is offered
            Assert.Equal(1, rig.Prompt.ShowCount, "offered after the unlock");
            return rig;
        }

        [Test("marking yourself back in the other product, unlocked, ends protected AFK")]
        private static void ReturnFromTheOtherProduct()
        {
            using (Rig rig = Unlocked(false)) // changed before the first look a second later
            {
                MarkBack(rig);
                rig.Prompt.Second();
                Assert.True(rig.Finished, "back at once");
            }
            using (Rig rig = Unlocked(false))
            {
                rig.Prompt.Second();
                Assert.False(rig.Finished, "still away, or a file that cannot be judged");
                MarkBack(rig);
                rig.Prompt.Second();
                Assert.True(rig.Finished, "back");
                Assert.True(rig.Prompt.Disposed, "the window goes too");
            }
        }

        [Test("a return made after signing in counts even when the window came up later")]
        private static void ReturnBeforeTheWindowCounts()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                var screens = (DisplayBlanker)rig.Session.ScreensForTest;
                screens.TickForTest(); // Windows reports locked: away is written
                for (int i = 0; i < 200 && !rig.Signal.WroteAway; i++) Thread.Sleep(10);
                rig.LockState.Locked = false; // signed in, and Windows is slow to show the window
                MarkBack(rig);
                screens.TickForTest();
                screens.TickForTest();
                Assert.Equal(1, rig.Prompt.ShowCount, "offered after the unlock");
                Assert.True(rig.Finished, "the first look already knows");
            }
        }

        [Test("a return that cannot be saved is not tried over and over")]
        private static void FailedReturnIsNotRepeated()
        {
            using (Rig rig = Unlocked(false))
            {
                rig.Signal.BackFails = true; // another writer holds the state
                MarkBack(rig);
                rig.Prompt.Second();
                Assert.True(rig.Finished, "the other product already says back: nothing is left to save");
                Assert.Equal(1, rig.Signal.BackCount, "tried once");
            }
            using (Rig rig = Unlocked(false))
            using (var returned = new EventWaitHandle(false, EventResetMode.ManualReset, rig.EventName))
            {
                rig.Signal.BackFails = true;
                returned.Set(); // the button of another AFKLocker session
                rig.Prompt.Second();
                rig.Prompt.Second();
                Assert.Equal(1, rig.Signal.BackCount, "only the user tries again");
                Assert.False(rig.Finished, "still offered");
                rig.Signal.BackFails = false;
                rig.Prompt.Confirm();
                Assert.True(rig.Finished, "back");
            }
        }

        [Test("a lock state that cannot be read behind the lock screen still counts as locked")]
        private static void UnreadableWhileLockedCountsAsLocked()
        {
            using (Rig rig = Unlocked(false, null))
            {
                rig.Prompt.Second();
                Assert.False(rig.Finished, "the change was made behind the lock screen");
            }
        }

        [Test("a return recorded while locked never ends protected AFK, before or after the unlock")]
        private static void LockedReturnEndsNothing()
        {
            using (Rig rig = Unlocked(true)) // changed before anyone signed in
            {
                rig.Prompt.Second();
                rig.Prompt.Second();
                Assert.False(rig.Finished, "the change was made behind the lock screen");
            }
            using (Rig rig = Unlocked(false))
            {
                rig.Prompt.Second(); // away, seen unlocked
                rig.LockState.Locked = true;
                MarkBack(rig);
                rig.Prompt.Second();
                Assert.False(rig.Finished, "locked");
                rig.LockState.Locked = false;
                rig.Prompt.Second();
                Assert.False(rig.Finished, "unlocking does not make it count");
                MarkBack(rig);
                rig.Prompt.Second();
                Assert.True(rig.Finished, "a new one after the unlock does");
            }
        }

        [Test("random order of locks, looks, stalls and returns: only one made after signing in ends protected AFK")]
        private static void RandomReturns()
        {
            for (int seed = 1; seed <= 30; seed++)
            {
                var random = new Random(seed);
                string log = "seed " + seed + ":";
                using (var rig = new Rig(AfkMode.Protected, true))
                {
                    var screens = (DisplayBlanker)rig.Session.ScreensForTest;
                    Action looks = delegate
                    {
                        for (int i = random.Next(4); i > 0; i--) // none at all: the program is stalled
                        {
                            log += " look";
                            if (rig.Prompt.ShowCount > 0 && random.Next(2) == 0) rig.Prompt.Second();
                            else screens.TickForTest();
                        }
                    };
                    screens.TickForTest();
                    for (int i = 0; i < 200 && !rig.Signal.WroteAway; i++) Thread.Sleep(10);

                    for (int step = 0; step < 10; step++)
                    {
                        bool locked = rig.LockState.Locked == true;
                        switch (random.Next(3))
                        {
                            case 0:
                                log += locked ? " unlock" : " lock";
                                rig.LockState.Locked = !locked;
                                break;
                            case 1:
                                if (!locked) break;
                                log += " back-while-locked";
                                MarkBack(rig);
                                screens.TickForTest(); // a locked session is looked at again before anyone signs in
                                break;
                            default:
                                log += " away";
                                rig.Signal.BackAt = null;
                                break;
                        }
                        looks();
                        Assert.False(rig.Finished, "ended without a return: " + log);
                    }

                    rig.LockState.Locked = false;
                    looks();
                    Assert.False(rig.Finished, "ended by the unlock: " + log);
                    MarkBack(rig);
                    for (int i = 0; i < 3; i++) screens.TickForTest();
                    if (!rig.Finished) rig.Prompt.Second();
                    Assert.True(rig.Finished, "a real return was ignored: " + log);
                }
            }
        }

        [Test("an unknown lock state never lets the other product end protected AFK")]
        private static void UnknownLockStateEndsNothing()
        {
            using (Rig rig = Unlocked(false))
            {
                rig.Prompt.Second();
                rig.LockState.Locked = null;
                MarkBack(rig);
                rig.Prompt.Second();
                Assert.False(rig.Finished, "unknown is not unlocked");
                rig.LockState.Locked = false;
                rig.Prompt.Second();
                Assert.True(rig.Finished, "nor is it locked: the click is not lost");
            }
        }

        [Test("a lock that only the screens saw still rules out what was changed behind it")]
        private static void LockSeenByTheScreensCounts()
        {
            using (Rig rig = Unlocked(false))
            {
                rig.LockState.Locked = true;
                MarkBack(rig);
                ((DisplayBlanker)rig.Session.ScreensForTest).TickForTest(); // the window took no look meanwhile
                rig.LockState.Locked = false;
                rig.Prompt.Second();
                Assert.False(rig.Finished, "the change was made behind the lock screen");
            }
        }

        [Test("the standard prompt goes away when the other product already shows you back")]
        private static void StandardPromptFollowsTheOtherProduct()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.ConfirmLockAndWaitForAway();
                rig.LockState.Locked = false;
                rig.Session.OnScreensFinishedForTest();
                rig.Prompt.Second();
                Assert.False(rig.Finished, "waiting for the answer");
                MarkBack(rig);
                rig.Prompt.Second();
                Assert.True(rig.Finished, "answered in the other product");
            }
        }

        [Test("the standard prompt also goes when you came back in the other product behind the lock screen")]
        private static void StandardPromptAcceptsAnEarlierReturn()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.ConfirmLockAndWaitForAway();
                MarkBack(rig); // from a phone, say
                ((DisplayBlanker)rig.Session.ScreensForTest).TickForTest(); // still locked
                rig.LockState.Locked = false;
                rig.Session.OnScreensFinishedForTest(); // AFK is over: only the presence is left to ask about
                Assert.True(rig.Finished, "nothing to ask");
            }
        }

        [Test("injected: the protected prompt does not claim a lock that was never seen")]
        private static void PromptDoesNotClaimAnUnseenLock()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Session.OnReturnOffered();
                Assert.Equal(AfkSession.UnconfirmedLockMessage, rig.Prompt.LastMessage, "nothing about an absence behind a lock");
            }
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                ((DisplayBlanker)rig.Session.ScreensForTest).TickForTest(); // Windows reports locked
                rig.Session.OnReturnOffered();
                Assert.True(rig.Prompt.LastMessage.StartsWith(
                    AfkSession.ProtectedMessage + "\r\n\r\nAway for less than a minute.\r\n"), rig.Prompt.LastMessage);
                Assert.False(rig.Prompt.LastMessage.Contains(AfkSession.LowBatteryLine), "the battery was fine");
            }
        }

        [Test("injected: the protected prompt says when low battery ended the keep-awake hold, also after mains power returns")]
        private static void PromptReportsLowBattery()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                ((DisplayBlanker)rig.Session.ScreensForTest).TickForTest();
                rig.Session.ScreensForTest.OnPowerSource(1);
                rig.Session.ScreensForTest.OnBatteryPercent(5);
                rig.Session.ScreensForTest.OnPowerSource(0);
                rig.Session.OnReturnOffered();
                Assert.True(rig.Prompt.LastMessage.EndsWith("\r\n" + AfkSession.LowBatteryLine), rig.Prompt.LastMessage);
            }
        }

        [Test("injected: a session that never held power does not say it stopped keeping the PC awake")]
        private static void LidSessionDoesNotReportLowBattery()
        {
            using (var rig = new Rig(AfkMode.Protected, true, false))
            {
                ((DisplayBlanker)rig.Session.ScreensForTest).TickForTest();
                rig.Session.ScreensForTest.OnPowerSource(1);
                rig.Session.ScreensForTest.OnBatteryPercent(5);
                rig.Session.OnReturnOffered();
                Assert.False(rig.Prompt.LastMessage.Contains(AfkSession.LowBatteryLine), rig.Prompt.LastMessage);
            }
        }

        [Test("a session replaced by a newer one never writes back")]
        private static void DisposeNeverWritesBack()
        {
            var rig = new Rig(AfkMode.Protected, true);
            rig.ConfirmLockAndWaitForAway();
            rig.Dispose();

            Assert.Equal(0, rig.Signal.BackCount, "presence left to the next session or the user");
            Assert.True(rig.Finished, "finished");
        }

        [Test("unreadable settings mean standard AFK that still asks Windows whether the lock happened")]
        private static void NoSettingsStillChecksTheLock()
        {
            AfkOptions options = AfkOptions.FromSettings(null);
            Assert.Equal(AfkMode.Standard, options.Mode, "standard");
            Assert.NotNull(options.LockState, "lock state is still read");
        }

        [Test("the AFKSwitch signal is one instance per process")]
        private static void SignalIsShared()
        {
            Assert.True(ReferenceEquals(AfkSwitchSignal.ForCurrentUser(), AfkSwitchSignal.ForCurrentUser()),
                "same instance");
        }

        [Test("injected: mains power returning during AFK holds the lid again, and the end restores it")]
        private static void MainsReturnHoldsPowerAgain()
        {
            var rig = new Rig(AfkMode.Protected, true);
            try
            {
                IDisplayEventSink windows = rig.Session.ScreensForTest;
                windows.OnPowerSource(1);
                windows.OnBatteryPercent(5);
                Assert.Equal((uint)LidAction.Sleep, rig.Power.Get(PowerSettings.LidCloseDc), "released when low");

                // A change the user makes while the hold is released is theirs.
                rig.Power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Hibernate);

                windows.OnPowerSource(0);
                Assert.Equal((uint)LidAction.DoNothing, rig.Power.Get(PowerSettings.LidCloseDc), "held again, DC");
                Assert.Equal((uint)LidAction.DoNothing, rig.Power.Get(PowerSettings.LidCloseAc), "held again, AC");

                windows.OnPowerSource(1); // unplugged again, still low
                Assert.Equal((uint)LidAction.Sleep, rig.Power.Get(PowerSettings.LidCloseDc), "released again");
                windows.OnPowerSource(0);
            }
            finally
            {
                rig.Dispose();
            }
            Assert.Equal((uint)LidAction.Sleep, rig.Power.Get(PowerSettings.LidCloseDc), "restored, DC");
            Assert.Equal((uint)LidAction.Hibernate, rig.Power.Get(PowerSettings.LidCloseAc), "the user's choice");
        }

        [Test("injected: holding power again arms the sign-in recovery another session removed")]
        private static void HoldingAgainArmsRecovery()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                IDisplayEventSink windows = rig.Session.ScreensForTest;
                windows.OnPowerSource(1);
                windows.OnBatteryPercent(5);
                rig.SignIn.Unregister(); // an overlapping session ended with nothing left to restore

                windows.OnPowerSource(0);
                Assert.True(rig.SignIn.IsRegistered, "a crash from here on is repaired at sign-in");
            }
        }

        [Test("input that ends AFK before any lock was seen is reported while Windows says unlocked")]
        private static void EndedBeforeTheLockIsReported()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.LockState.Locked = false;
                rig.Session.OnScreensFinishedForTest();
                Assert.True(rig.Session.LockFailed, "never locked");
                rig.LockState.Locked = true;
                Assert.False(rig.Session.LockFailed, "the lock was only slow");
            }
        }

        [Test("injected: a restore that failed on low battery and succeeded on retry is no longer reported")]
        private static void RetriedRestoreClearsTheError()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                IDisplayEventSink windows = rig.Session.ScreensForTest;
                rig.Power.WriteFailsWithErrorCode = 5;
                windows.OnPowerSource(1);
                windows.OnBatteryPercent(5);
                Assert.NotNull(rig.Session.RestoreError, "the failed restore is reported");

                rig.Power.WriteFailsWithErrorCode = 0;
                windows.OnPowerSource(0);
                Assert.Null(rig.Session.RestoreError, "restored, then held again");
                Assert.Equal((uint)LidAction.DoNothing, rig.Power.Get(PowerSettings.LidCloseDc), "held");
            }
        }

        [Test("low battery gives power back without ending AFK")]
        private static void LowBatteryKeepsAfk()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                Assert.Equal((uint)LidAction.DoNothing, rig.Power.Get(PowerSettings.LidCloseDc), "held during AFK");
                rig.Session.OnLowBattery();
                Assert.Equal((uint)LidAction.Sleep, rig.Power.Get(PowerSettings.LidCloseDc), "Windows' battery action is back");
                Assert.False(rig.Finished, "AFK continues");
                Assert.Equal(0, rig.Signal.BackCount, "presence unchanged");
            }
        }
    }
}
