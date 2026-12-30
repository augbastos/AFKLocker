using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using AFKLocker.Core;

namespace AFKLocker.Watcher
{
    /// <summary>
    /// The optional background half of AFKLocker.
    ///
    /// It started life as a lid watcher and is now a helper with two jobs, each
    /// switched on separately: lock when the lid closes (Automatic mode), and
    /// lock when a registered key combination is pressed (the global hotkey).
    /// The file name has not changed, because renaming it would rewrite every
    /// user's sign-in entry to buy nothing.
    ///
    /// What decides whether it runs at all is the set of features switched on,
    /// not the lock mode. With neither on it exits immediately rather than
    /// sitting there: manual locking with no hotkey stays exactly as
    /// non-resident as it has always been.
    ///
    /// It has no window and no console, and no tray icon unless that option is
    /// switched on. It does not poll - the
    /// process is blocked in the message loop until Windows posts an event - and
    /// it makes no network requests of any kind.
    ///
    /// Each lock activation owns the same bounded AFK session as the desktop
    /// shortcut: temporary lid values, a process-scoped keep-awake request,
    /// display relight suppression and optional keyboard lighting darkness. Those
    /// are restored when input or unlock ends the session. Automatic mode still
    /// needs its explicitly persistent pre-close configuration.
    ///
    /// It also does not watch the keyboard. The hotkey is a reservation made
    /// with RegisterHotKey: Windows is told one combination and posts one
    /// message when exactly that is pressed. No other keystroke reaches here.
    ///
    /// Startup is a handshake, not a launch. The readiness event is set only
    /// after every feature that was asked for is genuinely working, so whoever
    /// started this process learns the truth instead of assuming it.
    /// </summary>
    internal static class Program
    {
        private const int ATTACH_PARENT_PROCESS = -1;

        private const int ExitOk = 0;
        private const int ExitLidNotificationFailed = WatcherController.ExitCodeLidNotificationFailed;
        private const int ExitAlreadyRunning = WatcherController.ExitCodeAlreadyRunning;
        private const int ExitHotkeyFailed = WatcherController.ExitCodeHotkeyRegistrationFailed;
        private const int ExitNothingToDo = WatcherController.ExitCodeNothingToDo;
        private const int ExitSettingsUnreadable = WatcherController.ExitCodeSettingsUnreadable;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AttachConsole(int processId);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessWorkingSetSize(IntPtr process,
            IntPtr minimumWorkingSetSize, IntPtr maximumWorkingSetSize);

        /// <summary>
        /// Hands the startup working set back to Windows once everything is
        /// registered. This process then sits idle in a message loop for hours,
        /// so holding on to the pages the CLR touched while starting is pure
        /// waste; Windows pages them back in if they are ever needed again.
        ///
        /// Passing -1 for both sizes is the documented way to ask for a trim.
        /// </summary>
        private static void TrimWorkingSet()
        {
            SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }

        [STAThread]
        private static int Main(string[] args)
        {
            args = args ?? new string[0];

            if (HasFlag(args, "status"))
                return ReportStatus();

            if (HasFlag(args, "stop"))
                return StopRunningWatcher();

            if (HasFlag(args, "help", "h", "?"))
                return ShowHelp();

            return RunHelper(HasFlag(args, WatcherController.EveryFeatureFlag));
        }

