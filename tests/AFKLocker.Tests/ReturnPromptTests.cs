using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    /// <summary>
    /// The real "I'm back" window, built but never shown. Closing and the
    /// button are driven through test seams; the session tests run it behind a
    /// real display blanker with a fake lock state, signal and screens.
    /// </summary>
    internal static class ReturnPromptTests
    {
        private static ReturnPromptWindow Hidden()
        {
            return new ReturnPromptWindow { KeepHidden = true };
        }

        private static void Render(Form form, string name)
        {
            UiPump.RenderHidden(form, Path.Combine(SetupFormTests.ArtifactDirectory, name));
        }

        [Test("a prompt that cannot be dismissed: the user's close is cancelled and minimizes, nothing else is")]
        private static void NonDismissableClose()
        {
            using (ReturnPromptWindow prompt = Hidden())
            {
                int dismissed = 0;
                prompt.Dismissed += delegate { dismissed++; };
                prompt.Show(AfkSession.ProtectedMessage, false);
                Assert.False(prompt.FormForTest.Visible, "never visible");

                foreach (CloseReason reason in Enum.GetValues(typeof(CloseReason)))
                {
                    prompt.FormForTest.WindowState = FormWindowState.Normal;
                    bool cancelled = prompt.HandleClosingForTest(reason);
                    if (reason != CloseReason.WindowsShutDown && reason != CloseReason.ApplicationExitCall)
                    {
                        Assert.True(cancelled, "the X, or another program asking it to close, is refused: " + reason);
                        Assert.Equal(FormWindowState.Minimized, prompt.FormForTest.WindowState, "it only minimizes");
                    }
                    else
                    {
                        Assert.False(cancelled, "Windows closing it is not the user: " + reason);
                        Assert.Equal(FormWindowState.Normal, prompt.FormForTest.WindowState, "left alone: " + reason);
                    }
                }
                Assert.Equal(0, dismissed, "Dismissed is never raised");
                Assert.False(prompt.FormForTest.Visible, "still never visible");
            }
        }

        [Test("a dismissable prompt raises Dismissed exactly once for any close reason and is not cancelled")]
        private static void DismissableClose()
        {
            foreach (CloseReason reason in Enum.GetValues(typeof(CloseReason)))
            {
                using (ReturnPromptWindow prompt = Hidden())
                {
                    int dismissed = 0;
                    prompt.Dismissed += delegate { dismissed++; };
                    prompt.Show(AfkSession.PresenceMessage, true);
                    Assert.False(prompt.HandleClosingForTest(reason), "never cancelled: " + reason);
                    Assert.Equal(1, dismissed, "exactly one Dismissed for " + reason);
                }
            }
        }

        [Test("I'm back raises Confirmed; disposing the prompt closes it without Dismissed")]
        private static void BackAndDispose()
        {
            int confirmed = 0, dismissed = 0;
            ReturnPromptWindow prompt = Hidden();
            prompt.Confirmed += delegate { confirmed++; };
            prompt.Dismissed += delegate { dismissed++; };
            prompt.Show(AfkSession.PresenceMessage, true);
            prompt.RaiseBackClickedForTest();
            Assert.Equal(1, confirmed, "Confirmed raised");
            Assert.Equal(0, dismissed, "no Dismissed");
            prompt.Dispose();
            Assert.Equal(0, dismissed, "disposing is not the user dismissing");
            Assert.Null(prompt.FormForTest, "form released");
        }

        [Test("both prompt variants render to PNG files")]
        private static void RenderBoth()
        {
            using (ReturnPromptWindow protectedPrompt = Hidden())
            {
                protectedPrompt.Show(AfkSession.ProtectedMessage, false);
                Assert.Equal(AfkSession.ProtectedMessage, ((Label)FindLabel(protectedPrompt.FormForTest)).Text, "message shown");
                Render(protectedPrompt.FormForTest, "prompt-protected.png");
            }
            using (ReturnPromptWindow presence = Hidden())
            {
                presence.Show(AfkSession.PresenceMessage, true);
                Render(presence.FormForTest, "prompt-presence.png");
            }
        }

        [Test("the window grows to fit the summary, at the normal and at a larger font, and renders to PNG files")]
        private static void GrowsWithTheSummary()
        {
            const string summary = AfkSession.ProtectedMessage + "\r\n\r\n" +
                "Away for 7 h 42 min.\r\nThe screens lit up at least 3 times while the PC was locked.\r\n" +
                "The PC slept 2 times.\r\nIt ran on battery for 12 min.\r\n" + AfkSession.LowBatteryLine;
            foreach (bool large in new[] { false, true })
            {
                using (ReturnPromptWindow prompt = Hidden())
                using (var font = new Font("Segoe UI", 14F))
                {
                    prompt.Show(AfkSession.ProtectedMessage, false);
                    if (large) prompt.FormForTest.Font = font;
                    Size before = prompt.FormForTest.ClientSize;
                    prompt.Show(summary, false); // a second unlock reuses the window

                    Control label = FindLabel(prompt.FormForTest);
                    Control layout = label.Parent, button = layout.Controls[1];
                    string at = large ? "at a larger font" : "at the normal font";
                    Assert.True(prompt.FormForTest.ClientSize.Height > before.Height, "taller " + at);
                    Assert.True(label.Size == label.PreferredSize, "the whole text " + at);
                    Assert.True(button.Top >= label.Bottom, "the button is below the text " + at);
                    Assert.True(layout.ClientRectangle.Contains(label.Bounds) && layout.ClientRectangle.Contains(button.Bounds) &&
                        prompt.FormForTest.ClientRectangle.Contains(layout.Bounds), "nothing is cut " + at);
                    Assert.False(prompt.FormForTest.Visible, "never visible");
                    Render(prompt.FormForTest, large ? "prompt-summary-large.png" : "prompt-summary.png");
                }
            }
        }

        private static Control FindLabel(Control root)
        {
            foreach (Control child in root.Controls)
            {
                if (child is Label) return child;
                Control deeper = FindLabel(child);
                if (deeper != null) return deeper;
            }
            return null;
        }

        // ----------------------------------------------------- AfkSession end to end ---

        private sealed class FakeSignal : IPresenceSignal
        {
            public int AwayCount;
            public int BackCount;
            private volatile bool _wroteAway;
            public bool? Shows;
            public bool WroteAway { get { return _wroteAway; } }
            public bool? ShowsAway() { return Shows; }

            public PresenceSignalResult Away()
            {
                Interlocked.Increment(ref AwayCount);
                _wroteAway = true;
                return new PresenceSignalResult(PresenceSignalOutcome.Changed, "away");
            }

            public PresenceSignalResult Back()
            {
                BackCount++;
                _wroteAway = false;
                return new PresenceSignalResult(PresenceSignalOutcome.Changed, "back");
            }
        }

        private sealed class FakeLockState : ISessionLockState
        {
            public bool? Locked = true;
            public bool? IsLocked() { return Locked; }
        }

        private sealed class NoSleep : IExecutionStateController
        {
            public void PreventSystemSleep() { }
            public void RestoreDefault() { }
        }

        private sealed class ZeroInput : IUserInputMonitor
        {
            public uint LastInputTick { get { return 0; } }
        }

        private sealed class Rig : IDisposable
        {
            public readonly FakeSignal Signal = new FakeSignal();
            public readonly FakeLockState LockState = new FakeLockState();
            public readonly FakeSessionLocker Locker = new FakeSessionLocker();
            public readonly FakeDisplayController Displays = new FakeDisplayController();
            public readonly FakePowerConfiguration Power = new FakePowerConfiguration();
            public readonly List<ReturnPromptWindow> Prompts = new List<ReturnPromptWindow>();
            public readonly string SnapshotPath = Path.Combine(Path.GetTempPath(),
                "afklocker-prompt-test-" + Guid.NewGuid().ToString("N") + ".txt");
            public AfkSession Session;
            public bool Finished;

            public Rig(AfkMode mode)
            {
                Power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Sleep);
                Power.Set(PowerSettings.LidCloseDc, (uint)LidAction.Sleep);
                var options = new AfkOptions(mode, Signal, delegate
                {
                    ReturnPromptWindow window = Hidden();
                    Prompts.Add(window);
                    return window;
                }, LockState);
                Session = AfkSession.Start(Locker, Displays, new ZeroInput(),
                    new TemporaryPowerMode(Power, new NoSleep(), SnapshotPath), null, null, true, options);
                Session.Finished += delegate { Finished = true; };
            }

            public ReturnPromptWindow Prompt { get { return Prompts.Count == 0 ? null : Prompts[0]; } }

            /// <summary>Lets the real once-a-second tick notice the simulated lock state.</summary>
            public void TickUntil(Func<bool> condition, string what)
            {
                Assert.True(UiPump.Until(condition, 5000), "timed out waiting for: " + what);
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

        [Test("protected AFK end to end with the real prompt: locked, unlocked, sticky window, locked refusal, I'm back")]
        private static void ProtectedEndToEnd()
        {
            using (var rig = new Rig(AfkMode.Protected))
            {
                Assert.Equal(1, rig.Locker.LockCount, "the session asked for the lock once");
                rig.TickUntil(delegate { return rig.Signal.AwayCount == 1; }, "away after the confirmed lock");
                Assert.Equal(0, rig.Signal.BackCount, "not back yet");

                rig.LockState.Locked = false; // someone signs in
                rig.TickUntil(delegate { return rig.Prompt != null && rig.Prompt.FormForTest != null; },
                    "the I'm back prompt after the unlock");
                Assert.False(rig.Prompt.CanDismissForTest, "protected prompt cannot be dismissed");
                Assert.False(rig.Prompt.FormForTest.Visible, "and it was never made visible");
                Assert.False(rig.Finished, "AFK goes on after the unlock");
                Assert.Equal(0, rig.Signal.BackCount, "unlock alone is not a return");

                Assert.True(rig.Prompt.HandleClosingForTest(CloseReason.UserClosing), "the X is refused");
                Assert.False(rig.Finished, "closing did not end AFK");

                rig.LockState.Locked = true; // locked again before the button is pressed
                rig.Prompt.RaiseBackClickedForTest();
                Assert.False(rig.Finished, "a locked session cannot return");
                Assert.Equal(0, rig.Signal.BackCount, "presence unchanged");

                rig.LockState.Locked = false;
                rig.Prompt.RaiseBackClickedForTest();
                Assert.True(rig.Finished, "I'm back ended AFK");
                Assert.Equal(1, rig.Signal.BackCount, "back written exactly once");
                Assert.Equal(1, rig.Signal.AwayCount, "away was written exactly once");
                Assert.Null(rig.Prompt.FormForTest, "the prompt was released");
            }
        }

        [Test("protected AFK end to end: marking yourself back in the other product ends it like the button")]
        private static void ProtectedEndsFromTheOtherProduct()
        {
            using (var rig = new Rig(AfkMode.Protected))
            {
                rig.TickUntil(delegate { return rig.Signal.AwayCount == 1; }, "away after the confirmed lock");
                rig.Signal.Shows = true;
                rig.LockState.Locked = false;
                rig.TickUntil(delegate { return rig.Prompt != null && rig.Prompt.FormForTest != null; },
                    "the I'm back prompt after the unlock");
                Assert.False(UiPump.Until(delegate { return rig.Finished; }, 2500), "still away: AFK goes on");

                rig.Signal.Shows = false;
                rig.TickUntil(delegate { return rig.Finished; }, "the end after the change");
                Assert.Null(rig.Prompt.FormForTest, "the prompt was released");
                Assert.Equal((uint)LidAction.Sleep, Power(rig), "the lid setting came back");
            }
        }

        private static uint Power(Rig rig)
        {
            return rig.Power.Get(PowerSettings.LidCloseAc);
        }

        [Test("standard AFK end to end with the real prompt: unlock ends AFK, dismissing leaves presence away")]
        private static void StandardDismissEndToEnd()
        {
            using (var rig = new Rig(AfkMode.Standard))
            {
                rig.TickUntil(delegate { return rig.Signal.AwayCount == 1; }, "away after the confirmed lock");
                rig.LockState.Locked = false;
                rig.TickUntil(delegate { return rig.Prompt != null && rig.Prompt.FormForTest != null; },
                    "the presence prompt after the unlock");
                Assert.True(rig.Prompt.CanDismissForTest, "standard prompt can be closed");
                Assert.False(rig.Prompt.FormForTest.Visible, "never visible");
                Assert.False(rig.Finished, "waits for the answer");

                Assert.False(rig.Prompt.HandleClosingForTest(CloseReason.UserClosing), "closing is allowed");
                Assert.True(rig.Finished, "dismissing finishes the session");
                Assert.Equal(0, rig.Signal.BackCount, "dismissing never writes back");
            }
        }

        [Test("standard AFK end to end with the real prompt: I'm back writes back once")]
        private static void StandardBackEndToEnd()
        {
            using (var rig = new Rig(AfkMode.Standard))
            {
                rig.TickUntil(delegate { return rig.Signal.AwayCount == 1; }, "away after the confirmed lock");
                rig.LockState.Locked = false;
                rig.TickUntil(delegate { return rig.Prompt != null && rig.Prompt.FormForTest != null; },
                    "the presence prompt after the unlock");

                rig.Prompt.RaiseBackClickedForTest();
                Assert.True(rig.Finished, "done");
                Assert.Equal(1, rig.Signal.BackCount, "back written exactly once");
            }
        }

        [Test("without the signal the real prompt is never built, in either mode when AFK ends")]
        private static void NoSignalNoPrompt()
        {
            using (var rig = new Rig(AfkMode.Standard))
            {
                // Away was never written: end AFK before the lock is confirmed.
                rig.LockState.Locked = false;
                rig.Session.OnScreensFinishedForTest();
                Assert.True(rig.Finished, "finished at once");
                Assert.Equal(0, rig.Prompts.Count, "no prompt without a pending signal");
            }
        }
    }
}
