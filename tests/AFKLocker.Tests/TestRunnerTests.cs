using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace AFKLocker.Tests
{
    internal static class TestRunnerTests
    {
        private const uint WM_CLOSE = 0x0010;

        private delegate bool EnumThreadWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumThreadWindows(uint thread, EnumThreadWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [Test("an exception inside a timer fails the test that is running and opens no window")]
        private static void TimerExceptionFailsTheTest()
        {
            uint thread = GetCurrentThreadId();
            int shown = 0;
            bool done = false;
            Task watch = Task.Run(delegate
            {
                while (!Volatile.Read(ref done))
                {
                    EnumThreadWindows(thread, delegate(IntPtr hwnd, IntPtr unused)
                    {
                        if (!IsWindowVisible(hwnd)) return true;
                        Interlocked.Increment(ref shown);
                        PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        return true;
                    }, IntPtr.Zero);
                    Thread.Sleep(5);
                }
            });

            bool fired = false;
            Exception failure = TestRunner.Run(delegate
            {
                using (var timer = new System.Windows.Forms.Timer { Interval = 1 })
                {
                    timer.Tick += delegate
                    {
                        timer.Stop();
                        fired = true;
                        throw new InvalidOperationException("from a timer");
                    };
                    timer.Start();
                    UiPump.Until(delegate { return fired; }, 5000);
                    UiPump.Settle(100);
                }
            });
            Volatile.Write(ref done, true);
            watch.Wait();

            Assert.True(fired, "the timer ran");
            Assert.NotNull(failure, "the test it ran in fails");
            Assert.True(failure.Message.Contains("InvalidOperationException: from a timer"), "with the reason: " + failure.Message);
            Assert.Equal(0, shown, "no window was opened");
            Assert.Null(TestRunner.Run(delegate { }), "the next test starts clean");
        }
    }
}