        private static int RunHelper(bool everyFeature)
        {
            AutoLockSettings settings;
            try
            {
                settings = new FileSettingsStore().Load();
            }
            catch (Exception)
            {
                return ExitSettingsUnreadable;
            }

            HelperFeatures features = settings.RequiredFeatures;

            if (features == HelperFeatures.None)
                return ExitNothingToDo;

            bool wantsLid = (features & HelperFeatures.LidLock) != 0;
            bool wantsHotkey = (features & HelperFeatures.GlobalHotkey) != 0;
            bool wantsTray = (features & HelperFeatures.TrayIcon) != 0;

            bool createdNew;
            using (var instanceLock = new Mutex(true, WatcherController.RunningMutexName, out createdNew))
            {
                if (!createdNew)
                    return ExitAlreadyRunning;

                bool readyCreated;
                using (var readySignal = new EventWaitHandle(false, EventResetMode.ManualReset,
                    WatcherController.ReadyEventName, out readyCreated))
                using (var stopSignal = new EventWaitHandle(false, EventResetMode.ManualReset,
                    WatcherController.StopEventName))
                using (var sessionState = new SessionStateTracker())
                using (var helperWindow = new LidNotificationWindow())
                {
                    // Both events can outlive a crashed process: start from a known state.
                    readySignal.Reset();
                    stopSignal.Reset();

                    var locker = new WindowsSessionLocker();
                    var displays = new WindowsDisplayController();
                    var inputMonitor = new WindowsUserInputMonitor();
                    var policy = new AutoLockPolicy(locker, sessionState);

                    sessionState.Start();

                    var screens = new ScreenHolder(locker, displays, inputMonitor);

                    if (!helperWindow.Create())
                        return ExitLidNotificationFailed;

                    if (wantsLid)
                    {
                        if (!helperWindow.StartLidNotifications())
                            return ExitLidNotificationFailed;

                        helperWindow.LidStateChanged += delegate(object s, LidStateEventArgs e)
                        {
                            if (policy.Handle(e.State) != AutoLockDecision.Locked) return;

                            // With an external monitor, closing the lid makes Windows wake it again after the lock.
                            screens.DarkenAlreadyLocked();
                        };
                    }

                    var hotkeys = new WindowsHotkeyRegistrar(helperWindow.Handle);
                    bool hotkeyMissing = false;
                    try
                    {
                        if (wantsHotkey)
                        {
                            HotkeyRegistrationResult registration = hotkeys.Register(settings.Hotkey);
                            if (!registration.Success)
                            {
                                if (!WatcherController.MayRunWithoutHotkey(features, everyFeature))
                                    return ExitHotkeyFailed;
                                hotkeyMissing = true;
                            }

                            helperWindow.HotkeyPressed += delegate
                            {
                                screens.StartAndLock();
                            };
                        }

                        helperWindow.CloseRequested += delegate { Application.ExitThread(); };

                        // This arrives on a pool thread.
                        RegisteredWaitHandle registration2 = ThreadPool.RegisterWaitForSingleObject(
                            stopSignal, delegate { helperWindow.RequestClose(); }, null,
                            Timeout.Infinite, true);

                        SessionEndingEventHandler endingHandler =
                            delegate { helperWindow.RequestClose(); };
                        SystemEvents.SessionEnding += endingHandler;

                        NotifyIcon tray = null;
                        Icon trayImage = null;
                        try
                        {
                            if (wantsTray)
                            {
                                trayImage = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                                tray = new NotifyIcon
                                {
                                    Icon = trayImage,
                                    Text = "AFKLocker - click to lock"
                                };
                                tray.MouseClick += delegate(object s, MouseEventArgs e)
                                {
                                    if (e.Button == MouseButtons.Left) screens.StartAndLock();
                                };
                                tray.Visible = true;
                            }

                            TrimWorkingSet();

                            // Ready only here, once every feature that was asked for works.
                            if (!hotkeyMissing) readySignal.Set();

                            Application.Run();
                        }
                        finally
                        {
                            readySignal.Reset();

                            // Hidden before disposal, or Explorer keeps a ghost icon.
                            if (tray != null)
                            {
                                tray.Visible = false;
                                tray.Dispose();
                            }
                            if (trayImage != null) trayImage.Dispose();

                            SystemEvents.SessionEnding -= endingHandler;
                            registration2.Unregister(null);
                            screens.Dispose();

                            // Before the mutex: a replacement helper would fail to register the same hotkey.
                            hotkeys.Dispose();

                            instanceLock.ReleaseMutex();
                        }
                    }
                    finally
                    {
                        hotkeys.Dispose();
                    }
                }
            }

            return ExitOk;
        }

        /// <summary>
        /// Owns whichever display blanker is currently holding the screens dark.
        ///
        /// There is at most one, and a new lock replaces the old one rather than
        /// leaving two of them counting requests against the same monitor. It is
        /// a class rather than a captured local so that both callers - the lid
        /// and the hotkey - go through the same replacement.
        /// </summary>
        private sealed class ScreenHolder : IDisposable
        {
            private readonly ISessionLocker _locker;
            private readonly IDisplayController _displays;
            private readonly IUserInputMonitor _input;
            private AfkSession _current;

            public ScreenHolder(ISessionLocker locker, IDisplayController displays, IUserInputMonitor input)
            {
                _locker = locker;
                _displays = displays;
                _input = input;
            }

            /// <summary>Starts holding the screens dark. Does not lock; the caller already did.</summary>
            public void DarkenAlreadyLocked()
            {
                Replace(false);
            }

            public void StartAndLock()
            {
                Replace(true);
            }

            private void Replace(bool lockSession)
            {
                AfkSession previous = _current;
                _current = null;
                if (previous != null)
                {
                    // Lock before the clean-up: keyboard firmware can keep it busy for seconds.
                    if (lockSession) LockNow();
                    previous.Dispose();
                }

                AfkSession session = StartSession(lockSession);
                if (session != null)
                {
                    _current = session;
                    AfkSession adopted = session;
                    session.Finished += delegate
                    {
                        if (ReferenceEquals(_current, adopted)) _current = null;
                    };
                }
            }

            private void LockNow()
            {
                try
                {
                    _locker.Lock();
                }
                catch (Exception)
                {
                }
            }

