using System;
using System.IO;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    /// <summary>
    /// The display blanker over long sequences: a simulated clock, simulated
    /// lock state, input and displays, and injected events - the test calls the
    /// sink that Windows' messages would reach. The message loop is never pumped,
    /// so nothing Windows sends is delivered. Nothing is locked or turned off.
    /// </summary>
    internal static class SimulatedSessionTests
    {
        private sealed class FakeLockState : ISessionLockState
        {
            public bool? Locked = true;
            public bool? IsLocked() { return Locked; }
        }

        private sealed class FakeInput : IUserInputMonitor
        {
            public uint Tick = 1000;
            public uint LastInputTick { get { return Tick; } }
        }

        private sealed class Rig : IDisposable
        {
            public DateTime Now = new DateTime(2030, 1, 1, 22, 0, 0, DateTimeKind.Utc);
            public readonly FakeLockState Windows = new FakeLockState();
            public readonly FakeInput Input = new FakeInput();
            public readonly FakeSessionLocker Locker = new FakeSessionLocker();
            public readonly FakeDisplayController Displays = new FakeDisplayController();
            public readonly DisplayBlanker Blanker;
            public int LockConfirmed;
            public int ReturnOffered;
            public int Finished;

            public Rig(AfkMode mode, bool? locked)
            {
                Windows.Locked = locked;
                Blanker = new DisplayBlanker(Displays, Input, mode, Locker, Windows,
                    delegate { return Now; }, 10);
                Blanker.LockConfirmed += delegate { LockConfirmed++; };
                Blanker.ReturnOffered += delegate { ReturnOffered++; };
                Blanker.Finished += delegate { Finished++; };
                Assert.True(Blanker.Start(), "started");
            }

            public IDisplayEventSink Sink { get { return Blanker; } }

            /// <summary>One simulated second at a time, each with its tick.</summary>
            public void Run(int seconds)
            {
                for (int i = 0; i < seconds; i++)
                {
                    Now = Now.AddSeconds(1);
                    Blanker.TickForTest();
                }
            }

            /// <summary>Two settings report each display change, so it always arrives twice.</summary>
            public void Screens(DisplayState state)
            {
                Sink.OnDisplayState(state);
                Sink.OnDisplayState(state);
            }

            /// <summary>Locked, and dark two seconds later.</summary>
            public void LockAndDarken()
            {
                Windows.Locked = true;
                Run(2);
                Screens(DisplayState.Off);
            }

            /// <summary>The person wakes the screens and signs in, in ten seconds.</summary>
            public void SignIn()
            {
                Input.Tick++;
                Screens(DisplayState.On);
                Run(8);
                Windows.Locked = false;
                Run(2);
            }

            public void Dispose()
            {
                Blanker.Dispose();
            }
        }

        // --- seeded random days ------------------------------------------------

        /// <summary>
        /// A simulated PC for one random run: Windows' real lock state (locks
        /// that fail, or are accepted and never complete), the physical lid,
        /// input and a monitor that may re-detect itself after an off request.
        /// </summary>
        private sealed class Day : ISessionLocker, ISessionLockState, IUserInputMonitor, IDisplayController
        {
            private readonly int _seed;
            private readonly AfkMode _mode;
            private readonly Random _random;
            private int _second;
            private bool _locked;
            private int _lockDue = -1;
            private uint _inputTick = 1000;
            private int _lastInput = -1000;
            private bool _lidOpenNow;      // the physical lid
            private LidState _reading;     // the last reading delivered
            private bool _openedSeen;      // an opening delivered as a transition
            private bool _lit = true;
            private int _darkDueSince = -1;
            private int _requests;
            private bool _echoes;
            private int _echoAt = -1;
            private bool _returning;
            private bool _finished;
            private string _violation; // the first one; a handler must not throw inside the blanker

            public int Confirmed;
            public int NeverCompleted;
            public int Relocks;
            public int Returns;
            public bool RanToTheEnd;

            public Day(int seed, AfkMode mode)
            {
                _seed = seed;
                _mode = mode;
                _random = new Random(seed * 2 + (mode == AfkMode.Protected ? 1 : 0));
            }

            bool? ISessionLockState.IsLocked() { return _locked; }

            uint IUserInputMonitor.LastInputTick { get { return _inputTick; } }

            void ISessionLocker.Lock()
            {
                Relocks++;
                if (!RequestLock()) throw new InvalidOperationException("Windows refused the lock");
            }

            void IDisplayController.TurnOff()
            {
                // Judged at the moment of the request.
                Check(!_openedSeen, "asked for dark with the lid open");
                // The one allowance: the first lock is still pending.
                Check(_locked || (Confirmed == 0 && _second <= DisplayBlankPolicy.LockConfirmTimeout.TotalSeconds),
                    "asked for dark while unlocked");
                _requests++;
                _lit = false;
                _darkDueSince = -1;
                if (_echoes) _echoAt = _second + 1 + _random.Next(3);
            }

            void IDisplayController.TurnOn() { _lit = true; }

            /// <summary>False: refused. True: it completes within seconds, or silently never.</summary>
            private bool RequestLock()
            {
                int roll = _random.Next(10);
                if (roll == 0) return false;
                if (roll <= 2) NeverCompleted++;
                else _lockDue = _second + _random.Next(5);
                return true;
            }

            private void Check(bool condition, string invariant)
            {
                if (!condition && _violation == null)
                    _violation = invariant + " | seed=" + _seed + " mode=" + _mode + " second=" + _second;
            }

            private void Require(bool condition, string invariant)
            {
                Check(condition, invariant);
                if (_violation != null) Assert.True(false, _violation);
            }

            private bool Chance(int oneIn)
            {
                return _random.Next(oneIn) == 0;
            }

            private void Input(IDisplayEventSink windows)
            {
                _inputTick++;
                _lastInput = _second;
                _lit = true;
                windows.OnDisplayState(DisplayState.On);
            }

            private void Lid(IDisplayEventSink windows)
            {
                LidState state = _lidOpenNow ? LidState.Opened : LidState.Closed;
                if (state != _reading)
                {
                    _openedSeen = _lidOpenNow;
                    if (_lidOpenNow) _lit = true;
                }
                _reading = state;
                windows.OnLid(state);
            }

            public void Run()
            {
                DateTime now = new DateTime(2030, 1, 1, 18, 0, 0, DateTimeKind.Utc);
                var blanker = new DisplayBlanker(this, this, _mode, this, this, delegate { return now; }, 10);
                blanker.LockConfirmed += delegate
                {
                    Check(_locked, "lock confirmed (and presence away) while Windows is not locked");
                    Confirmed++;
                };
                bool disposing = false;
                blanker.Finished += delegate
                {
                    if (disposing) return;
                    Check(_mode == AfkMode.Standard || _returning, "protected AFK ended without Return");
                    _finished = true;
                };

                RequestLock();                      // the activating lock
                _echoes = Chance(3);
                _lidOpenNow = Chance(2);
                _reading = _lidOpenNow ? LidState.Opened : LidState.Closed;
                using (blanker)
                {
                    Require(blanker.Start(), "started");
                    IDisplayEventSink windows = blanker;
                    windows.OnLid(_reading);        // registration's sync reading

                    int seconds = (20 + _random.Next(5)) * 3600;
                    bool percentLow = false;
                    int quietRequests = 0;
                    // Standard AFK ends on input or unlock, so those stay rare
                    // enough for most runs to see a long stretch of the day.
                    int inputOneIn = _mode == AfkMode.Standard ? 60000 : 900;

                    for (_second = 1; _second <= seconds && !_finished; _second++)
                    {
                        now = now.AddSeconds(1);
                        if (_lockDue >= 0 && _second >= _lockDue)
                        {
                            _locked = true;
                            _lockDue = -1;
                        }
                        bool unlocking = _locked && Chance(inputOneIn * 2);
                        if (unlocking) _locked = false;
                        else if (!_locked && Chance(2000)) _locked = true; // Win+L

                        int before = _requests;
                        blanker.TickForTest();      // reads the real lock state first
                        bool quiet = true;
                        if (unlocking)
                        {
                            // Windows also announces an unlock at once. Only the slower poll is
                            // simulated here, so nothing else happens in that second.
                            Input(windows);
                            continue;
                        }

                        if (Chance(inputOneIn)) { quiet = false; Input(windows); }
                        if (Chance(900)) { quiet = false; _lidOpenNow = !_lidOpenNow; Lid(windows); }
                        if (Chance(900)) { quiet = false; Lid(windows); } // Windows repeats a reading
                        if (Chance(3000))
                        {
                            quiet = false;          // sleep and wake; the lid may have moved
                            bool moved = Chance(2);
                            if (moved) _lidOpenNow = !_lidOpenNow;
                            _lit = true;
                            windows.OnResume();
                            if (moved || Chance(2)) Lid(windows);
                        }
                        if (Chance(400) || _second == _echoAt)
                        {
                            quiet = false;
                            _lit = true;
                            windows.OnTopologyChange();
                        }
                        if (Chance(600))
                        {
                            quiet = false;
                            _lit = Chance(2);
                            windows.OnDisplayState(_lit ? DisplayState.On : DisplayState.Off);
                        }
                        if (Chance(1500)) { quiet = false; windows.OnPowerSource(_random.Next(2)); }
                        if (Chance(1500))
                        {
                            quiet = false;
                            percentLow = !percentLow;
                            windows.OnBatteryPercent(percentLow ? 5 : 80);
                        }
                        if (!_locked && Chance(20000))
                        {
                            _returning = true;
                            if (blanker.Return()) Returns++;
                            _returning = false;
                        }
                        Require(true, "no violation so far");
                        if (_finished) break;

                        if (quiet) quietRequests += _requests - before;

                        bool darkDue = _lit && _locked && !_openedSeen &&
                            _second - _lastInput > DisplayBlankPolicy.SignInGrace.TotalSeconds;
                        if (!darkDue) _darkDueSince = -1;
                        else if (_darkDueSince < 0) _darkDueSince = _second;
                        else
                            Require(_second - _darkDueSince <= DisplayBlankPolicy.BackoffInterval.TotalSeconds + 1,
                                "lit, locked and closed, and not asked off for over a minute");
                    }
                    RanToTheEnd = !_finished;

                    // The tick on its own never loops: the slow path plus the burst budget.
                    int bound = _second / 60 + DisplayBlankPolicy.MaxBursts * (_second / 600 + 2);
                    Require(quietRequests <= bound, "unbounded requests: " + quietRequests + " over " + bound);
                    disposing = true;
                }
            }
        }

        private static void RandomDays(AfkMode mode)
        {
            int confirmed = 0, never = 0, relocks = 0, returns = 0, whole = 0;
            for (int seed = 1; seed <= 10; seed++)
            {
                var day = new Day(seed, mode);
                day.Run();
                confirmed += day.Confirmed;
                never += day.NeverCompleted;
                relocks += day.Relocks;
                returns += day.Returns;
                if (day.RanToTheEnd) whole++;
            }

            // The invariants must not be passing over runs that never got there.
            Assert.True(confirmed > 0 && never > 0 && whole > 0,
                mode + ": confirmed " + confirmed + ", never completed " + never + ", whole days " + whole);
            if (mode == AfkMode.Protected)
                Assert.True(relocks > 0 && returns > 0, "relocks " + relocks + ", returns " + returns);
        }

        [Test("simulated days, seeds 1..10, standard mode: lock, lid, monitor, sleep and power invariants")]
        private static void RandomStandardDays()
        {
            RandomDays(AfkMode.Standard);
        }

        [Test("simulated days, seeds 1..10, protected mode: lock, lid, monitor, sleep and power invariants")]
        private static void RandomProtectedDays()
        {
            RandomDays(AfkMode.Protected);
        }

        // --- named sequences -----------------------------------------------------

        [Test("injected: a lock accepted but never completed ends standard AFK instead of darkening the desktop")]
        private static void UnconfirmedLockEndsStandardAfk()
        {
            using (var rig = new Rig(AfkMode.Standard, false))
            {
                rig.Run(60);
                int asked = rig.Displays.TurnOffCount;
                rig.Sink.OnTopologyChange();
                rig.Run(600);

                Assert.Equal(1, rig.Finished, "AFK ended");
                Assert.Equal(0, rig.LockConfirmed, "never confirmed, so never away");
                Assert.Equal(asked, rig.Displays.TurnOffCount, "no darkening of an unlocked desktop");
            }
        }

        [Test("injected: with the lock never confirmed, protected AFK offers I'm back and tries to lock again")]
        private static void UnconfirmedLockInProtectedAfk()
        {
            using (var rig = new Rig(AfkMode.Protected, false))
            {
                rig.Run(60);
                Assert.Equal(1, rig.ReturnOffered, "there is a way back");
                Assert.Equal(0, rig.Finished, "AFK continues");

                int asked = rig.Displays.TurnOffCount;
                rig.Sink.OnTopologyChange();
                rig.Sink.OnDisplayState(DisplayState.On);
                rig.Run(60);
                Assert.Equal(asked, rig.Displays.TurnOffCount, "no darkening of an unlocked desktop");

                rig.Run(5 * 60);
                Assert.Equal(1, rig.Locker.LockCount, "tried again after five idle minutes");
                rig.Windows.Locked = true;
                rig.Run(2);
                Assert.Equal(1, rig.LockConfirmed, "confirmed this time");
                Assert.True(rig.Displays.TurnOffCount > asked, "and only now dark again");
            }
        }

        [Test("injected: a lock that completes late, inside the confirmation window, is still a lock")]
        private static void LateLockIsConfirmed()
        {
            using (var rig = new Rig(AfkMode.Standard, false))
            {
                rig.Run(20);
                rig.Windows.Locked = true;
                rig.Run(120);

                Assert.Equal(1, rig.LockConfirmed, "confirmed");
                Assert.Equal(0, rig.Finished, "AFK continues");
            }
        }

        [Test("injected: one early 'unlocked' answer right after the lock does not end AFK; two in a row do")]
        private static void OneUnlockedAnswerIsNotAnUnlock()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.Run(2);
                rig.Windows.Locked = false;
                rig.Run(1);
                rig.Windows.Locked = true;
                rig.Run(5);
                Assert.Equal(0, rig.Finished, "AFK continues");

                rig.Windows.Locked = false;
                rig.Run(2);
                Assert.Equal(1, rig.Finished, "a real unlock ends it");
            }
        }

        [Test("injected: a lock state Windows will not report ends nothing")]
        private static void UnknownLockStateEndsNothing()
        {
            using (var rig = new Rig(AfkMode.Standard, null))
            {
                rig.Run(600);
                Assert.Equal(0, rig.Finished, "AFK continues");
            }
        }

        [Test("injected: a remote unlock is never locked for being idle; closing the lid locks it, then dark again")]
        private static void RemoteDropInProtectedAfk()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Run(10);
                rig.Sink.OnLid(LidState.Closed);
                rig.Run(600);

                rig.Input.Tick++;           // the remote user types the password
                rig.Run(2);
                rig.Windows.Locked = false;
                rig.Run(2);
                Assert.Equal(1, rig.ReturnOffered, "I'm back offered");

                int asked = rig.Displays.TurnOffCount;
                for (int i = 0; i < 20; i++) // ten minutes of remote work
                {
                    rig.Input.Tick++;
                    rig.Sink.OnDisplayState(DisplayState.On);
                    rig.Sink.OnTopologyChange();
                    rig.Run(30);
                }
                Assert.Equal(0, rig.Locker.LockCount, "not locked while in use");
                Assert.Equal(asked, rig.Displays.TurnOffCount, "never darkened while unlocked");

                rig.Run(2 * 60 * 60);       // the connection drops: no more input
                Assert.Equal(0, rig.Locker.LockCount, "left as the user left it");
                rig.Sink.OnLid(LidState.Opened);
                rig.Sink.OnLid(LidState.Closed);
                rig.Run(2);
                Assert.Equal(1, rig.Locker.LockCount, "closing the lid locks it");

                rig.Windows.Locked = true;
                rig.Run(2);
                Assert.True(rig.Displays.TurnOffCount > asked, "dark again");
                Assert.Equal(0, rig.Finished, "still away");
            }
        }

        [Test("injected: in standard mode remote input ends AFK and nothing locks or darkens afterwards")]
        private static void RemoteInputEndsStandardAfk()
        {
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.Run(600);
                rig.Input.Tick++;
                rig.Run(1);
                Assert.Equal(1, rig.Finished, "AFK ended on the input");

                int asked = rig.Displays.TurnOffCount;
                rig.Windows.Locked = false;
                rig.Sink.OnTopologyChange();
                rig.Run(3600);
                Assert.Equal(0, rig.Locker.LockCount, "the desktop stays as Windows leaves it");
                Assert.Equal(asked, rig.Displays.TurnOffCount, "no more requests");
            }
        }

        // --- the summary of the absence ------------------------------------------

        private const int Minute = 60;
        private const int Hour = 60 * Minute;

        private static void Summary(Rig rig, params string[] lines)
        {
            Assert.Equal(string.Join("\r\n", lines), rig.Blanker.Summary, "the summary");
        }

        [Test("injected: the summary of a quiet night has no problems, and the person's own wake-up is not one")]
        private static void SummaryOfAQuietNight()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Screens(DisplayState.On);
                rig.Sink.OnPowerSource(0);
                rig.LockAndDarken();
                rig.Run(7 * Hour);
                rig.Sink.OnTopologyChange(); // any device change: common, and no proof of a lit screen
                rig.Run(42 * Minute);
                rig.SignIn();

                Assert.Equal(1, rig.ReturnOffered, "I'm back offered");
                Summary(rig, "Away for 7 h 42 min.",
                    "Windows reported the screens off while the PC was locked.",
                    "Windows reported no sleep.");
            }
        }

        [Test("injected: the summary counts relights, sleep and battery time once each, however often they are reported")]
        private static void SummaryOfABadNight()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Screens(DisplayState.On);
                rig.Sink.OnPowerSource(0);
                rig.LockAndDarken();
                for (int i = 0; i < 3; i++)
                {
                    rig.Run(Hour);
                    rig.Screens(DisplayState.On);
                    rig.Screens(DisplayState.Dimmed);
                    rig.Run(2);
                    rig.Screens(DisplayState.Off);
                }
                rig.SignIn();
                Summary(rig, "Away for 3 h 0 min.",
                    "The screens lit up 3 times while the PC was locked.",
                    "Windows reported no sleep.");

                rig.LockAndDarken();
                rig.Sink.OnPowerSource(1);
                rig.Sink.OnPowerSource(1);
                rig.Run(5 * Minute);
                for (int i = 0; i < 2; i++) // asleep on battery: that time is not running time
                {
                    rig.Now = rig.Now.AddHours(1);
                    rig.Sink.OnResume();
                    rig.Run(1);
                    rig.Sink.OnResume();
                    rig.Run(210);
                }
                rig.Sink.OnPowerSource(0);
                rig.Sink.OnPowerSource(0);
                rig.Run(Hour);
                rig.SignIn();
                Summary(rig, "Away for 6 h 12 min.",
                    "The screens lit up 3 times while the PC was locked.",
                    "The PC slept 2 times.",
                    "It ran on battery for 12 min.");
            }
        }

        [Test("injected: a second unlock shows the whole session, and light-ups while unlocked are not counted")]
        private static void SummaryAtASecondUnlock()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Screens(DisplayState.On);
                rig.LockAndDarken();
                rig.Run(Hour);
                rig.SignIn();
                rig.Screens(DisplayState.Off);
                rig.Run(Minute);
                rig.Screens(DisplayState.On);
                rig.Run(Minute);
                rig.LockAndDarken();
                rig.Run(Hour);
                rig.SignIn();
                Assert.Equal(2, rig.ReturnOffered, "offered at both unlocks");
                Summary(rig, "Away for 2 h 2 min.",
                    "Windows reported the screens off while the PC was locked.",
                    "Windows reported no sleep.");

                rig.LockAndDarken();
                rig.Run(Hour);
                rig.Screens(DisplayState.On); // and it stays lit until the person comes
                rig.Run(Hour);
                rig.SignIn();
                Summary(rig, "Away for 4 h 2 min.",
                    "The screens lit up 1 time while the PC was locked.",
                    "Windows reported no sleep.");
            }
        }

        [Test("injected: the lock screen lighting a monitor right after the lock is no light-up, unless it stays on")]
        private static void SummaryAllowsForTheLockScreen()
        {
            foreach (bool staysOn in new[] { false, true })
            {
                using (var rig = new Rig(AfkMode.Protected, true))
                {
                    rig.Screens(DisplayState.On);
                    rig.LockAndDarken();
                    rig.Screens(DisplayState.On);
                    rig.Run(staysOn ? Hour : 3);
                    rig.Screens(DisplayState.Off);
                    rig.Run(7 * Hour);
                    rig.SignIn();
                    Assert.Equal(!staysOn, rig.Blanker.Summary.Contains("Windows reported the screens off"), rig.Blanker.Summary);
                    Assert.False(rig.Blanker.Summary.Contains("lit up"), rig.Blanker.Summary);
                }
            }
        }

        [Test("injected: a short lock before the night does not cost the line about the screens")]
        private static void SummaryAfterAShortLock()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Screens(DisplayState.On);
                rig.Windows.Locked = true;
                rig.Run(20);
                rig.SignIn();
                rig.LockAndDarken();
                rig.Run(7 * Hour);
                rig.SignIn();
                Assert.True(rig.Blanker.Summary.Contains("Windows reported the screens off"), rig.Blanker.Summary);
            }
        }

        [Test("the summary works in the first minutes after Windows starts, when its clock is near zero")]
        private static void SummaryRightAfterStartup()
        {
            DateTime now = DateTime.MinValue.AddSeconds(40);
            var summary = new AbsenceSummary(delegate { return now; });
            summary.Locked();
            summary.Display(DisplayState.Off);
            now = now.AddSeconds(50);
            summary.Unlocked();
            Assert.True(summary.ToString().StartsWith("Away for less than a minute."), summary.ToString());
        }

        [Test("injected: the summary does not call the screens off when they went dark late or never")]
        private static void SummaryLeavesOutTheUnknown()
        {
            using (var rig = new Rig(AfkMode.Protected, true)) // never dark
            {
                rig.Screens(DisplayState.On);
                rig.Run(30);
                rig.SignIn();
                Summary(rig, "Away for less than a minute.", "Windows reported no sleep.");
            }
            using (var rig = new Rig(AfkMode.Protected, true)) // dark much later than the lock
            {
                rig.Screens(DisplayState.On);
                rig.Run(Hour);
                rig.Screens(DisplayState.Off);
                rig.Run(Hour);
                rig.Screens(DisplayState.On);
                rig.Run(2);
                rig.Screens(DisplayState.Off);
                rig.SignIn();
                Summary(rig, "Away for 2 h 0 min.",
                    "The screens lit up at least 1 time while the PC was locked.", "Windows reported no sleep.");
            }
        }
    }
}
