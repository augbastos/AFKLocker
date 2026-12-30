using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    /// <summary>
    /// Setup on screens of different sizes. The usable screen area is passed
    /// in, so nothing here depends on the monitor the tests run on.
    /// </summary>
    internal static class SetupLayoutTests
    {
        private static readonly Rectangle FullHd = new Rectangle(0, 0, 1920, 1040);
        private static readonly Rectangle Small = new Rectangle(0, 0, 1366, 728);

        private static void AssertButtonsReachable(SetupWindowRig rig, string when)
        {
            Assert.True(rig.Form.Top >= rig.Area.Top && rig.Form.Bottom <= rig.Area.Bottom,
                when + ": the window lies on the screen, " + rig.Form.Bounds);

            rig.Form.AutoScrollPosition = new Point(0, 10000);
            foreach (string name in new[] { "_applyButton", "_restoreButton", "_diagnosticsButton", "_closeButton" })
            {
                var button = rig.Get<Button>(name);
                if (!UiPump.OwnVisible(button)) continue;
                Assert.True(rig.Form.ClientRectangle.Contains(button.Bounds),
                    when + ": " + name + " " + button.Bounds + " can be reached in " + rig.Form.ClientRectangle);
            }
        }

        [Test("the buttons can be reached on 1080p and 768p screens, also after switching to Automatic")]
        private static void WindowFitsTheScreen()
        {
            foreach (Rectangle area in new[] { FullHd, Small })
            {
                foreach (bool modernStandby in new[] { false, true })
                {
                    using (var rig = new SetupWindowRig { Area = area })
                    {
                        rig.Info.Capabilities.ModernStandby = modernStandby;
                        rig.Open();
                        string where = area.Width + (modernStandby ? " with Modern Standby" : "");
                        rig.Form.Top = area.Top + (area.Height - rig.Form.Height) / 2;
                        AssertButtonsReachable(rig, where + ", Manual");
                        int width = rig.Form.Width;

                        rig.Automatic.Checked = true;
                        Assert.Equal(LockMode.Automatic, rig.Settings.Load().Mode, "switched");
                        AssertButtonsReachable(rig, where + ", Automatic");

                        rig.Click("_applyButton");
                        AssertButtonsReachable(rig, where + ", applied");
                        Assert.Equal(width, rig.Form.Width, where + ": the width never changes");
                        if (area == FullHd)
                        {
                            // Windows caps a window at the size of the real screen, so its own height cannot tell.
                            rig.Form.AutoScrollPosition = Point.Empty;
                            int needed = rig.Form.Height - rig.Form.ClientSize.Height + rig.Apply.Bottom;
                            Assert.True(needed <= area.Height, where + ": no scrolling needed, " + needed);
                        }
                    }
                }
            }
        }

        [Test("Manual and Automatic rendered to PNG files")]
        private static void RenderBothModes()
        {
            using (var rig = new SetupWindowRig())
            {
                rig.Info.Capabilities.ModernStandby = true;
                rig.Open();
                UiPump.RenderHidden(rig.Form, Path.Combine(SetupFormTests.ArtifactDirectory, "setup-manual.png"));
                rig.Automatic.Checked = true;
                rig.Battery.Checked = true;
                rig.Click("_applyButton");
                UiPump.RenderHidden(rig.Form, Path.Combine(SetupFormTests.ArtifactDirectory, "setup-automatic.png"));
            }
        }

        [Test("a change made while scrolled keeps the layout together and the scroll position")]
        private static void ScrolledRefreshKeepsTheLayout()
        {
            using (var rig = new SetupWindowRig { Area = Small }.With(new AutoLockSettings { Mode = LockMode.Automatic }))
            {
                rig.Open();
                Label header = rig.Get<Label>("_lockHeader");
                Control title = rig.Form.Controls[0];
                int gap = header.Top - title.Top;

                rig.Form.AutoScrollPosition = new Point(0, 150);
                Assert.Equal(-150, rig.Form.AutoScrollPosition.Y, "scrolled");
                rig.Tray.Checked = true;

                Assert.Equal(gap, header.Top - title.Top, "no gap opens under the title");
                Assert.Equal(-150, rig.Form.AutoScrollPosition.Y, "still where the user was");
            }
        }

        [Test("Tab goes through Setup in reading order, and Enter on an option does not close it")]
        private static void KeyboardOrder()
        {
            using (var rig = new SetupWindowRig().With(new AutoLockSettings { Mode = LockMode.Automatic }))
            {
                rig.Open();
                string[] expected =
                {
                    "_manualRadio", "_automaticRadio", "_hotkeyCheck", "_hotkeyBox", "_hotkeyClear", "_trayCheck",
                    "_lightingCheck", "_protectedCheck", "_signalCheck", "_batteryCheck",
                    "_applyButton", "_restoreButton", "_diagnosticsButton", "_closeButton"
                };
                string actual = string.Join(" ", expected.OrderBy(n => rig.Get<Control>(n).TabIndex).ToArray());
                Assert.Equal(string.Join(" ", expected), actual, "reading order");
                Assert.Null(rig.Form.AcceptButton, "Enter closes nothing by itself");
                Assert.True(ReferenceEquals(rig.Get<Button>("_closeButton"), rig.Form.CancelButton), "Esc still closes");
            }
        }
    }
}