            private AfkSession StartSession(bool lockSession)
            {
                try
                {
                    var power = new WindowsPowerConfiguration();
                    return AfkSession.Start(
                        _locker,
                        _displays,
                        _input,
                        new TemporaryPowerMode(power, new WindowsExecutionStateController()),
                        KeyboardLightingSessionFactory.Create(),
                        AfkRecovery.ForExecutable(Path.Combine(
                            AppDomain.CurrentDomain.BaseDirectory, "AFKLocker.exe")),
                        lockSession,
                        AfkOptions.FromSettings(LoadSettingsOrNull()));
                }
                catch (Exception)
                {
                    return null;
                }
            }

            /// <summary>Read per activation, so a Setup change applies to the next one.</summary>
            private static AutoLockSettings LoadSettingsOrNull()
            {
                try
                {
                    return new FileSettingsStore().Load();
                }
                catch (Exception)
                {
                    return null;
                }
            }

            public void Dispose()
            {
                if (_current == null) return;
                _current.Dispose();
                _current = null;
            }
        }

        /// <summary>
        /// Diagnostics. Writes to the console of whoever launched it, if there
        /// is one - the helper is a windowless program, so it has none of its
        /// own and must never create one.
        /// </summary>
        private static int ReportStatus()
        {
            WatcherState state = new WatcherController().GetState();
            var autostart = new RunKeyAutostartRegistry();
            AutoLockSettings settings = new FileSettingsStore().Load();
            AutostartInspection entry = AutostartInspector.Inspect(autostart,
                WatcherController.DefaultWatcherPath);

            WriteLine("AFKLocker helper");
            WriteLine("  lock mode : " + (settings.Mode == LockMode.Automatic ? "automatic" : "manual"));
            WriteLine("  hotkey    : " + (settings.HotkeyEnabled
                ? settings.Hotkey.Describe()
                : "off"));
            WriteLine("  needs it  : " + DescribeFeatures(settings.RequiredFeatures));
            WriteLine("  state     : " + DescribeState(state));
            WriteLine("  autostart : " + AutostartInspector.Describe(entry.State));

            bool wanted = settings.RequiredFeatures != HelperFeatures.None;

            if (!wanted)
                return state == WatcherState.NotRunning
                    && entry.State == AutostartState.Absent ? 0 : 1;

            return state == WatcherState.Ready
                && entry.State == AutostartState.Correct ? 0 : 1;
        }

        private static string DescribeFeatures(HelperFeatures features)
        {
            if (features == HelperFeatures.None) return "nothing - the helper should not be running";
            var parts = new System.Collections.Generic.List<string>();
            if ((features & HelperFeatures.LidLock) != 0) parts.Add("lid close");
            if ((features & HelperFeatures.GlobalHotkey) != 0) parts.Add("the global hotkey");
            if ((features & HelperFeatures.TrayIcon) != 0) parts.Add("the tray icon");
            return string.Join(" and ", parts);
        }

        private static string DescribeState(WatcherState state)
        {
            switch (state)
            {
                case WatcherState.Ready:
                    return "ready (every enabled feature is registered)";
                case WatcherState.Starting:
                    return "starting (running, not ready yet)";
                case WatcherState.Unhealthy:
                    return "unhealthy (a readiness signal outlived its process)";
                default:
                    return "not running";
            }
        }

        private static int StopRunningWatcher()
        {
            bool stopped = new WatcherController().Stop(TimeSpan.FromSeconds(5));
            WriteLine(stopped ? "AFKLocker helper stopped." : "AFKLocker helper did not stop.");
            return stopped ? 0 : 1;
        }

        private static int ShowHelp()
        {
            WriteLine("AFKLockerWatcher - the optional AFKLocker background helper.");
            WriteLine("");
            WriteLine("It runs only while automatic locking, the global hotkey or the tray icon is switched on,");
            WriteLine("and registers only what those need. It does not watch the keyboard: the");
            WriteLine("hotkey is a RegisterHotKey reservation for one combination.");
            WriteLine("");
            WriteLine("  (no arguments)  Run the helper.");
            WriteLine("  --status        Report settings, helper state, and autostart.");
            WriteLine("  --stop          Ask a running helper to exit.");
            WriteLine("");
            WriteLine("Exit codes when running: 0 exited normally, 2 could not register for lid");
            WriteLine("events, 3 another helper already holds this session, 4 Windows refused the");
            WriteLine("hotkey, 5 nothing is switched on so there was nothing to do.");
            WriteLine("");
            WriteLine("Turn these on or off in AFKLocker Setup, which also manages autostart.");
            return 0;
        }

        private static void WriteLine(string text)
        {
            AttachConsole(ATTACH_PARENT_PROCESS);
            Console.WriteLine(text);
        }

        private static bool HasFlag(string[] args, params string[] names)
        {
            return args.Any(arg =>
            {
                string flag = (arg ?? string.Empty).TrimStart('-', '/').ToLowerInvariant();
                return names.Any(name => string.Equals(flag, name, StringComparison.OrdinalIgnoreCase));
            });
        }
    }
}
