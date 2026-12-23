using System;
using System.IO;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    /// <summary>
    /// The AFK policy against a simulated clock: protected mode, the relight
    /// budget, long absences, battery and relock. Nothing here touches Windows.
    /// </summary>
    internal static class ProtectedAfkTests
    {
        private const uint StartInput = 1000;

        private sealed class Clock
        {
            public DateTime Now = new DateTime(2026, 12, 20, 23, 0, 0, DateTimeKind.Utc);

            public void Advance(TimeSpan by)
            {
                Now += by;
            }
        }

        private static DisplayBlankPolicy Policy(AfkMode mode, Clock clock)
        {
            var policy = new DisplayBlankPolicy(StartInput, mode, delegate { return clock.Now; });
            policy.Begin();
            policy.HandleLid(LidState.Closed); // registration's sync reading
            return policy;
        }

        private static bool IsOff(BlankAction action)
        {
            return action == BlankAction.TurnOff || action == BlankAction.TurnOffOnce;
        }

        [Test("standard AFK still ends on unlock, as before")]
        private static void StandardUnlockStops()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Standard, clock);

            Assert.Equal(BlankAction.Stop, policy.HandleUnlocked(), "standard ends");
            Assert.True(policy.Stopped, "stopped");
        }

        [Test("standard AFK still ends on input once armed, as before")]
        private static void StandardInputStops()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Standard, clock);
            clock.Advance(TimeSpan.FromSeconds(2));

            Assert.Equal(BlankAction.Stop, policy.HandleInput(StartInput + 1, policy.InputArmed), "input ends");
        }

        [Test("protected AFK survives input, lid opening and an unlock")]
        private static void ProtectedSurvivesEverythingButReturn()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Protected, clock);
            clock.Advance(TimeSpan.FromSeconds(2));

            Assert.Equal(BlankAction.Nothing, policy.HandleInput(StartInput + 1, policy.InputArmed), "input");
            Assert.Equal(BlankAction.TurnOn, policy.HandleLid(LidState.Opened), "lid open wakes the screen");
            Assert.Equal(BlankAction.ShowReturn, policy.HandleUnlocked(), "unlock offers the way back");
            Assert.Equal(BlankAction.Nothing, policy.HandleUnlocked(), "a second unlock report is not a second offer");
            Assert.False(policy.Stopped, "AFK continues until the explicit return");

            Assert.Equal(BlankAction.Stop, policy.HandleReturn(), "the explicit return ends it");
            Assert.Equal("you came back", policy.StopReason, "reason");
        }

        [Test("protected AFK keeps a locked screen lit for sign-in after input, then darkens it")]
        private static void SignInGraceThenDark()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Protected, clock);
            clock.Advance(TimeSpan.FromMinutes(30));

            policy.HandleInput(StartInput + 7, true);
            Assert.False(policy.ShouldBeDark, "someone is signing in");
            Assert.Equal(BlankAction.Nothing, policy.HandleDisplayState(DisplayState.On, true), "not fought");
            Assert.Equal(BlankAction.Nothing, policy.HandleTick(true), "tick leaves it during grace");

            clock.Advance(DisplayBlankPolicy.SignInGrace);
            Assert.True(policy.ShouldBeDark, "nobody signed in");
            Assert.Equal(BlankAction.TurnOff, policy.HandleTick(true), "dark again");
        }

        [Test("an unlocked protected session is left lit: a black screen is not protection")]
        private static void UnlockedIsLeftToWindows()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Protected, clock);
            policy.HandleUnlocked();

            Assert.False(policy.ShouldBeDark, "unlocked");
            Assert.Equal(BlankAction.Nothing, policy.HandleDisplayState(DisplayState.On, false), "display on");
            Assert.Equal(BlankAction.Nothing, policy.HandleTopologyChange(), "monitor change");
            Assert.Equal(BlankAction.Nothing, policy.HandleLid(LidState.Opened), "lid");
        }

        [Test("closing the lid on an unlocked protected session locks it at once")]
        private static void LidCloseRelocks()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Protected, clock);
            policy.HandleLid(LidState.Opened);
            policy.HandleUnlocked();
            Assert.Equal(BlankAction.Relock, policy.HandleLid(LidState.Closed), "leaving");
            Assert.Equal(BlankAction.Nothing, policy.HandleLid(LidState.Opened), "opening asks for nothing");

            // Windows refused that lock: it was asked for, so it is asked for again.
            clock.Advance(DisplayBlankPolicy.RelockIdle);
            Assert.Equal(BlankAction.Relock, policy.HandleTick(true), "tried again");

            policy.HandleLocked();
            policy.HandleUnlocked();
            clock.Advance(TimeSpan.FromHours(1));
            Assert.Equal(BlankAction.Nothing, policy.HandleTick(true), "that lock happened: nothing left to retry");
        }

        [Test("closing the lid right after using a locked PC darkens at once: nobody is signing in")]
        private static void LidCloseEndsSignInGrace()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Protected, clock);
            policy.HandleLid(LidState.Closed);
            policy.HandleLid(LidState.Opened);
            clock.Advance(TimeSpan.FromMinutes(10));
            policy.HandleInput(StartInput + 1, true);
            clock.Advance(TimeSpan.FromSeconds(30));

            Assert.Equal(BlankAction.TurnOff, policy.HandleLid(LidState.Closed), "leaving");
            Assert.True(policy.ShouldBeDark, "or the request above is dropped");
        }

        [Test("an unlocked protected session is never locked for being idle")]
        private static void IdleUnlockedSessionStaysUnlocked()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Protected, clock);
            clock.Advance(TimeSpan.FromHours(2));
            policy.HandleLocked();
            policy.HandleUnlocked();

            for (int minute = 0; minute < 12 * 60; minute++)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                Assert.Equal(BlankAction.Nothing, policy.HandleTick(true), "minute " + minute);
            }
            Assert.False(policy.Stopped, "still away");
        }

        [Test("a first lock Windows never completes is retried once per idle period, never in a loop")]
        private static void FailedLockRetryIsBounded()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Protected, clock);
            clock.Advance(DisplayBlankPolicy.LockConfirmTimeout);
            Assert.Equal(BlankAction.ShowReturn, policy.HandleLockNotConfirmed(), "a way back");

            for (int minute = 1; minute < 5; minute++)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                policy.HandleInput(StartInput + (uint)minute, true);
                Assert.Equal(BlankAction.Nothing, policy.HandleTick(true), "in use at minute " + minute);
            }

            int retries = 0;
            for (int second = 0; second < 30 * 60; second++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                if (policy.HandleTick(true) == BlankAction.Relock) retries++;
            }

            Assert.Equal(6, retries, "one per five idle minutes over thirty minutes");
        }

        [Test("relights get at most six bursts per ten minutes, then one request a minute")]
        private static void RelightBudget()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Standard, clock);
            clock.Advance(DisplayBlankPolicy.BurstDuration);

            int bursts = 0, singles = 0, nothing = 0;
            for (int i = 0; i < 120; i++) // a monitor that relights every 5 s for 10 minutes
            {
                BlankAction action = policy.HandleDisplayState(DisplayState.On, true);
                if (action == BlankAction.TurnOff) bursts++;
                else if (action == BlankAction.TurnOffOnce) singles++;
                else nothing++;
                clock.Advance(TimeSpan.FromSeconds(5));
            }

            Assert.Equal(DisplayBlankPolicy.MaxBursts, bursts, "bursts capped");
            Assert.True(singles <= 10 + DisplayBlankPolicy.MaxBursts, "singles are rate-limited: " + singles);
            Assert.True(nothing > 90, "most relights in a storm wait: " + nothing);

            clock.Advance(DisplayBlankPolicy.BurstWindow - TimeSpan.FromSeconds(30));
            Assert.True(policy.HandleDisplayState(DisplayState.On, true) != BlankAction.TurnOff,
                "a relight before a full quiet window earns no new burst");
            clock.Advance(DisplayBlankPolicy.BurstWindow);
            Assert.Equal(BlankAction.TurnOff, policy.HandleDisplayState(DisplayState.On, true),
                "a quiet window restores full bursts");
        }

        [Test("a second monitor appearing or waking is darkened through the topology event")]
        private static void TopologyChangeDarkens()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Standard, clock);
            clock.Advance(TimeSpan.FromHours(4));

            Assert.Equal(BlankAction.TurnOff, policy.HandleTopologyChange(), "external monitor re-detected at night");
            Assert.False(policy.Stopped, "a monitor waking is not a return");
        }

        [Test("after resume a lid reading equal to the last one is synchronization, and the screens are darkened")]
        private static void ResumeResyncs()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Standard, clock);
            clock.Advance(TimeSpan.FromMinutes(10));

            Assert.True(IsOff(policy.HandleResume()), "dark after resume");
            Assert.Equal(BlankAction.Nothing, policy.HandleLid(LidState.Closed), "the repeated reading");
            Assert.True(policy.ShouldBeDark, "still dark");
        }

        [Test("a lid closed after a sleep that began with it open is a close, not synchronization")]
        private static void CloseAfterResumeIsNotSwallowed()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Standard, clock);
            policy.HandleLid(LidState.Opened);
            clock.Advance(TimeSpan.FromHours(1));
            policy.HandleResume();

            Assert.True(IsOff(policy.HandleLid(LidState.Closed)), "dark on the close");
            Assert.False(policy.LidOpen, "the lid is closed");
            Assert.True(policy.ShouldBeDark, "relights are answered again");
        }

        [Test("a lid opened after resume, with no repeated reading first, is an opening")]
        private static void OpenAfterResumeIsNotSwallowed()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Standard, clock);
            clock.Advance(TimeSpan.FromHours(1));
            policy.HandleResume();

            Assert.Equal(BlankAction.TurnOn, policy.HandleLid(LidState.Opened), "the user's opening");
            Assert.False(policy.ShouldBeDark, "never dark with the lid open");
        }

        [Test("a repeated lid reading does nothing: Windows may send a power setting again")]
        private static void RepeatedLidReadingDoesNothing()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Standard, clock);
            clock.Advance(TimeSpan.FromMinutes(1));

            Assert.Equal(BlankAction.Nothing, policy.HandleLid(LidState.Closed), "closed again");
            Assert.Equal(BlankAction.TurnOn, policy.HandleLid(LidState.Opened), "opened");
            Assert.Equal(BlankAction.Nothing, policy.HandleLid(LidState.Opened), "opened again");
        }

        [Test("a monitor that re-detects itself after every off request is asked again within a minute, a bounded number of times")]
        private static void SelfRedetectingMonitorIsBounded()
        {
            foreach (int latencyMs in new[] { 200, 1000, 3000 })
            {
                foreach (AfkMode mode in new[] { AfkMode.Standard, AfkMode.Protected })
                {
                    RedetectingDay(mode, TimeSpan.FromMilliseconds(latencyMs));
                }
            }
        }

        /// <summary>
        /// 24 simulated hours in 200 ms steps. Every off request makes the
        /// monitor re-detect itself after <paramref name="latency"/>, and
        /// Windows goes on reporting the console display as off, so only the
        /// topology event shows that the screen is lit.
        /// </summary>
        private static void RedetectingDay(AfkMode mode, TimeSpan latency)
        {
            var clock = new Clock();
            var policy = Policy(mode, clock);
            string name = mode + ", " + latency.TotalMilliseconds + " ms";

            int requests = 0;
            DateTime? redetectAt = clock.Now + latency; // the activation request
            DateTime? litSince = null;
            Action request = delegate
            {
                requests++;
                redetectAt = clock.Now + latency;
                litSince = null;
            };

            for (int step = 1; step <= 24 * 3600 * 5; step++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(200));
                if (redetectAt.HasValue && clock.Now >= redetectAt.Value)
                {
                    redetectAt = null;
                    litSince = clock.Now;
                    if (IsOff(policy.HandleTopologyChange())) request();
                }
                if (clock.Now < policy.BurstUntilUtc && policy.ShouldBeDark) request(); // the burst timer
                if (step % 5 == 0 && IsOff(policy.HandleTick(false))) request();

                if (litSince.HasValue && clock.Now - litSince.Value > TimeSpan.FromSeconds(61))
                    Assert.True(false, name + ": lit and not asked off since " + litSince.Value);
            }

            Assert.True(requests <= 24 * 60 + 400, name + ": bounded: " + requests);
        }

        [Test("24 hours with the screens staying off costs no display request at all")]
        private static void QuietDayIsSilent()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Protected, clock);
            clock.Advance(DisplayBlankPolicy.BurstDuration);

            int requests = 0;
            for (int second = 0; second < 24 * 3600; second++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                if (IsOff(policy.HandleTick(false))) requests++;
            }

            Assert.Equal(0, requests, "nothing to do");
            Assert.False(policy.Stopped, "still away after 24 h");
        }

        [Test("24 hours with a monitor that never turns off stays within the budget")]
        private static void StuckMonitorDayIsBounded()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Standard, clock);

            int requests = 0;
            for (int second = 0; second < 24 * 3600; second++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                if (IsOff(policy.HandleTick(true))) requests++;
            }

            // Six bursts, then one a minute: about 1,440 a day, never one per second.
            Assert.True(requests <= 24 * 60 + DisplayBlankPolicy.MaxBursts + 1, "bounded: " + requests);
            Assert.True(requests >= 24 * 60 - 1, "but never gives up: " + requests);
        }

        [Test("low battery gives power back once; plugged in or above the level does nothing")]
        private static void BatteryRelease()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Protected, clock);

            Assert.Equal(BlankAction.Nothing, policy.HandleBattery(false, 5, 10), "plugged in");
            Assert.Equal(BlankAction.Nothing, policy.HandleBattery(true, 50, 10), "plenty left");
            Assert.Equal(BlankAction.Nothing, policy.HandleBattery(true, -1, 10), "unknown level");
            Assert.Equal(BlankAction.ReleasePower, policy.HandleBattery(true, 10, 10), "low");
            Assert.Equal(BlankAction.Nothing, policy.HandleBattery(true, 9, 10), "only once");
            Assert.False(policy.Stopped, "the screens and AFK continue");
        }

        [Test("a missing low-battery level never releases power")]
        private static void NoLevelNoRelease()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Standard, clock);
            Assert.Equal(BlankAction.Nothing, policy.HandleBattery(true, 0, -1), "never");
        }

        [Test("a stopped policy answers nothing, whatever arrives")]
        private static void StoppedIsInert()
        {
            var clock = new Clock();
            var policy = Policy(AfkMode.Protected, clock);
            policy.HandleUnlocked();
            policy.HandleReturn();

            Assert.Equal(BlankAction.Nothing, policy.HandleTick(true), "tick");
            Assert.Equal(BlankAction.Nothing, policy.HandleTopologyChange(), "topology");
            Assert.Equal(BlankAction.Nothing, policy.HandleBattery(true, 1, 10), "battery");
            Assert.Equal(BlankAction.Nothing, policy.HandleLocked(), "lock");
            Assert.Equal(BlankAction.Nothing, policy.HandleReturn(), "second return");
        }

        // --- restore only what AFKLocker changed ------------------------------

        private sealed class FakeExecutionState : IExecutionStateController
        {
            public void PreventSystemSleep() { }
            public void RestoreDefault() { }
        }

        private static string NewSnapshotPath()
        {
            return Path.Combine(Path.GetTempPath(),
                "afklocker-protected-test-" + Guid.NewGuid().ToString("N") + ".txt");
        }

        private static void Cleanup(string path)
        {
            foreach (string p in new[] { path, path + ".lock", path + ".tmp" })
            {
                try { File.Delete(p); } catch (IOException) { }
            }
        }

        [Test("a lid action the user changed during AFK is kept at the end")]
        private static void ManualChangeSurvivesRestore()
        {
            var power = new FakePowerConfiguration();
            power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Sleep);
            power.Set(PowerSettings.LidCloseDc, (uint)LidAction.Hibernate);
            string path = NewSnapshotPath();
            try
            {
                using (var mode = new TemporaryPowerMode(power, new FakeExecutionState(), path))
                {
                    mode.Enter();
                    power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Shutdown); // the user, mid-AFK
                }

                Assert.Equal((uint)LidAction.Shutdown, power.Get(PowerSettings.LidCloseAc), "the user's choice wins");
                Assert.Equal((uint)LidAction.Hibernate, power.Get(PowerSettings.LidCloseDc), "ours is undone");
            }
            finally
            {
                Cleanup(path);
            }
        }

        [Test("a lid action that was already Do nothing is not written at all")]
        private static void AlreadyDoNothingIsNotRewritten()
        {
            var power = new FakePowerConfiguration();
            power.Set(PowerSettings.LidCloseAc, (uint)LidAction.DoNothing);
            power.Set(PowerSettings.LidCloseDc, (uint)LidAction.Sleep);
            string path = NewSnapshotPath();
            try
            {
                using (var mode = new TemporaryPowerMode(power, new FakeExecutionState(), path))
                {
                    mode.Enter();
                }

                Assert.Equal((uint)LidAction.DoNothing, power.Get(PowerSettings.LidCloseAc), "unchanged");
                Assert.Equal((uint)LidAction.Sleep, power.Get(PowerSettings.LidCloseDc), "restored");
            }
            finally
            {
                Cleanup(path);
            }
        }

        [Test("the plan's low battery level is read, with a fallback when absent")]
        private static void LowBatteryLevelIsRead()
        {
            var power = new FakePowerConfiguration();
            power.Set(PowerSettings.LowBatteryLevelDc, 12);
            var mode = new TemporaryPowerMode(power, new FakeExecutionState(), NewSnapshotPath());
            Assert.Equal(12, mode.ReadLowBatteryPercent(10), "plan value");

            power.MissingSettings.Add(PowerSettings.LowBatteryLevelDc.Key);
            Assert.Equal(10, mode.ReadLowBatteryPercent(10), "fallback");
        }
    }
}
