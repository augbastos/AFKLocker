using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AFKLocker.Core
{
    /// <summary>What the hidden notification window reports. Implemented by the display blanker.</summary>
    internal interface IDisplayEventSink
    {
        void OnDisplayState(DisplayState state);

        void OnLid(LidState state);

        /// <summary>A monitor was added, removed or re-detected.</summary>
        void OnTopologyChange();

        void OnResume();

        /// <summary>Raw PoAc/PoDc/PoHot value from the power source setting.</summary>
        void OnPowerSource(int source);

        void OnBatteryPercent(int percent);
    }

    /// <summary>
    /// The hidden window that receives display, lid, power-source, battery,
    /// topology and resume notifications.
    ///
    /// It is deliberately a top-level, never-visible tool window and not a
    /// message-only window: WM_DISPLAYCHANGE and WM_DEVICECHANGE are broadcast
    /// to top-level windows, and a message-only window is not a recipient.
    /// </summary>
    internal sealed class DisplayNotificationWindow : NativeWindow
    {
        internal static readonly Guid GuidConsoleDisplayState =
            new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");
        internal static readonly Guid GuidSessionDisplayStatus =
            new Guid("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5");
        internal static readonly Guid GuidLidSwitchStateChange =
            new Guid("BA3E0F4D-B817-4094-A2D1-D56379E6A0F3");
        internal static readonly Guid GuidAcDcPowerSource =
            new Guid("5D3E9A59-E9D5-4B00-A6BD-FF34FF516548");
        internal static readonly Guid GuidBatteryPercentageRemaining =
            new Guid("A7AD8041-B45A-4CAE-87A3-EECBB468A9E1");

        private const int WM_POWERBROADCAST = 0x0218;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_DEVICECHANGE = 0x0219;
        private const int DBT_DEVNODES_CHANGED = 0x0007;
        private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
        private const int PBT_POWERSETTINGCHANGE = 0x8013;
        private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int DataLengthOffset = 16;
        private const int DataOffset = 20;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient,
            ref Guid powerSettingGuid, int flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

        private readonly IDisplayEventSink _owner;
        private readonly List<IntPtr> _registrations = new List<IntPtr>();

        public DisplayNotificationWindow(IDisplayEventSink owner)
        {
            _owner = owner;
        }

        /// <summary>Whether the lid notification registration was accepted by Windows.</summary>
        internal bool LidRegistered { get; private set; }

        /// <summary>Display and lid are required; power source and battery are best effort.</summary>
        public bool Start()
        {
            CreateWindow();
            return RegisterNotifications();
        }

        /// <summary>Creates the hidden window without registering for anything.</summary>
        internal void CreateWindow()
        {
            if (Handle != IntPtr.Zero) return;
            var parameters = new CreateParams
            {
                Caption = "AFKLocker Display",
                X = 0,
                Y = 0,
                Height = 0,
                Width = 0,
                Style = 0,
                ExStyle = WS_EX_TOOLWINDOW
            };
            CreateHandle(parameters);
        }

        internal bool RegisterNotifications()
        {
            bool display = Register(GuidConsoleDisplayState);
            // The per-session status Microsoft recommends for user-mode apps; same values.
            Register(GuidSessionDisplayStatus);
            bool lid = Register(GuidLidSwitchStateChange);
            LidRegistered = lid;
            Register(GuidAcDcPowerSource);
            Register(GuidBatteryPercentageRemaining);
            return display && lid;
        }

        private bool Register(Guid setting)
        {
            IntPtr handle = RegisterPowerSettingNotification(Handle, ref setting, DEVICE_NOTIFY_WINDOW_HANDLE);
            if (handle == IntPtr.Zero) return false;
            _registrations.Add(handle);
            return true;
        }

        public void Stop()
        {
            foreach (IntPtr handle in _registrations) UnregisterPowerSettingNotification(handle);
            _registrations.Clear();
            if (Handle != IntPtr.Zero) DestroyHandle();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_POWERBROADCAST)
            {
                int code = m.WParam.ToInt32();
                if (code == PBT_POWERSETTINGCHANGE) Dispatch(m.LParam);
                else if (code == PBT_APMRESUMEAUTOMATIC) _owner.OnResume();
                m.Result = (IntPtr)1;
                return;
            }
            // Monitor added, removed or re-detected (an external monitor
            // waking itself often shows up only here, with no display-state change).
            if (m.Msg == WM_DISPLAYCHANGE ||
                (m.Msg == WM_DEVICECHANGE && m.WParam.ToInt32() == DBT_DEVNODES_CHANGED))
                _owner.OnTopologyChange();
            base.WndProc(ref m);
        }

        private void Dispatch(IntPtr lParam)
        {
            if (lParam == IntPtr.Zero) return;
            var setting = (Guid)Marshal.PtrToStructure(lParam, typeof(Guid));
            int dataLength = Marshal.ReadInt32(lParam, DataLengthOffset);
            if (dataLength < sizeof(int)) return;
            int value = Marshal.ReadInt32(lParam, DataOffset);

            if (setting == GuidConsoleDisplayState || setting == GuidSessionDisplayStatus)
            {
                if (value == (int)DisplayState.Off || value == (int)DisplayState.On ||
                    value == (int)DisplayState.Dimmed)
                    _owner.OnDisplayState((DisplayState)value);
            }
            else if (setting == GuidLidSwitchStateChange)
            {
                if (value == (int)LidState.Closed || value == (int)LidState.Opened)
                    _owner.OnLid((LidState)value);
            }
            else if (setting == GuidAcDcPowerSource)
            {
                _owner.OnPowerSource(value);
            }
            else if (setting == GuidBatteryPercentageRemaining)
            {
                _owner.OnBatteryPercent(value);
            }
        }
    }
}
