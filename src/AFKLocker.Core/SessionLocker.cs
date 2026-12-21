using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace AFKLocker.Core
{
    /// <summary>
    /// Locks the interactive session.
    ///
    /// Behind an interface for one practical reason: a test that called the real
    /// thing would lock the machine running the test suite.
    /// </summary>
    public interface ISessionLocker
    {
        void Lock();
    }

    /// <summary>
    /// Locks the session with user32!LockWorkStation.
    ///
    /// This locks the session and nothing else. It does not suspend the machine,
    /// stop processes, or sign the user out - which is exactly the point:
    /// everything running keeps running behind the lock screen.
    /// </summary>
    public sealed class WindowsSessionLocker : ISessionLocker
    {
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LockWorkStation();

        public void Lock()
        {
            if (!LockWorkStation())
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error,
                    "Windows refused to lock the session: " + new Win32Exception(error).Message);
            }
        }
    }

    /// <summary>Whether the interactive session is locked right now.</summary>
    public interface ISessionLockState
    {
        /// <summary>True locked, false unlocked, null when Windows will not say.</summary>
        bool? IsLocked();
    }

    /// <summary>
    /// Asks Terminal Services for this session's lock flag
    /// (WTSSessionInfoEx, WTSINFOEX_LEVEL1.SessionFlags). Supported from
    /// Windows 10 on, where the flag is no longer inverted as on Windows 7.
    /// </summary>
    public sealed class WindowsSessionLockState : ISessionLockState
    {
        private const int WTSSessionInfoEx = 25;
        private const int WTS_SESSIONSTATE_LOCK = 0;
        private const int WTS_SESSIONSTATE_UNLOCK = 1;
        // WTSINFOEXW: DWORD Level, 4 bytes of padding (the union holds LARGE_INTEGERs,
        // so it is 8-byte aligned), then WTSINFOEX_LEVEL1_W: SessionId, SessionState,
        // SessionFlags. Measured on Windows 11 x64: flags at 16, state at 12.
        private const int SessionFlagsOffset = 16;
        private static readonly IntPtr CurrentServer = IntPtr.Zero;
        private const int CurrentSession = -1;

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId,
            int infoClass, out IntPtr buffer, out int bytesReturned);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr memory);

        public bool? IsLocked()
        {
            IntPtr buffer;
            int bytes;
            if (!WTSQuerySessionInformationW(CurrentServer, CurrentSession, WTSSessionInfoEx,
                    out buffer, out bytes))
                return null;
            try
            {
                if (bytes < SessionFlagsOffset + 4) return null;
                var data = new byte[SessionFlagsOffset + 4];
                Marshal.Copy(buffer, data, 0, data.Length);
                return FromBuffer(data);
            }
            finally
            {
                WTSFreeMemory(buffer);
            }
        }

        /// <summary>Reads the lock flag out of a WTSINFOEXW buffer; null when it cannot tell.</summary>
        internal static bool? FromBuffer(byte[] data)
        {
            if (data == null || data.Length < SessionFlagsOffset + 4) return null;
            if (BitConverter.ToInt32(data, 0) != 1) return null; // only Level 1 is documented
            int flags = BitConverter.ToInt32(data, SessionFlagsOffset);
            if (flags == WTS_SESSIONSTATE_LOCK) return true;
            if (flags == WTS_SESSIONSTATE_UNLOCK) return false;
            return null;
        }
    }

    /// <summary>
    /// Turns the display off without suspending the system.
    ///
    /// This is an extra, not part of the main flow. Windows re-lights the
    /// monitor on its own when the lock screen appears, so software display-off
    /// is not a reliable way to get a dark screen at lock time - closing the lid
    /// is. Offered separately for desktop users and for turning the screen off
    /// while staying at the machine.
    /// </summary>
    public interface IDisplayController
    {
        void TurnOff();

        /// <summary>Wakes every attached display without synthesizing user input.</summary>
        void TurnOn();
    }

    /// <inheritdoc cref="IDisplayController"/>
    public sealed class WindowsDisplayController : IDisplayController
    {
        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);
        private const int WM_SYSCOMMAND = 0x0112;
        private const int SC_MONITORPOWER = 0xF170;
        private const int MONITOR_ON = -1;
        private const int MONITOR_OFF = 2;

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        /// <summary>
        /// Asks every top-level window's default handler to put the monitors
        /// into standby, which is what actually powers a panel down rather than
        /// painting it black.
        ///
        /// Deliberately PostMessage rather than SendMessage. A synchronous
        /// broadcast waits on every top-level window and was measured blocking
        /// for almost ten seconds on the target machine. AFK mode has to answer
        /// an external-monitor relight immediately, so the request is queued to
        /// every window and this thread stays free for the next lid/display event.
        /// </summary>
        public void TurnOff()
        {
            SendPowerCommand(MONITOR_OFF);
        }

        public void TurnOn()
        {
            SendPowerCommand(MONITOR_ON);
        }

        private static void SendPowerCommand(int state)
        {
            if (!PostMessage(HWND_BROADCAST, WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER),
                    new IntPtr(state)))
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error,
                    "Windows refused the display power request: " + new Win32Exception(error).Message);
            }
        }
    }
}
