using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AFKLocker.Core
{
    public enum DisplayState
    {
        Off = 0,
        On = 1,
        Dimmed = 2
    }

    public enum BlankAction
    {
        Nothing,

        /// <summary>Ask for display-off now and keep asking for a short burst.</summary>
        TurnOff,

        /// <summary>Ask for display-off once, without starting a burst.</summary>
        TurnOffOnce,

        TurnOn,
        Stop,

        /// <summary>Protected AFK saw an unlock: offer the "I'm back" button.</summary>
        ShowReturn,

        /// <summary>
        /// Protected AFK, unlocked: lock Windows. The lid closed, someone touched
        /// a PC in remote use, or Windows did not do an earlier lock.
        /// </summary>
        Relock,

        /// <summary>The battery reached the plan's low level: give power back to Windows.</summary>
        ReleasePower,

        /// <summary>Mains power is back after a release: hold the lid and sleep behaviour again.</summary>
        HoldPower
    }

    /// <summary>
    /// The AFK decision core. Pure: no Windows calls and no timers of its own,
    /// so every rule below runs in tests against a simulated clock.
    ///
    /// Lid-open is a temporary visible state, not the end of AFK. Relights are
    /// answered with bounded effort: a burst per relight, up to
    /// <see cref="MaxBursts"/> bursts, then one request per
    /// <see cref="BackoffInterval"/> until a whole <see cref="BurstWindow"/>
    /// passes with no relight. Nothing here loops forever.
    /// </summary>
    public sealed class DisplayBlankPolicy
    {
        public static readonly TimeSpan InputArmDelay = TimeSpan.FromMilliseconds(1500);
        public static readonly TimeSpan BurstDuration = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan BurstWindow = TimeSpan.FromMinutes(10);
        public const int MaxBursts = 6;
        public static readonly TimeSpan BackoffInterval = TimeSpan.FromSeconds(60);

        /// <summary>Protected AFK: how long input keeps a locked screen lit so someone can sign in.</summary>
        public static readonly TimeSpan SignInGrace = TimeSpan.FromSeconds(60);

        /// <summary>Protected AFK: how long without input before a lock Windows did not do is asked for again.</summary>
        public static readonly TimeSpan RelockIdle = TimeSpan.FromMinutes(5);

        /// <summary>How long Windows gets to confirm the first lock before it counts as not done.</summary>
        public static readonly TimeSpan LockConfirmTimeout = TimeSpan.FromSeconds(30);

        public static readonly TimeSpan GuardLockRetry = TimeSpan.FromSeconds(2);

        public const string LockNotConfirmedReason = "Windows did not lock the session";

        private readonly AfkMode _mode;
        private readonly Func<DateTime> _clock;
        private readonly DateTime _startedUtc;
        private int _bursts;
        private uint _lastInput;
        private DateTime? _lastInputUtc;
        private bool _lidOpen;
        private LidState? _lidReading;
        private bool _relightPending;
        private bool _stopped;
        private bool _locked = true;
        private DateTime _idleSinceUtc;
        private DateTime? _relockNotBeforeUtc; // null: no lock left to retry
        private DateTime _burstUntilUtc = DateTime.MinValue;
        private DateTime? _lastSingleUtc;
        private DateTime? _lastRelitUtc;
        private bool _powerReleased;
        private bool _usedRemotely;
        private DateTime _guardLockNotBeforeUtc = DateTime.MinValue;

        public DisplayBlankPolicy(uint inputAtStart)
            : this(inputAtStart, AfkMode.Standard, AfkClock.Now)
        {
        }

        public DisplayBlankPolicy(uint inputAtStart, AfkMode mode, Func<DateTime> clock)
        {
            if (clock == null) throw new ArgumentNullException("clock");
            _lastInput = inputAtStart;
            _mode = mode;
            _clock = clock;
            _startedUtc = clock();
        }

        public AfkMode Mode
        {
            get { return _mode; }
        }

        public bool LidOpen
        {
            get { return _lidOpen; }
        }

        public bool Stopped
        {
            get { return _stopped; }
        }

        public bool SessionLocked
        {
            get { return _locked; }
        }

        public string StopReason { get; private set; }

        public bool GuardsRemoteUse { get; set; }

        public bool GuardUp { get; private set; }

        /// <summary>Until when the current burst keeps asking for display-off.</summary>
        public DateTime BurstUntilUtc
        {
            get { return _burstUntilUtc; }
        }

        /// <summary>Whether AFKLocker should be holding the screens dark right now.</summary>
        public bool ShouldBeDark
        {
            get { return !_stopped && _locked && !_lidOpen && !InSignInGrace(_clock()); }
        }

        public bool InputArmed
        {
            get { return _clock() - _startedUtc >= InputArmDelay; }
        }

        public BlankAction Begin()
        {
            return _stopped ? BlankAction.Nothing : StartBurst(_clock());
        }

        public BlankAction HandleDisplayState(DisplayState state, bool sessionLocked)
        {
            if (_stopped) return BlankAction.Nothing;
            if (!sessionLocked && _mode == AfkMode.Standard) return StopBecause("the session was unlocked");
            return state == DisplayState.On && ShouldBeDark ? Relit(_clock()) : BlankAction.Nothing;
        }

        /// <summary>
        /// A changed GetLastInputInfo tick says only that there was input, never
        /// a key, button, position or character. Input during the short arming
        /// window is the activating click and is ignored. In protected AFK, input
        /// never ends AFK: it only keeps a locked screen lit for
        /// <see cref="SignInGrace"/>, and puts off a retry of a failed lock.
        /// </summary>
        public BlankAction HandleInput(uint lastInputTick, bool exitArmed)
        {
            if (_stopped) return BlankAction.Nothing;
            if (lastInputTick == _lastInput) return BlankAction.Nothing;

            _lastInput = lastInputTick;
            if (!exitArmed) return BlankAction.Nothing;
            if (_mode == AfkMode.Standard) return StopBecause("keyboard or mouse input was detected");

            DateTime now = _clock();
            _lastInputUtc = now;
            if (now > _idleSinceUtc) _idleSinceUtc = now;
            return BlankAction.Nothing;
        }

        public BlankAction HandleInputOrigin(bool fromDevice)
        {
            if (!GuardUp) return BlankAction.Nothing;
            if (!fromDevice)
            {
                _usedRemotely = true;
                return BlankAction.Nothing;
            }
            if (!_usedRemotely)
            {
                GuardUp = false;
                return BlankAction.Nothing;
            }

            DateTime now = _clock();
            if (now < _guardLockNotBeforeUtc) return BlankAction.Nothing;
            _guardLockNotBeforeUtc = now + GuardLockRetry;
            _relockNotBeforeUtc = now + RelockIdle;
            return BlankAction.Relock;
        }

        public BlankAction HandleLid(LidState state)
        {
            if (_stopped) return BlankAction.Nothing;

            // Windows reports the current value when lid notifications are
            // registered and may send it again later (after resume, say). Only
            // a reading that differs from the last one is a transition. The
            // first one never is: an initial "open" must not undo the
            // display-off requested by Begin().
            if (_lidReading == state) return BlankAction.Nothing;
            bool first = !_lidReading.HasValue;
            _lidReading = state;
            if (first) return BlankAction.Nothing;

            _lidOpen = state == LidState.Opened;

            // An unlocked session's screens belong to whoever signed in, but
            // closing the lid is leaving: AFK holds the lid at "Do nothing", so
            // nothing else would lock or sleep the PC.
            if (!_locked)
            {
                if (_lidOpen) return BlankAction.Nothing;
                _relockNotBeforeUtc = _clock() + RelockIdle;
                return BlankAction.Relock;
            }

            // A deliberate close is answered in full, outside the relight budget,
            // and nobody is signing in any more.
            if (!_lidOpen) _lastInputUtc = null;
            return _lidOpen ? BlankAction.TurnOn : StartBurst(_clock());
        }

        public BlankAction HandleUnlocked()
        {
            if (_stopped) return BlankAction.Nothing;
            if (_mode == AfkMode.Standard) return StopBecause("the session was unlocked");

            DateTime now = _clock();
            bool wasLocked = _locked;
            _locked = false;
            _idleSinceUtc = now;
            if (wasLocked)
            {
                GuardUp = GuardsRemoteUse;
                _usedRemotely = false;
            }
            return wasLocked ? BlankAction.ShowReturn : BlankAction.Nothing;
        }

        /// <summary>
        /// Windows still reports the session unlocked and never confirmed the
        /// lock that was asked for. LockWorkStation can be accepted and never
        /// complete; nothing may then be treated as locked. After
        /// <see cref="LockConfirmTimeout"/>, standard AFK ends and protected
        /// AFK carries on as for an unlocked session and tries again when idle.
        /// </summary>
        public BlankAction HandleLockNotConfirmed()
        {
            if (_stopped || !_locked || _clock() - _startedUtc < LockConfirmTimeout) return BlankAction.Nothing;
            if (_mode == AfkMode.Standard) return StopBecause(LockNotConfirmedReason);
            _relockNotBeforeUtc = _clock() + RelockIdle;
            BlankAction action = HandleUnlocked();
            GuardUp = false;
            return action;
        }

        public BlankAction HandleLocked()
        {
            if (_stopped) return BlankAction.Nothing;
            bool wasUnlocked = !_locked;
            _locked = true;
            GuardUp = false;
            _relockNotBeforeUtc = null;
            // Standard AFK only ever sees its own initial lock here.
            return wasUnlocked && ShouldBeDark ? StartBurst(_clock()) : BlankAction.Nothing;
        }

        /// <summary>A monitor was added, removed or re-detected.</summary>
        public BlankAction HandleTopologyChange()
        {
            // Remembered until a request goes out. A re-detected monitor can be
            // lit while Windows still calls the display off, so nothing later
            // would say that this one still needs an answer.
            _relightPending = true;
            return ShouldBeDark ? Relit(_clock()) : BlankAction.Nothing;
        }

        public BlankAction HandleResume()
        {
            return HandleTopologyChange();
        }

        /// <summary>
        /// The once-a-second check. Covers what no event reports: a screen that
        /// is still lit after a burst, a monitor change that had to wait for the
        /// slow path, and a lock Windows did not do.
        /// </summary>
        public BlankAction HandleTick(bool displayMayBeOn)
        {
            if (_stopped) return BlankAction.Nothing;
            DateTime now = _clock();

            if (_mode == AfkMode.Protected && !_locked)
            {
                if (now >= _relockNotBeforeUtc && now - _idleSinceUtc >= RelockIdle)
                {
                    _relockNotBeforeUtc = now + RelockIdle;
                    return BlankAction.Relock;
                }
                return BlankAction.Nothing;
            }

            if (!ShouldBeDark || now < _burstUntilUtc) return BlankAction.Nothing;
            if (displayMayBeOn) return Relit(now);
            return _relightPending ? SlowRequest(now) : BlankAction.Nothing;
        }

        public BlankAction HandleBattery(bool onBattery, int percent, int lowPercent)
        {
            if (_stopped) return BlankAction.Nothing;
            if (_powerReleased)
            {
                if (onBattery) return BlankAction.Nothing;
                _powerReleased = false;
                return BlankAction.HoldPower;
            }
            if (!onBattery || percent < 0 || percent > lowPercent) return BlankAction.Nothing;
            _powerReleased = true;
            return BlankAction.ReleasePower;
        }

        /// <summary>The explicit return. Only protected AFK offers one.</summary>
        public BlankAction HandleReturn()
        {
            return _stopped ? BlankAction.Nothing : StopBecause("you came back");
        }

        private bool InSignInGrace(DateTime now)
        {
            return _mode == AfkMode.Protected && _lastInputUtc.HasValue &&
                now - _lastInputUtc.Value < SignInGrace;
        }

        private BlankAction StartBurst(DateTime now)
        {
            _burstUntilUtc = now + BurstDuration;
            _relightPending = false;
            return BlankAction.TurnOff;
        }

        private BlankAction Relit(DateTime now)
        {
            // Already bursting: one extra request, without extending the burst.
            if (now < _burstUntilUtc)
            {
                _relightPending = false;
                return BlankAction.TurnOffOnce;
            }

            // The budget comes back only after a quiet window: a monitor that
            // keeps relighting stays on the slow path instead of earning new bursts.
            if (_lastRelitUtc.HasValue && now - _lastRelitUtc.Value >= BurstWindow) _bursts = 0;
            _lastRelitUtc = now;
            if (_bursts < MaxBursts)
            {
                _bursts++;
                return StartBurst(now);
            }

            return SlowRequest(now);
        }

        /// <summary>The slow path: at most one request per <see cref="BackoffInterval"/>.</summary>
        private BlankAction SlowRequest(DateTime now)
        {
            if (_lastSingleUtc.HasValue && now - _lastSingleUtc.Value < BackoffInterval) return BlankAction.Nothing;
            _lastSingleUtc = now;
            _relightPending = false;
            return BlankAction.TurnOffOnce;
        }

        private BlankAction StopBecause(string reason)
        {
            _stopped = true;
            GuardUp = false;
            StopReason = reason;
            return BlankAction.Stop;
        }
    }

    /// <summary>
    /// The time AFK decisions are measured in: since Windows started, sleep
    /// included. The PC's calendar clock can be set back in the middle of an
    /// absence, and every wait would then last that much longer.
    /// </summary>
    internal static class AfkClock
    {
        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        public static DateTime Now()
        {
            return new DateTime((long)GetTickCount64() * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
        }

        internal static double TicksForTest()
        {
            return GetTickCount64();
        }
    }

    public interface IUserInputMonitor
    {
        uint LastInputTick { get; }
    }

    public sealed class WindowsUserInputMonitor : IUserInputMonitor
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

        public uint LastInputTick
        {
            get
            {
                var info = new LASTINPUTINFO();
                info.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
                return GetLastInputInfo(ref info) ? info.dwTime : 0;
            }
        }
    }

    /// <summary>
    /// Runs <see cref="DisplayBlankPolicy"/> against Windows: display, lid,
    /// power-source, battery, topology and session notifications, one timer
    /// ticking once a second, and a short 200 ms burst timer after a relight.
    /// </summary>
    public sealed class DisplayBlanker : IDisposable, IDisplayEventSink
    {
        private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan BurstInterval = TimeSpan.FromMilliseconds(200);

        private readonly IDisplayController _displays;
        private readonly IUserInputMonitor _input;
        private readonly AfkMode _mode;
        private readonly ISessionLocker _locker;
        private readonly ISessionLockState _lockState;
        private readonly Func<DateTime> _clock;
        private readonly int _lowBatteryPercent;

        private DisplayBlankPolicy _policy;
        private AbsenceSummary _summary;
        private DisplayNotificationWindow _window;
        private Timer _tick;
        private Timer _burst;
        private SessionSwitchEventHandler _sessionHandler;
        private DisplayState _lastState = DisplayState.On;
        private bool _stateKnown;
        private bool _lockConfirmed;
        private bool _onBattery;
        private int _batteryPercent = -1;
        private bool _running;
        private bool _disposed;
        private bool _guardRunning;
        private IntPtr _prompt;

        public DisplayBlanker(IDisplayController displays, IUserInputMonitor input)
            : this(displays, input, AfkMode.Standard, null, null, null, -1)
        {
        }

        /// <param name="locker">Used only by protected AFK to lock again when idle. May be null.</param>
        /// <param name="lockState">Reports whether the session is locked. May be null (events only).</param>
        /// <param name="clock">Null for the real one, <see cref="AfkClock"/>.</param>
        /// <param name="lowBatteryPercent">Battery level that gives power back to Windows; negative for never.</param>
        public DisplayBlanker(IDisplayController displays, IUserInputMonitor input, AfkMode mode,
            ISessionLocker locker, ISessionLockState lockState, Func<DateTime> clock, int lowBatteryPercent)
        {
            if (displays == null) throw new ArgumentNullException("displays");
            if (input == null) throw new ArgumentNullException("input");
            _displays = displays;
            _input = input;
            _mode = mode;
            _locker = locker;
            _lockState = lockState;
            _clock = clock ?? AfkClock.Now;
            _lowBatteryPercent = lowBatteryPercent;
        }

        public event EventHandler Finished;

        /// <summary>Raised once, the first time Windows reports this session locked.</summary>
        public event EventHandler LockConfirmed;

        /// <summary>Protected AFK only: the session was unlocked and AFK continues.</summary>
        public event EventHandler ReturnOffered;

        /// <summary>The battery reached the low level: the caller gives power back to Windows.</summary>
        public event EventHandler PowerReleaseNeeded;

        /// <summary>Mains power returned after a release: the caller may hold power again.</summary>
        public event EventHandler PowerHoldNeeded;

        public string StopReason
        {
            get { return _policy == null ? null : _policy.StopReason; }
        }

        /// <summary>Whether Windows has reported this session locked at least once.</summary>
        internal bool LockSeen
        {
            get { return _lockConfirmed; }
        }

        /// <summary>
        /// The last moment this session was seen locked; its start until then. In
        /// wall-clock time, to be compared with a time another program wrote.
        /// </summary>
        internal DateTime LastLockedUtc { get; set; }

        internal IRemoteGuard Guard { get; set; }

        internal bool Guarding
        {
            get { return _guardRunning; }
        }

        internal void KeepAboveGuard(IntPtr prompt)
        {
            _prompt = prompt;
            KeepGuardOnTop();
        }

        /// <summary>What happened so far, for the "I'm back" window.</summary>
        internal string Summary
        {
            get { return _summary.ToString(); }
        }

        public bool Start()
        {
            if (_running) return true;

            _policy = new DisplayBlankPolicy(SafeLastInput(), _mode, _clock) { GuardsRemoteUse = Guard != null };
            if (Guard != null) Guard.Input += OnInputOrigin;
            _summary = new AbsenceSummary(_clock);
            _running = true;
            _stateKnown = false;
            LastLockedUtc = DateTime.UtcNow;

            _window = new DisplayNotificationWindow(this);
            if (!_window.Start())
            {
                Stop();
                return false;
            }

            _sessionHandler = delegate(object sender, SessionSwitchEventArgs e)
            {
                if (e.Reason == SessionSwitchReason.SessionUnlock ||
                    e.Reason == SessionSwitchReason.SessionLogoff)
                    OnUnlocked();
                else if (e.Reason == SessionSwitchReason.SessionLock)
                    OnLocked();
            };
            SystemEvents.SessionSwitch += _sessionHandler;

            _tick = new Timer();
            _tick.Interval = (int)TickInterval.TotalMilliseconds;
            _tick.Tick += delegate { OnTick(); };
            _tick.Start();

            _burst = new Timer();
            _burst.Interval = (int)BurstInterval.TotalMilliseconds;
            _burst.Tick += delegate
            {
                if (!_running || _clock() >= _policy.BurstUntilUtc || !_policy.ShouldBeDark)
                {
                    if (_burst != null) _burst.Stop();
                    return;
                }
                if (ObserveInput()) return;
                RequestOff();
            };

            Apply(_policy.Begin());
            return true;
        }

        /// <summary>Protected AFK's explicit return. False while the session is not unlocked.</summary>
        public bool Return()
        {
            if (!_running || _policy.SessionLocked) return false;
            // The button lives on the signed-in desktop; only a positive "locked" refuses it.
            if (_lockState != null && SafeIsLocked() == true) return false;
            Apply(_policy.HandleReturn());
            return true;
        }

        /// <summary>Test seam: the once-a-second check, run by a test with a simulated clock.</summary>
        internal void TickForTest()
        {
            OnTick();
        }

        private void OnTick()
        {
            if (!_running) return;
            KeepGuardOnTop();
            _summary.Tick();
            ReconcileLockState();
            // One "unlocked" answer is not acted on yet, but nothing may go dark on it.
            if (!_running || _unlockedOnce) return;
            if (ObserveInput()) return;
            Apply(_policy.HandleTick(!_stateKnown || _lastState == DisplayState.On));
        }

        private bool _unlockedOnce;

        /// <summary>
        /// Events can be missed (a lock that completed before we subscribed, or
        /// the lid path where the helper locked earlier), so the tick asks
        /// Windows directly. "Unlocked" only counts as an unlock after a lock was
        /// confirmed: LockWorkStation is asynchronous and the first answer may
        /// predate it. Unlocks also arrive as events, so this fallback waits for a
        /// second answer. A lock never confirmed is given up on after a while.
        /// </summary>
        private void ReconcileLockState()
        {
            if (_lockState == null) return;
            bool? locked = SafeIsLocked();
            if (locked ?? _policy.SessionLocked) LastLockedUtc = DateTime.UtcNow;
            if (locked == true && (!_lockConfirmed || !_policy.SessionLocked)) OnLocked();
            else if (locked == false && _policy.SessionLocked)
            {
                if (!_lockConfirmed) Apply(_policy.HandleLockNotConfirmed());
                else if (_unlockedOnce) OnUnlocked();
                else
                {
                    _unlockedOnce = true;
                    return;
                }
            }
            _unlockedOnce = false;
        }

        private bool? SafeIsLocked()
        {
            try
            {
                return _lockState.IsLocked();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void OnLocked()
        {
            if (!_running) return;
            bool first = !_lockConfirmed;
            _lockConfirmed = true;
            _summary.Locked();
            Apply(_policy.HandleLocked());
            if (first) Raise(LockConfirmed);
        }

        private void OnUnlocked()
        {
            if (!_running) return;
            _summary.Unlocked();
            Apply(_policy.HandleUnlocked());
        }

        private void OnInputOrigin(bool fromDevice)
        {
            if (_running) Apply(_policy.HandleInputOrigin(fromDevice));
        }

        private void SyncGuard()
        {
            bool wanted = _running && _policy.GuardUp;
            if (wanted == _guardRunning) return;
            _guardRunning = wanted;
            try
            {
                if (wanted) Guard.Start();
                else Guard.Stop(_prompt);
            }
            catch (Exception)
            {
            }
        }

        private void KeepGuardOnTop()
        {
            if (!_guardRunning) return;
            try
            {
                Guard.KeepOnTop(_prompt);
            }
            catch (Exception)
            {
            }
        }

        private bool ObserveInput()
        {
            BlankAction action = _policy.HandleInput(SafeLastInput(), _policy.InputArmed);
            Apply(action);
            return action == BlankAction.Stop;
        }

        private uint SafeLastInput()
        {
            try
            {
                return _input.LastInputTick;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        void IDisplayEventSink.OnDisplayState(DisplayState state)
        {
            if (!_running) return;
            _lastState = state;
            _stateKnown = true;
            _summary.Display(state);
            if (state == DisplayState.On && ObserveInput()) return;
            Apply(_policy.HandleDisplayState(state, _policy.SessionLocked));
        }

        void IDisplayEventSink.OnLid(LidState state)
        {
            if (_running) Apply(_policy.HandleLid(state));
        }

        void IDisplayEventSink.OnTopologyChange()
        {
            if (_running) Apply(_policy.HandleTopologyChange());
        }

        void IDisplayEventSink.OnResume()
        {
            if (!_running) return;
            _summary.Resumed();
            Apply(_policy.HandleResume());
        }

        void IDisplayEventSink.OnPowerSource(int source)
        {
            _onBattery = source == 1; // PoDc; PoHot (2, a UPS) is not the laptop battery
            if (_running) _summary.PowerSource(_onBattery);
            ApplyBattery();
        }

        void IDisplayEventSink.OnBatteryPercent(int percent)
        {
            _batteryPercent = percent;
            ApplyBattery();
        }

        private void ApplyBattery()
        {
            if (_running) Apply(_policy.HandleBattery(_onBattery, _batteryPercent, _lowBatteryPercent));
        }

        private void Apply(BlankAction action)
        {
            SyncGuard();
            switch (action)
            {
                case BlankAction.TurnOff:
                    RequestOff();
                    if (_burst != null)
                    {
                        _burst.Stop();
                        _burst.Start();
                    }
                    break;

                case BlankAction.TurnOffOnce:
                    RequestOff();
                    break;

                case BlankAction.TurnOn:
                    if (_burst != null) _burst.Stop();
                    try
                    {
                        _displays.TurnOn();
                    }
                    catch (Exception)
                    {
                    }
                    break;

                case BlankAction.Stop:
                    Stop();
                    break;

                case BlankAction.ShowReturn:
                    if (_burst != null) _burst.Stop();
                    Raise(ReturnOffered);
                    break;

                case BlankAction.Relock:
                    try
                    {
                        if (_locker != null) _locker.Lock();
                    }
                    catch (Exception)
                    {
                        // The policy already scheduled the next attempt.
                    }
                    break;

                case BlankAction.ReleasePower:
                    Raise(PowerReleaseNeeded);
                    break;

                case BlankAction.HoldPower:
                    Raise(PowerHoldNeeded);
                    break;
            }
        }

        private void Raise(EventHandler handler)
        {
            if (handler == null) return;
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception)
            {
                // A listener's failure must not stop the screens or the session.
            }
        }

        private void RequestOff()
        {
            if (!_running || !_policy.ShouldBeDark) return;
            try
            {
                _displays.TurnOff();
            }
            catch (Exception)
            {
            }
        }

        public void Stop()
        {
            if (!_running) return;
            _running = false;
            SyncGuard();
            if (Guard != null) Guard.Input -= OnInputOrigin;
            DisposeTimer(ref _tick);
            DisposeTimer(ref _burst);

            if (_sessionHandler != null)
            {
                SystemEvents.SessionSwitch -= _sessionHandler;
                _sessionHandler = null;
            }

            EventHandler handler = Finished;
            if (handler != null) handler(this, EventArgs.Empty);
            ScheduleTeardown();
        }

        private static void DisposeTimer(ref Timer timer)
        {
            if (timer == null) return;
            try
            {
                timer.Stop();
                timer.Dispose();
            }
            catch (Exception)
            {
            }
            timer = null;
        }

        private void ScheduleTeardown()
        {
            if (_window == null) return;
            var teardown = new Timer();
            teardown.Interval = 1;
            teardown.Tick += delegate
            {
                teardown.Stop();
                teardown.Dispose();
                TearDownWindow();
            };
            teardown.Start();
        }

        private void TearDownWindow()
        {
            DisplayNotificationWindow window = _window;
            _window = null;
            if (window == null) return;
            try
            {
                window.Stop();
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            TearDownWindow();
        }
    }
}
