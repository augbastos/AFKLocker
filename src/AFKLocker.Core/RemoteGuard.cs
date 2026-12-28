using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using AFKLocker.Core.Diagnostics;

namespace AFKLocker.Core
{
    public interface IRemoteGuard
    {
        event Action<bool> Input;

        void Start();

        void KeepOnTop(IntPtr prompt);

        void Stop(IntPtr prompt);
    }

    public sealed class WindowsRemoteGuard : IRemoteGuard
    {
        private readonly InputOriginWindow _origin;
        private readonly CurtainWindow _curtain = new CurtainWindow();

        public WindowsRemoteGuard()
        {
            _origin = new InputOriginWindow(delegate(bool fromDevice)
            {
                Action<bool> handler = Input;
                if (handler != null) handler(fromDevice);
            });
        }

        public event Action<bool> Input;

        public static string Problem()
        {
            var probe = new CurtainWindow();
            try
            {
                return probe.Create();
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
            finally
            {
                probe.Destroy();
            }
        }

        public void Start()
        {
            if (!_origin.Start()) return;
            // Over Remote Desktop the cover would hide the remote picture; the PC's own screens show the sign-in page.
            if (SystemInformation.TerminalServerSession) return;
            if (_curtain.Create() == null) _curtain.Cover(true);
            else _curtain.Destroy();
        }

        public void KeepOnTop(IntPtr prompt)
        {
            _curtain.KeepOnTop(prompt);
        }

        public void Stop(IntPtr prompt)
        {
            _curtain.Uncover(prompt);
            _origin.Stop();
        }
    }

    internal sealed class InputOriginWindow : NativeWindow
    {
        private const int WM_INPUT = 0x00FF;
        private const uint RIDEV_REMOVE = 0x00000001;
        private const uint RIDEV_INPUTSINK = 0x00000100;
        private const uint RID_HEADER = 0x10000005;
        private const ushort GenericDesktopPage = 1;
        private const ushort Mouse = 2;
        private const ushort Keyboard = 6;
        private static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort UsagePage;
            public ushort Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER
        {
            public uint Type;
            public uint Size;
            public IntPtr Device;
            public IntPtr WParam;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(IntPtr input, uint command, out RAWINPUTHEADER header,
            ref uint size, uint headerSize);

        private readonly Action<bool> _onInput;

        public InputOriginWindow(Action<bool> onInput)
        {
            _onInput = onInput;
        }

        public bool Start()
        {
            CreateHandle(new CreateParams { Parent = HWND_MESSAGE });
            if (Register(RIDEV_INPUTSINK, Handle)) return true;
            DestroyHandle();
            return false;
        }

        public void Stop()
        {
            if (Handle == IntPtr.Zero) return;
            Register(RIDEV_REMOVE, IntPtr.Zero);
            DestroyHandle();
        }

        private static bool Register(uint flags, IntPtr target)
        {
            var devices = new[]
            {
                new RAWINPUTDEVICE { UsagePage = GenericDesktopPage, Usage = Mouse, Flags = flags, Target = target },
                new RAWINPUTDEVICE { UsagePage = GenericDesktopPage, Usage = Keyboard, Flags = flags, Target = target }
            };
            return RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg != WM_INPUT)
            {
                base.WndProc(ref m);
                return;
            }

            RAWINPUTHEADER header;
            uint size = (uint)Marshal.SizeOf(typeof(RAWINPUTHEADER));
            bool read = GetRawInputData(m.LParam, RID_HEADER, out header, ref size, size) == size;
            base.WndProc(ref m);
            // No device: a program made it. Windows can also leave it out for a precision touchpad.
            if (read) _onInput(header.Device != IntPtr.Zero);
        }
    }

    internal sealed class CurtainWindow : NativeWindow
    {
        private const int FirstBuildLeftOutOfCaptures = 19041;
        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const uint LWA_ALPHA = 0x2;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const int SM_XVIRTUALSCREEN = 76;
        private const int SM_YVIRTUALSCREEN = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;
        private const int BLACK_BRUSH = 4;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

        [DllImport("user32.dll")]
        private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);

        [DllImport("gdi32.dll")]
        private static extern IntPtr GetStockObject(int index);

        public string Create()
        {
            int build;
            if (!int.TryParse(new WindowsEnvironmentProbe().OsBuild.Split('.')[0], out build)
                || build < FirstBuildLeftOutOfCaptures)
                return "it needs Windows 10 version 2004 or newer.";

            CreateHandle(new CreateParams
            {
                Caption = "AFKLocker cover",
                Style = WS_POPUP,
                ExStyle = WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE
            });
            if (SetLayeredWindowAttributes(Handle, 0, 255, LWA_ALPHA)
                && SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE)) return null;
            return "Windows would not leave it out of the remote picture (error " + Marshal.GetLastWin32Error() + ").";
        }

        public void Cover(bool show)
        {
            SetWindowPos(Handle, HWND_TOPMOST,
                GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
                GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN),
                SWP_NOACTIVATE | (show ? SWP_SHOWWINDOW : SWP_NOZORDER));
        }

        public void KeepOnTop(IntPtr prompt)
        {
            if (Handle == IntPtr.Zero) return;
            bool above = prompt != IntPtr.Zero && Raise(prompt, HWND_TOPMOST);
            Raise(Handle, above ? prompt : HWND_TOPMOST);
        }

        public void Uncover(IntPtr prompt)
        {
            if (Handle == IntPtr.Zero) return;
            DestroyHandle();
            if (prompt != IntPtr.Zero) Raise(prompt, HWND_NOTOPMOST);
        }

        public void Destroy()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
        }

        private static bool Raise(IntPtr hwnd, IntPtr after)
        {
            return SetWindowPos(hwnd, after, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_ERASEBKGND)
            {
                RECT client;
                GetClientRect(Handle, out client);
                FillRect(m.WParam, ref client, GetStockObject(BLACK_BRUSH));
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == WM_DISPLAYCHANGE) Cover(false);
        }
    }
}
