using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace AFKLocker.Tests
{
    /// <summary>Pumps the calling thread's message queue for a bounded time.</summary>
    internal static class UiPump
    {
        /// <summary>Runs messages until the condition holds or the time is up. Returns the condition.</summary>
        public static bool Until(Func<bool> condition, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                Application.DoEvents();
                if (condition()) return true;
                if (watch.ElapsedMilliseconds >= timeoutMs) return false;
                Thread.Sleep(5);
            }
        }

        /// <summary>Drains what is already queued, then waits a little for stragglers.</summary>
        public static void Settle(int quietMs)
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < quietMs)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }
        }

        private static readonly System.Reflection.MethodInfo GetState =
            typeof(Control).GetMethod("GetState", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                null, new[] { typeof(int) }, null);

        /// <summary>The control's own visible flag; Control.Visible is false for every child of a form never shown.</summary>
        public static bool OwnVisible(Control control)
        {
            const int StateVisible = 0x2;
            return GetState == null || (bool)GetState.Invoke(control, new object[] { StateVisible });
        }

        /// <summary>
        /// Renders a form that was never shown. WM_PRINT on a hidden form paints
        /// no children, so each control is drawn on its own and composed.
        /// </summary>
        public static void RenderHidden(Form form, string path)
        {
            using (var bitmap = new Bitmap(form.ClientSize.Width, form.ClientSize.Height))
            {
                using (Graphics g = Graphics.FromImage(bitmap)) g.Clear(form.BackColor);
                DrawChildren(form, bitmap, Point.Empty);
                bitmap.Save(path, ImageFormat.Png);
            }
        }

        private static void DrawChildren(Control parent, Bitmap target, Point origin)
        {
            foreach (Control child in parent.Controls)
            {
                if (!OwnVisible(child) || child.Width <= 0 || child.Height <= 0) continue;
                Point at = new Point(origin.X + child.Left, origin.Y + child.Top);
                using (var part = new Bitmap(child.Width, child.Height))
                {
                    child.DrawToBitmap(part, new Rectangle(0, 0, child.Width, child.Height));
                    using (Graphics g = Graphics.FromImage(target)) g.DrawImageUnscaled(part, at);
                }
                // Containers print their own children when they can; the ones that cannot are drawn here.
                if (child.Controls.Count > 0 && child is Panel == false && child is FlowLayoutPanel == false)
                    continue;
                if (child is FlowLayoutPanel || child is Panel) DrawChildren(child, target, at);
            }
        }
    }
}
