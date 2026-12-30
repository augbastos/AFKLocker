using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    internal static class RemoteGuardTests
    {
        private const bool Device = true;
        private const bool Program = false;

        private sealed class FakeGuard : IRemoteGuard
        {
            public int Starts;
            public int Stops;
            public bool Up;
            public bool Throws;
            public IntPtr Prompt;
            public IntPtr PromptAtStop;

            public event Action<bool> Input;

            public bool Listened { get { return Input != null; } }

            public void Start() { Starts++; Up = true; Fail(); }
            public void KeepOnTop(IntPtr prompt) { Prompt = prompt; Fail(); }
            public void Stop(IntPtr prompt) { Stops++; Up = false; PromptAtStop = prompt; Fail(); }

            public void Fire(bool fromDevice) { if (Input != null) Input(fromDevice); }

            private void Fail() { if (Throws) throw new InvalidOperationException("simulated"); }
        }

        private sealed class FakeLockState : ISessionLockState
        {
            public bool? Locked = true;
            public bool? IsLocked() { return Locked; }
        }

        private sealed class FakeInput : IUserInputMonitor
        {
            public uint LastInputTick { get { return 1000; } }
        }

        private sealed class NoSleep : IExecutionStateController
        {
            public void PreventSystemSleep() { }
            public void RestoreDefault() { }
        }

        private sealed class Rig : IDisposable
        {
            public DateTime Now = new DateTime(2030, 1, 1, 22, 0, 0, DateTimeKind.Utc);
            public readonly FakeLockState Windows = new FakeLockState();
            public readonly FakeSessionLocker Locker = new FakeSessionLocker();
            public readonly FakeGuard Guard = new FakeGuard();
            public readonly DisplayBlanker Blanker;

            public Rig(AfkMode mode, bool? locked)
            {
                Windows.Locked = locked;
                Blanker = new DisplayBlanker(new FakeDisplayController(), new FakeInput(), mode, Locker, Windows,
                    delegate { return Now; }, 10) { Guard = Guard };
                Assert.True(Blanker.Start(), "started");
            }

            public void Run(int seconds)
            {
                for (int i = 0; i < seconds; i++)
                {
                    Now = Now.AddSeconds(1);
                    Blanker.TickForTest();
                }
            }

            public void Set(bool locked)
            {
                Windows.Locked = locked;
                Run(2);
            }

            public void Dispose() { Blanker.Dispose(); }
        }

        [Test("injected: the cover needs protected AFK and an unlock after a confirmed lock")]
        private static void OnlyAfterAnUnlock()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Run(3600);
                rig.Guard.Fire(Device);
                Assert.Equal(0, rig.Guard.Starts, "nothing while locked");
                rig.Set(false);
                Assert.Equal(1, rig.Guard.Starts, "covered on the unlock");
            }
            using (var rig = new Rig(AfkMode.Standard, true))
            {
                rig.Run(5);
                rig.Set(false);
                Assert.Equal(0, rig.Guard.Starts, "standard AFK ends instead");
            }
            using (var rig = new Rig(AfkMode.Protected, false))
            {
                rig.Run(60);
                Assert.Equal(0, rig.Guard.Starts, "a lock that never happened is not an unlock");
            }
        }

        [Test("injected: a device used first is a person at the PC: uncovered, and nothing locks until the next lock")]
        private static void PersonAtThePc()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Run(5);
                rig.Set(false);
                rig.Guard.Fire(Device);
                Assert.False(rig.Guard.Up, "uncovered at once");
                rig.Guard.Fire(Program);
                rig.Guard.Fire(Device);
                rig.Run(8 * 3600);
                Assert.Equal(1, rig.Guard.Starts, "never covered again");
                Assert.Equal(0, rig.Locker.LockCount, "never locked");

                rig.Set(true);
                rig.Set(false);
                Assert.Equal(2, rig.Guard.Starts, "the next unlock starts over");
            }
        }

        [Test("injected: a program used first keeps the cover, and a device then locks Windows")]
        private static void RemoteUseThenAHand()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Run(5);
                rig.Set(false);
                rig.Guard.Fire(Program);
                rig.Run(20 * 60);
                Assert.True(rig.Guard.Up, "still covered");
                Assert.Equal(0, rig.Locker.LockCount, "remote work is left alone");

                rig.Guard.Fire(Device);
                Assert.Equal(1, rig.Locker.LockCount, "locked at the first touch");
                for (int i = 0; i < 500; i++) rig.Guard.Fire(Device);
                Assert.Equal(1, rig.Locker.LockCount, "one mouse movement asks once");
                Assert.True(rig.Guard.Up, "covered until Windows is locked");
                rig.Run(3);
                rig.Guard.Fire(Device);
                Assert.Equal(2, rig.Locker.LockCount, "asked again when Windows did not lock");

                rig.Set(true);
                Assert.False(rig.Guard.Up, "the lock screen is not covered");
                rig.Set(false);
                rig.Guard.Fire(Device);
                Assert.False(rig.Guard.Up, "the person who then signs in is not taken for the remote one");
                Assert.Equal(2, rig.Locker.LockCount, "and is not locked out");
            }
        }

        [Test("injected: after a dropped connection nothing locks for being idle, and the screens stay covered")]
        private static void DroppedConnection()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Run(5);
                rig.Set(false);
                rig.Guard.Fire(Program);
                rig.Run(3 * 3600);
                Assert.True(rig.Guard.Up, "covered three hours later");
                Assert.Equal(0, rig.Locker.LockCount, "not locked for being idle");
                rig.Guard.Fire(Device);
                Assert.Equal(1, rig.Locker.LockCount, "whoever touches it meets the lock");
            }
        }

        [Test("injected: coming back and closing both uncover and stop listening")]
        private static void EveryEndUncovers()
        {
            using (var rig = new Rig(AfkMode.Protected, true))
            {
                rig.Run(5);
                rig.Set(false);
                rig.Blanker.KeepAboveGuard((IntPtr)7);
                rig.Run(1);
                Assert.True(rig.Guard.Prompt == (IntPtr)7, "I'm back is kept above the cover");
                Assert.True(rig.Blanker.Return(), "returned");
                Assert.False(rig.Guard.Up || rig.Guard.Listened, "uncovered by I'm back");
                Assert.True(rig.Guard.PromptAtStop == (IntPtr)7, "the window is given back");
                Assert.Equal(1, rig.Guard.Stops, "once");
            }
            var closed = new Rig(AfkMode.Protected, true);
            closed.Run(5);
            closed.Set(false);
            closed.Dispose();
            Assert.False(closed.Guard.Up || closed.Guard.Listened, "uncovered when the session is closed");
        }

        [Test("random orders, seeds 1..300: covered only while unlocked, locked by input only after remote use")]
        private static void RandomOrders()
        {
            for (int seed = 1; seed <= 300; seed++)
            {
                var random = new Random(seed);
                using (var rig = new Rig(AfkMode.Protected, true))
                {
                    rig.Run(3);
                    bool locked = true, person = false, remote = false;
                    for (int step = 0; step < 60; step++)
                    {
                        int before = rig.Locker.LockCount;
                        switch (random.Next(5))
                        {
                            case 0:
                                locked = !locked;
                                person = remote = false;
                                rig.Set(locked);
                                break;
                            case 1:
                                rig.Guard.Fire(Program);
                                remote |= !locked && !person;
                                break;
                            case 2:
                                rig.Run(3);
                                rig.Guard.Fire(Device);
                                Assert.Equal(remote ? 1 : 0, rig.Locker.LockCount - before, "locks, seed " + seed);
                                person |= !locked && !remote;
                                break;
                            default:
                                rig.Run(random.Next(200));
                                break;
                        }
                        Assert.Equal(!locked && !person, rig.Guard.Up, "covered, seed " + seed + " step " + step);
                    }
                }
            }
        }

        private sealed class SessionRig : IDisposable
        {
            public readonly FakeLockState Windows = new FakeLockState();
            public readonly FakeSessionLocker Locker = new FakeSessionLocker();
            public readonly FakePowerConfiguration Power = new FakePowerConfiguration();
            public readonly FakeGuard Guard = new FakeGuard();
            public readonly ReturnPromptWindow Prompt = new ReturnPromptWindow { KeepHidden = true };
            public readonly AfkSession Session;
            private readonly string _path = Path.Combine(Path.GetTempPath(),
                "afklocker-guard-test-" + Guid.NewGuid().ToString("N") + ".txt");

            public SessionRig(bool guarded, bool guardThrows)
            {
                Guard.Throws = guardThrows;
                Power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Sleep);
                var options = new AfkOptions(AfkMode.Protected, null, delegate { return Prompt; }, Windows)
                {
                    RemoteGuard = guarded ? Guard : null
                };
                Session = AfkSession.Start(Locker, new FakeDisplayController(), new FakeInput(),
                    new TemporaryPowerMode(Power, new NoSleep(), _path), null, null, true, options);
            }

            public void Unlock()
            {
                Assert.True(UiPump.Until(delegate { return Screens.LockSeen; }, 5000), "lock seen");
                Windows.Locked = false;
                Assert.True(UiPump.Until(delegate { return Prompt.FormForTest != null; }, 5000), "I'm back offered");
            }

            private DisplayBlanker Screens { get { return (DisplayBlanker)Session.ScreensForTest; } }

            public string Message { get { return Prompt.FormForTest.Controls[0].Controls[0].Text; } }

            public void Dispose()
            {
                Session.Dispose();
                foreach (string path in new[] { _path, _path + ".lock", _path + ".tmp" }) File.Delete(path);
            }
        }

        [Test("the I'm back window goes above the cover and says what to do with black screens, only with the option on")]
        private static void PromptAboveTheCover()
        {
            using (var rig = new SessionRig(true, false))
            {
                rig.Unlock();
                Assert.True(rig.Guard.Prompt == rig.Prompt.Handle && rig.Prompt.Handle != IntPtr.Zero, "its window is the one kept on top");
                Assert.True(rig.Message.Contains(AfkSession.GuardMessage), "says how to get the picture back");
            }
            using (var rig = new SessionRig(false, false))
            {
                rig.Unlock();
                Assert.False(rig.Message.Contains(AfkSession.GuardMessage), "nothing new with the option off");
                Assert.Equal(0, rig.Guard.Starts, "no cover");
            }
        }

        [Test("a cover that fails at every step stops neither the lock, the return nor the lid restore")]
        private static void FailuresStopNothing()
        {
            using (var rig = new SessionRig(true, true))
            {
                Assert.Equal((uint)LidAction.DoNothing, rig.Power.Get(PowerSettings.LidCloseAc), "the lid is held");
                rig.Unlock();
                rig.Guard.Fire(Program);
                rig.Guard.Fire(Device);
                Assert.Equal(2, rig.Locker.LockCount, "the first lock and the one after remote use");
                rig.Prompt.RaiseBackClickedForTest();
                Assert.True(rig.Session.HasFinished, "I'm back still ends it");
                Assert.Equal((uint)LidAction.Sleep, rig.Power.Get(PowerSettings.LidCloseAc), "the lid setting is back");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE
        {
            public ushort UsagePage;
            public ushort Usage;
            public uint Flags;
            public IntPtr Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRegisteredRawInputDevices([In, Out] RAWINPUTDEVICE[] devices, ref uint count, uint size);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        private static List<RAWINPUTDEVICE> Registered()
        {
            uint size = (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE));
            uint count = 0;
            GetRegisteredRawInputDevices(null, ref count, size);
            var devices = new RAWINPUTDEVICE[count];
            if (count > 0) GetRegisteredRawInputDevices(devices, ref count, size);
            return new List<RAWINPUTDEVICE>(devices);
        }

        [Test("system: listening registers mouse and keyboard for this process only while the cover is up")]
        private static void RegistrationComesAndGoes()
        {
            int heard = 0;
            var origin = new InputOriginWindow(delegate { heard++; });
            Assert.Equal(0, Registered().Count, "nothing before");
            Assert.True(origin.Start(), "registered");
            try
            {
                List<RAWINPUTDEVICE> devices = Registered();
                Assert.Equal(2, devices.Count, "two kinds of device");
                foreach (RAWINPUTDEVICE device in devices)
                {
                    Assert.True(device.UsagePage == 1 && (device.Usage == 2 || device.Usage == 6), "mouse or keyboard");
                    Assert.True(device.Target == origin.Handle, "sent to the hidden window");
                }
                SendMessage(origin.Handle, 0x00FF, IntPtr.Zero, IntPtr.Zero);
                Assert.Equal(0, heard, "input Windows will not describe says nothing");
            }
            finally
            {
                origin.Stop();
            }
            Assert.Equal(0, Registered().Count, "nothing after");
            origin.Stop();
        }

        [Test("system: the cover, never shown: black, on every screen, clicks pass, out of captures, below I'm back")]
        private static void CoverWindow()
        {
            const int GWL_EXSTYLE = -20;
            const int TopmostTransparentLayeredNoActivate = 0x8 | 0x20 | 0x80000 | 0x08000000;
            var curtain = new CurtainWindow();
            using (var prompt = new ReturnPromptWindow { KeepHidden = true })
            {
                prompt.Show("test", false);
                try
                {
                    Assert.Null(curtain.Create(), "Windows accepts it");
                    curtain.Cover(false);
                    uint affinity;
                    Assert.True(GetWindowDisplayAffinity(curtain.Handle, out affinity) && affinity == 0x11, "left out of captures");
                    Assert.Equal(TopmostTransparentLayeredNoActivate,
                        GetWindowLong(curtain.Handle, GWL_EXSTYLE) & TopmostTransparentLayeredNoActivate, "styles");
                    AssertCoversEverything(curtain.Handle);

                    SetWindowPos(curtain.Handle, IntPtr.Zero, 5, 5, 10, 10, 0x0004 | 0x0010);
                    SendMessage(curtain.Handle, 0x007E, IntPtr.Zero, IntPtr.Zero);
                    AssertCoversEverything(curtain.Handle);

                    using (var bitmap = new Bitmap(8, 8))
                    {
                        using (Graphics g = Graphics.FromImage(bitmap))
                        {
                            g.Clear(Color.White);
                            IntPtr hdc = g.GetHdc();
                            SendMessage(curtain.Handle, 0x0014, hdc, IntPtr.Zero);
                            g.ReleaseHdc(hdc);
                        }
                        Assert.Equal(Color.Black.ToArgb() & 0xFFFFFF, bitmap.GetPixel(4, 4).ToArgb() & 0xFFFFFF, "black");
                    }

                    curtain.KeepOnTop(prompt.Handle);
                    Assert.True(IsBelow(curtain.Handle, prompt.Handle), "I'm back is above");
                    curtain.KeepOnTop(prompt.Handle);
                    Assert.True(IsBelow(curtain.Handle, prompt.Handle), "and stays above");
                    Assert.False(IsWindowVisible(curtain.Handle) || prompt.FormForTest.Visible, "nothing was shown");

                    curtain.Uncover(prompt.Handle);
                    Assert.True(curtain.Handle == IntPtr.Zero, "gone");
                    Assert.Equal(0, GetWindowLong(prompt.Handle, GWL_EXSTYLE) & 0x8, "I'm back is an ordinary window again");
                }
                finally
                {
                    curtain.Destroy();
                }
            }
        }

        private static bool IsBelow(IntPtr hwnd, IntPtr other)
        {
            const uint GW_HWNDPREV = 3;
            for (IntPtr above = GetWindow(hwnd, GW_HWNDPREV); above != IntPtr.Zero; above = GetWindow(above, GW_HWNDPREV))
                if (above == other) return true;
            return false;
        }

        private static void AssertCoversEverything(IntPtr hwnd)
        {
            RECT rect;
            Assert.True(GetWindowRect(hwnd, out rect), "has a place");
            Assert.Equal(GetSystemMetrics(76) + "," + GetSystemMetrics(77) + " " + GetSystemMetrics(78) + "x" + GetSystemMetrics(79),
                rect.Left + "," + rect.Top + " " + (rect.Right - rect.Left) + "x" + (rect.Bottom - rect.Top), "every screen");
        }
    }
}
