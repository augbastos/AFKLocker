using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    /// <summary>
    /// The hidden notification window against the real Windows window manager.
    /// Messages are only ever posted or sent to the window's own handle: nothing
    /// is broadcast, no monitor power request is made, nothing is locked.
    ///
    /// "injected" tests send the message themselves. They prove what AFKLocker
    /// does with it, not that Windows ever sends it. "system" tests register for
    /// real and see what Windows sends on its own.
    /// </summary>
    internal static class DisplayWindowTests
    {
        private const uint WM_DISPLAYCHANGE = 0x007E;
        private const uint WM_DEVICECHANGE = 0x0219;
        private const uint WM_POWERBROADCAST = 0x0218;
        private const int DBT_DEVNODES_CHANGED = 0x0007;
        private const int DBT_DEVICEARRIVAL = 0x8000;
        private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
        private const int PBT_APMSUSPEND = 0x0004;
        private const int PBT_POWERSETTINGCHANGE = 0x8013;
        private const uint GA_PARENT = 1;
        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_TOOLWINDOW = 0x80;

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong32(IntPtr hwnd, int index);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        private static long ExStyle(IntPtr hwnd)
        {
            return IntPtr.Size == 8
                ? GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64()
                : GetWindowLong32(hwnd, GWL_EXSTYLE);
        }

        private sealed class RecordingSink : IDisplayEventSink
        {
            public readonly List<string> Calls = new List<string>();

            public void OnDisplayState(DisplayState state) { Calls.Add("display:" + state); }
            public void OnLid(LidState state) { Calls.Add("lid:" + state); }
            public void OnTopologyChange() { Calls.Add("topology"); }
            public void OnResume() { Calls.Add("resume"); }
            public void OnPowerSource(int source) { Calls.Add("source:" + source); }
            public void OnBatteryPercent(int percent) { Calls.Add("battery:" + percent); }

            public int Count(string prefix)
            {
                int n = 0;
                foreach (string c in Calls) if (c.StartsWith(prefix, StringComparison.Ordinal)) n++;
                return n;
            }
        }

        private static string Joined(RecordingSink sink)
        {
            return string.Join(",", sink.Calls.ToArray());
        }

        /// <summary>A window with no power registrations: only what the test sends reaches the sink.</summary>
        private static DisplayNotificationWindow Quiet(RecordingSink sink)
        {
            var window = new DisplayNotificationWindow(sink);
            window.CreateWindow();
            UiPump.Settle(30);
            sink.Calls.Clear();
            return window;
        }

        [Test("the notification window is a hidden top-level tool window, not message-only, and a broadcast recipient")]
        private static void WindowIsTopLevelHiddenAndEnumerable()
        {
            var sink = new RecordingSink();
            var window = Quiet(sink);
            try
            {
                IntPtr handle = window.Handle;
                Assert.True(handle != IntPtr.Zero, "has a handle");
                Assert.True(IsWindow(handle), "is a real window");
                Assert.True(GetAncestor(handle, GA_PARENT) == GetDesktopWindow(),
                    "its parent is the desktop: a message-only window would not be");
                Assert.False(IsWindowVisible(handle), "never visible");
                Assert.True((ExStyle(handle) & WS_EX_TOOLWINDOW) != 0, "tool window: no taskbar button, no Alt+Tab");

                bool found = false;
                EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    if (h == handle) found = true;
                    return true;
                }, IntPtr.Zero);
                Assert.True(found, "EnumWindows lists it, so top-level broadcasts reach it");
            }
            finally
            {
                window.Stop();
            }
            Assert.False(IsWindow(window.Handle) && window.Handle != IntPtr.Zero, "destroyed on Stop");
        }

        private static void Post(DisplayNotificationWindow window, uint msg, int wParam)
        {
            bool posted = PostMessage(window.Handle, msg, (IntPtr)wParam, IntPtr.Zero);
            int error = Marshal.GetLastWin32Error();
            Assert.True(posted, "posted to its own handle: msg 0x" + msg.ToString("X") + " wParam 0x" + wParam.ToString("X")
                + " error " + error);
        }

        [Test("injected: posted display change, device-nodes change and resume reach the sink; other device changes do not")]
        private static void PostedMessagesAreDispatched()
        {
            var sink = new RecordingSink();
            var window = Quiet(sink);
            try
            {
                Post(window, WM_DISPLAYCHANGE, 0);
                Post(window, WM_DEVICECHANGE, DBT_DEVNODES_CHANGED);
                // Windows refuses to post WM_DEVICECHANGE codes that carry a pointer
                // (ERROR_MESSAGE_SYNC_ONLY, 1159), so this one is sent.
                SendMessage(window.Handle, WM_DEVICECHANGE, (IntPtr)DBT_DEVICEARRIVAL, IntPtr.Zero);
                Post(window, WM_POWERBROADCAST, PBT_APMRESUMEAUTOMATIC);
                Post(window, WM_POWERBROADCAST, PBT_APMSUSPEND);

                UiPump.Until(delegate { return sink.Calls.Count >= 3; }, 2000);
                UiPump.Settle(60);

                Assert.Equal("topology,topology,resume", Joined(sink),
                    "display change, devnodes change and resume; the other wParams are ignored");
            }
            finally
            {
                window.Stop();
            }
        }

        private static IntPtr Setting(Guid setting, int dataLength, int value, out int allocated)
        {
            allocated = 24;
            IntPtr block = Marshal.AllocHGlobal(allocated);
            for (int i = 0; i < allocated; i++) Marshal.WriteByte(block, i, 0);
            Marshal.StructureToPtr(setting, block, false);
            Marshal.WriteInt32(block, 16, dataLength);
            Marshal.WriteInt32(block, 20, value);
            return block;
        }

        private static void SendSetting(DisplayNotificationWindow window, Guid setting, int dataLength, int value)
        {
            int size;
            IntPtr block = Setting(setting, dataLength, value, out size);
            try
            {
                SendMessage(window.Handle, WM_POWERBROADCAST, (IntPtr)PBT_POWERSETTINGCHANGE, block);
            }
            finally
            {
                Marshal.FreeHGlobal(block);
            }
        }

        [Test("injected: power setting notifications: each handled setting dispatches, invalid values and short data are ignored")]
        private static void PowerSettingsAreDispatchedOrIgnored()
        {
            var sink = new RecordingSink();
            var window = Quiet(sink);
            try
            {
                foreach (Guid display in new[]
                {
                    DisplayNotificationWindow.GuidConsoleDisplayState,
                    DisplayNotificationWindow.GuidSessionDisplayStatus
                })
                {
                    sink.Calls.Clear();
                    SendSetting(window, display, 4, 0);
                    SendSetting(window, display, 4, 1);
                    SendSetting(window, display, 4, 2);
                    SendSetting(window, display, 4, 3);    // not a display state
                    SendSetting(window, display, 4, -1);
                    SendSetting(window, display, 2, 1);    // data too short to hold a value
                    SendSetting(window, display, 0, 1);
                    Assert.Equal("display:Off,display:On,display:Dimmed", Joined(sink), "display state");
                }

                sink.Calls.Clear();
                Guid lid = DisplayNotificationWindow.GuidLidSwitchStateChange;
                SendSetting(window, lid, 4, 0);
                SendSetting(window, lid, 4, 1);
                SendSetting(window, lid, 4, 2);            // not a lid state
                SendSetting(window, lid, 3, 1);            // short
                Assert.Equal("lid:Closed,lid:Opened", Joined(sink), "lid");

                sink.Calls.Clear();
                Guid source = DisplayNotificationWindow.GuidAcDcPowerSource;
                SendSetting(window, source, 4, 0);
                SendSetting(window, source, 4, 1);
                SendSetting(window, source, 4, 2);
                SendSetting(window, source, 1, 1);         // short
                Assert.Equal("source:0,source:1,source:2", Joined(sink), "power source");

                sink.Calls.Clear();
                Guid battery = DisplayNotificationWindow.GuidBatteryPercentageRemaining;
                SendSetting(window, battery, 4, 100);
                SendSetting(window, battery, 4, 0);
                SendSetting(window, battery, 3, 50);       // short
                Assert.Equal("battery:100,battery:0", Joined(sink), "battery percent");

                sink.Calls.Clear();
                SendSetting(window, Guid.NewGuid(), 4, 1);  // a setting nobody asked for
                SendMessage(window.Handle, WM_POWERBROADCAST, (IntPtr)PBT_POWERSETTINGCHANGE, IntPtr.Zero);
                Assert.Equal(string.Empty, Joined(sink), "unknown setting and null pointer are ignored");

                // A longer payload than needed is still read from the same offset.
                SendSetting(window, battery, 8, 42);
                Assert.Equal("battery:42", Joined(sink), "extra data is harmless");
            }
            finally
            {
                window.Stop();
            }
        }

        [Test("system: a real registration makes Windows report the current display state on its own")]
        private static void RealRegistrationReportsDisplayState()
        {
            var sink = new RecordingSink();
            var window = new DisplayNotificationWindow(sink);
            try
            {
                bool ok = window.Start();
                bool arrived = UiPump.Until(delegate { return sink.Count("display:") > 0; }, 3000);
                Assert.True(arrived, "an initial display-state notification within 3 s; got: " + Joined(sink));
                // Informational only: a desktop has no lid, so none is required.
                Console.WriteLine("        [info] Start() returned {0}; lid registration accepted: {1}; lid notification arrived: {2}",
                    ok, window.LidRegistered, sink.Count("lid:") > 0);
            }
            finally
            {
                window.Stop();
            }
        }

        [Test("system registration, fake displays: a DisplayBlanker starts and stops cleanly")]
        private static void BlankerLifecycleWithFakeDisplay()
        {
            var displays = new FakeDisplayController();
            var blanker = new DisplayBlanker(displays, new ZeroInput());
            bool finished = false;
            blanker.Finished += delegate { finished = true; };
            Assert.True(blanker.Start(), "Windows provided the notifications AFK mode needs");
            Assert.True(displays.TurnOffCount >= 1, "activation asked the (fake) display to turn off");
            blanker.Dispose();
            UiPump.Settle(30);
            Assert.True(finished, "stopped");
        }

        private sealed class ZeroInput : IUserInputMonitor
        {
            public uint LastInputTick { get { return 0; } }
        }
    }
}
