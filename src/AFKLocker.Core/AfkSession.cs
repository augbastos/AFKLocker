using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AFKLocker.Core
{
    /// <summary>What one activation does beyond locking and darkening.</summary>
    public sealed class AfkOptions
    {
        public static readonly AfkOptions Standard = new AfkOptions(AfkMode.Standard, null, null, null);

        public AfkOptions(AfkMode mode, IPresenceSignal signal, Func<IReturnPrompt> prompt, ISessionLockState lockState)
        {
            Mode = mode;
            Signal = signal;
            Prompt = prompt;
            LockState = lockState;
        }

        public AfkMode Mode { get; private set; }

        /// <summary>Null: presence is not signalled.</summary>
        public IPresenceSignal Signal { get; private set; }

        /// <summary>Creates the "I'm back" prompt. Null: no prompt, so no explicit return.</summary>
        public Func<IReturnPrompt> Prompt { get; private set; }

        /// <summary>Null: lock state is known from session events only.</summary>
        public ISessionLockState LockState { get; private set; }

        /// <summary>
        /// The event every AFKLocker program of this Windows session shares, so
        /// one "I'm back" ends them all. Null: this session ends alone.
        /// </summary>
        public string ReturnEventName { get; set; }

        public IRemoteGuard RemoteGuard { get; set; }

        /// <summary>The options a user chose in Setup, wired to Windows.</summary>
        public static AfkOptions FromSettings(AutoLockSettings settings)
        {
            if (settings == null)
                return new AfkOptions(AfkMode.Standard, null, null, new WindowsSessionLockState());
            IPresenceSignal signal = settings.AfkSwitchSignal ? AfkSwitchSignal.ForCurrentUser() : null;
            return new AfkOptions(settings.AfkMode, signal,
                delegate { return new ReturnPromptWindow(); }, new WindowsSessionLockState())
            {
                ReturnEventName = @"Local\AFKLocker.Returned",
                RemoteGuard = settings.RemoteGuard && settings.AfkMode == AfkMode.Protected ? new WindowsRemoteGuard() : null
            };
        }
    }

    /// <summary>
    /// Owns every temporary part of one AFK activation. Disposal is the single
    /// path that restores keyboard lighting and the user's power behaviour.
    ///
    /// Presence is one-way: "away" is written only after Windows confirms the
    /// lock, and "back" only after the user presses "I'm back" on a signed-in
    /// desktop. The user marking themselves back in the other product, on that
    /// same unlocked desktop, counts as that press. Presence never locks or
    /// unlocks anything.
    /// </summary>
    public sealed class AfkSession : IDisposable
    {
        internal const string ProtectedMessage =
            "You are still away: AFKLocker keeps this PC awake.\r\n" +
            "Leaving again? Lock it with Win+L or close the lid.\r\n\r\n" +
            "Press I'm back when you are at the PC.";

        internal const string GuardMessage =
            "Screens black at the PC? Press any key there first.";

        internal const string LowBatteryLine = "Low battery: AFKLocker stopped keeping it awake.";

        internal const string UnconfirmedLockMessage =
            "Windows never confirmed the lock: this PC may be\r\n" +
            "unlocked. Press Win+L to lock it. AFKLocker also\r\n" +
            "tries again after 5 idle minutes.\r\n\r\n" +
            "Press I'm back when you are at the PC.";

        internal const string PresenceMessage =
            "AFKSwitch still shows you as away.\r\n\r\n" +
            "Press I'm back to show you as present, or close this to leave it.";

        internal const string PresenceFailedMessage =
            "AFKSwitch still shows you as away: the change\r\n" +
            "could not be saved just now.\r\n\r\n" +
            "Press I'm back to try again, or close this to leave it.";

        private readonly DisplayBlanker _screens;
        private readonly TemporaryPowerMode _power;
        private readonly IKeyboardLightingSession _lighting;
        private readonly AfkRecovery _recovery;
        private readonly AfkOptions _options;
        private IReturnPrompt _prompt;
        private Task _away;
        private SessionSwitchEventHandler _unlockWait;
        private EventWaitHandle _returned;
        private bool _holdsPower;
        private bool _gavePowerBack;
        private bool _returnConfirmed;
        private bool _restored;
        private bool _finished;
        private bool _disposed;

        private AfkSession(DisplayBlanker screens, TemporaryPowerMode power,
            IKeyboardLightingSession lighting, AfkRecovery recovery, AfkOptions options)
        {
            _screens = screens;
            _power = power;
            _lighting = lighting;
            _recovery = recovery;
            _options = options;
            OpenSharedReturn();
        }

        public event EventHandler Finished;

        public bool HasFinished
        {
            get { return _finished; }
        }

        /// <summary>The last presence write, for diagnostics. Null when none ran.</summary>
        public PresenceSignalResult PresenceResult { get; private set; }

        /// <summary>Non-fatal reason keyboard lighting could not be controlled.</summary>
        public string LightingError { get; private set; }

        /// <summary>Reason temporary Windows power state could not be fully restored.</summary>
        public string RestoreError { get; private set; }

        /// <summary>
        /// Standard AFK, no lock ever seen, and Windows says unlocked. Asks again
        /// on every read: a lock that was only slow makes it false.
        /// </summary>
        public bool LockFailed
        {
            get
            {
                return _options.Mode == AfkMode.Standard && _options.LockState != null
                    && !_screens.LockSeen && SafeIsLocked() == false;
            }
        }

        /// <param name="recovery">Null when there is no AFKLocker.exe to run at sign-in.</param>
        public static AfkSession Start(ISessionLocker locker, IDisplayController displays,
            IUserInputMonitor input, TemporaryPowerMode power,
            IKeyboardLightingSession lighting, AfkRecovery recovery, bool lockSession)
        {
            return Start(locker, displays, input, power, lighting, recovery, lockSession, AfkOptions.Standard);
        }

        public static AfkSession Start(ISessionLocker locker, IDisplayController displays,
            IUserInputMonitor input, TemporaryPowerMode power,
            IKeyboardLightingSession lighting, AfkRecovery recovery, bool lockSession, AfkOptions options)
        {
            if (locker == null) throw new ArgumentNullException("locker");
            if (displays == null) throw new ArgumentNullException("displays");
            if (input == null) throw new ArgumentNullException("input");
            if (power == null) throw new ArgumentNullException("power");

            options = options ?? AfkOptions.Standard;
            lighting = lighting ?? new NoKeyboardLightingSession();
            var screens = new DisplayBlanker(displays, input, options.Mode, locker, options.LockState,
                null, power.ReadLowBatteryPercent(FallbackLowBatteryPercent)) { Guard = options.RemoteGuard };
            var session = new AfkSession(screens, power, lighting, recovery, options);

            try
            {
                // Before anything changes, so there is no moment where a setting
                // is changed and nothing would put it back after a crash. Failing
                // to arm is not a reason to refuse AFK: the next activation still
                // restores a stale snapshot first.
                session.ArmRecovery();

                // Power first: from this point forward closing the lid cannot
                // win a race with setup. Lock and issue the first display-off
                // request before talking to optional keyboard firmware, which
                // can be slow or unavailable. The lid path (lockSession false) is
                // the Automatic mode: it leaves power alone so the "keep running
                // on battery" choice made in Setup stays in charge. If Windows
                // refuses the power change, the PC is still locked before the
                // error is reported.
                if (lockSession)
                {
                    try
                    {
                        power.Enter();
                        session._holdsPower = true;
                    }
                    finally
                    {
                        locker.Lock();
                    }
                }

                screens.Finished += session.OnScreensFinished;
                screens.LockConfirmed += delegate { session.OnLockConfirmed(); };
                screens.ReturnOffered += delegate { session.OnReturnOffered(); };
                screens.PowerReleaseNeeded += delegate { session.OnLowBattery(); };
                screens.PowerHoldNeeded += delegate { session.OnMainsPower(); };
                if (!screens.Start())
                    throw new InvalidOperationException(
                        "Windows would not provide the display and lid notifications AFK mode needs.");

                // Lighting is deliberately non-fatal: a firmware mismatch must
                // not stop the lock and display guarantees.
                try
                {
                    lighting.Enter();
                }
                catch (Exception ex)
                {
                    session.LightingError = ex.Message;
                }

                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Starting AFKLocker again does not end protected AFK that is still
        /// open, so two sessions can wait for the same person.
        /// </summary>
        private void OpenSharedReturn()
        {
            if (_options.ReturnEventName == null) return;
            try
            {
                _returned = new EventWaitHandle(false, EventResetMode.ManualReset, _options.ReturnEventName);
                _returned.Reset(); // a new absence: an earlier return is not about this one
            }
            catch (Exception)
            {
                // Each session then ends with its own button.
            }
        }

        private void ArmRecovery()
        {
            if (_recovery == null) return;
            try
            {
                _recovery.Arm();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>The plan has no low-battery level: release at this percentage.</summary>
        private const int FallbackLowBatteryPercent = 10;

        private void OnScreensFinished(object sender, EventArgs e)
        {
            Finish();
        }

        /// <summary>Test seam: where a test injects the events Windows would send.</summary>
        internal IDisplayEventSink ScreensForTest
        {
            get { return _screens; }
        }

        /// <summary>Test seam: what the screens finishing (input or unlock) does.</summary>
        internal void OnScreensFinishedForTest()
        {
            Finish();
        }

        internal void OnLockConfirmed()
        {
            IPresenceSignal signal = _options.Signal;
            if (signal == null || _restored) return;
            // File work off the UI thread: it may wait for another writer's lock.
            _away = Task.Run(delegate { PresenceResult = signal.Away(); });
        }

        /// <summary>Protected AFK: the session was unlocked, AFK goes on.</summary>
        internal void OnReturnOffered()
        {
            ShowPrompt(_screens.LockSeen
                ? ProtectedMessage + (_screens.Guarding ? "\r\n" + GuardMessage : "") + "\r\n\r\n" + _screens.Summary + (_gavePowerBack ? "\r\n" + LowBatteryLine : "")
                : UnconfirmedLockMessage, false);
        }

        /// <summary>Low battery: Windows' own battery actions apply again; the screens stay dark.</summary>
        internal void OnLowBattery()
        {
            if (_holdsPower) _gavePowerBack = true; // the lid path never kept it awake
            try
            {
                _power.Release();
            }
            catch (Exception ex)
            {
                RestoreError = ex.Message;
            }
        }

        /// <summary>
        /// Mains power is back after a low-battery release: the rest of the
        /// absence gets the closed-lid and keep-awake hold again. Only for a
        /// session that took it; the lid path never does.
        /// </summary>
        internal void OnMainsPower()
        {
            if (_restored || !_holdsPower) return;
            ArmRecovery(); // an overlapping session may have removed the shared entry when it ended
            try
            {
                _power.Enter();
                RestoreError = null; // entering restored anything left over first
            }
            catch (Exception)
            {
                // The PC stays locked, on the user's own power behaviour.
            }
        }

        private void ShowPrompt(string message, bool canDismiss)
        {
            if (_options.Prompt == null)
            {
                if (!canDismiss && !_restored) _screens.Return();
                return;
            }
            try
            {
                if (_prompt == null)
                {
                    _prompt = _options.Prompt();
                    _prompt.Confirmed += delegate { OnPromptConfirmed(); };
                    _prompt.Dismissed += delegate { CompleteReturn(false); };
                    _prompt.Tick += delegate { WatchForReturn(); };
                }
                _prompt.Show(message, canDismiss);
                _screens.KeepAboveGuard(_prompt.Handle);
                WatchForReturn(); // the user may already have come back in the other product
            }
            catch (Exception)
            {
                // Never trap the user: without the button, protected AFK ends
                // on this (signed-in) unlock, exactly like standard AFK.
                if (!canDismiss && !_restored) _screens.Return();
                else if (canDismiss) CompleteReturn(false);
            }
        }

        /// <summary>
        /// The user marking themselves back in the other product counts as
        /// "I'm back", but only when they did it after the session was last seen
        /// locked. One made while locked ends nothing. The time decides, not what
        /// was seen here: the window can come up seconds after the unlock, and the
        /// user may have answered by then. The button of another AFKLocker session
        /// counts too.
        /// </summary>
        internal void WatchForReturn()
        {
            if (_finished) return;
            bool? locked = SafeIsLocked();
            if (locked == true) _screens.LastLockedUtc = DateTime.UtcNow;
            if (locked != false) return;
            if (_returned != null && _returned.WaitOne(0))
            {
                OnPromptConfirmed();
                return;
            }
            if (_options.Signal == null) return;
            DateTime? back = _options.Signal.BackSinceUtc();
            if (_restored)
            {
                // AFK is over and only the presence was left to ask about: any return
                // answers it, and it says nothing about another session's absence.
                if (back != null) CompleteReturn(true);
            }
            else if (back > _screens.LastLockedUtc) OnPromptConfirmed();
        }

        internal void OnPromptConfirmed()
        {
            _returnConfirmed = true;
            if (!_restored)
            {
                // Protected AFK: refused while the session is still locked.
                if (!_screens.Return()) _returnConfirmed = false;
                return;
            }
            CompleteReturn(true);
        }

        private void Finish()
        {
            if (_restored) return;
            _restored = true;

            // Before anything slow: an absence started meanwhile must not see this return.
            if (_returnConfirmed) ReleaseReturned();

            // Restore Windows power behaviour first. Keyboard firmware work
            // can take a moment and must not extend the temporary lid policy
            // into the user's normal session.
            try
            {
                _power.Dispose();
                RestoreError = null; // an earlier failed release was retried here
            }
            catch (Exception ex)
            {
                RestoreError = ex.Message;
            }

            try
            {
                _lighting.Dispose();
            }
            catch (Exception ex)
            {
                if (LightingError == null) LightingError = ex.Message;
            }

            // Judged by what is still saved, not by which call threw: an
            // overlapping session may own the lid values, and lighting can
            // report an error after it was restored.
            if (_recovery != null && RestoreError == null &&
                !_power.HasPendingRestore && !_lighting.HasPendingRestore)
            {
                try
                {
                    _recovery.Disarm();
                }
                catch (Exception)
                {
                }
            }

            if (_disposed) return;
            // An absence still being written would otherwise be recorded with no way back offered.
            // It gives up by itself after a few seconds of another writer's lock.
            if (_away != null) Task.WaitAny(_away);
            if (!SignalPending())
            {
                Complete();
                return;
            }
            if (_returnConfirmed)
            {
                CompleteReturn(true);
                return;
            }

            // Standard AFK ended (input or unlock). "Back" still needs the
            // explicit button, offered once the session is signed in.
            // Unknown counts as signed in: a prompt shown on a locked desktop
            // simply waits behind the lock screen, while waiting for an unlock
            // that already happened would never end.
            if (SafeIsLocked() != true)
            {
                ShowPrompt(PresenceMessage, true);
                return;
            }
            _unlockWait = delegate(object sender, SessionSwitchEventArgs e)
            {
                if (e.Reason == SessionSwitchReason.SessionUnlock) ShowPrompt(PresenceMessage, true);
            };
            SystemEvents.SessionSwitch += _unlockWait;
        }

        private bool SignalPending()
        {
            return _options.Signal != null && _options.Prompt != null && _options.Signal.WroteAway;
        }

        private bool? SafeIsLocked()
        {
            if (_options.LockState == null) return false;
            try
            {
                return _options.LockState.IsLocked();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void CompleteReturn(bool back)
        {
            if (_finished) return;
            if (back) ReleaseReturned();
            if (back && _options.Signal != null)
            {
                try
                {
                    PresenceResult = _options.Signal.Back();
                }
                catch (Exception)
                {
                }
                // The user said they are back: a busy or unreadable state file must not swallow that.
                if (PresenceResult != null && PresenceResult.Outcome == PresenceSignalOutcome.Failed && SignalPending()
                    && _options.Signal.BackSinceUtc() == null) // already back there: nothing left to save
                {
                    ShowPrompt(PresenceFailedMessage, true);
                    return;
                }
            }
            Complete();
        }

        private void Complete()
        {
            if (_finished) return;
            _finished = true;
            ReleaseReturnUi();
            ReleaseReturned();

            EventHandler handler = Finished;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        /// <summary>Passes a confirmed return on to the other open sessions, once.</summary>
        private void ReleaseReturned()
        {
            if (_returned == null) return;
            if (_returnConfirmed) _returned.Set();
            _returned.Dispose();
            _returned = null;
        }

        private void ReleaseReturnUi()
        {
            if (_unlockWait != null)
            {
                SystemEvents.SessionSwitch -= _unlockWait;
                _unlockWait = null;
            }
            if (_prompt != null)
            {
                IReturnPrompt prompt = _prompt;
                _prompt = null;
                try
                {
                    prompt.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>
        /// Ends the session without a return: a newer activation replaced it, or
        /// the process is closing. Presence is left as it is.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _screens.Finished -= OnScreensFinished;
            _screens.Dispose();
            Finish();
            Complete();
        }
    }

    /// <summary>
    /// Undoes a session that never reached its own cleanup.
    ///
    /// Restoring on exit covers input and unlock. It does not cover a killed
    /// process, a crash, or Windows restarting for an update overnight while AFK
    /// is active - and then the lid would stay set to "Do nothing" until the next
    /// AFK session, which may never come. So a session arms a one-shot RunOnce
    /// entry before it changes anything and removes it once everything is back.
    /// If it never gets that far, Windows runs "AFKLocker.exe --recover" at the
    /// next sign-in.
    /// </summary>
    public sealed class AfkRecovery
    {
        public const string Argument = "--recover";
        public const string EntryName = "AFKLocker recovery";

        private readonly IAutostartRegistry _registry;
        private readonly string _command;

        public AfkRecovery(IAutostartRegistry registry, string executablePath)
        {
            if (registry == null) throw new ArgumentNullException("registry");
            if (string.IsNullOrEmpty(executablePath))
                throw new ArgumentException("executable path must not be empty", "executablePath");
            _registry = registry;
            _command = "\"" + executablePath + "\" " + Argument;
        }

        /// <summary>Null when the executable is not there to run.</summary>
        public static AfkRecovery ForExecutable(string executablePath)
        {
            return File.Exists(executablePath)
                ? new AfkRecovery(RunKeyAutostartRegistry.RunOnce(EntryName), executablePath)
                : null;
        }

        public void Arm()
        {
            _registry.Register(_command);
        }

        public void Disarm()
        {
            _registry.Unregister();
        }
    }
}
