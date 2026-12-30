using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using AFKLocker.Core;
using AFKLocker.Core.Diagnostics;
using AFKLocker.Setup;

namespace AFKLocker.Tests
{
    /// <summary>The self-test on setups that are healthy, and on a dead helper.</summary>
    internal static class SelfTestVerdictTests
    {
        private static readonly string ExistingFile = typeof(SelfTestVerdictTests).Assembly.Location;

        internal static DiagnosticReport Run(AutoLockSettings settings, FakeWatcherProcess watcher,
            bool configured, bool lifecycle)
        {
            var power = new FakePowerConfiguration();
            power.Set(PowerSettings.LidCloseAc, (uint)(configured ? LidAction.DoNothing : LidAction.Sleep));
            power.Set(PowerSettings.LidCloseDc, (uint)LidAction.Sleep);
            power.Set(PowerSettings.SleepAc, configured ? 0u : 1800u);
            power.Set(PowerSettings.SleepDc, 1800);
            power.MissingSettings.Add(PowerSettings.HibernateAc.Key);
            power.MissingSettings.Add(PowerSettings.HibernateDc.Key);

            var store = new FakeSettingsStore();
            store.Save(settings);
            var autostart = new FakeAutostartRegistry();
            if (settings.RequiredFeatures != HelperFeatures.None) autostart.Preset("\"" + ExistingFile + "\"");

            return new SelfTest(power, new FakePowerInformation(), new InMemoryBackupStore(), store,
                autostart, watcher, FakeEnvironmentProbe.Typical(), TestRedactor.Create(), ExistingFile)
                .Run(new SelfTestOptions { TestWatcherLifecycle = lifecycle });
        }

        private static DiagnosticCheck Check(DiagnosticReport report, string id)
        {
            return report.Checks.Single(c => c.Id == id);
        }

        [Test("On the default Manual setup the lifecycle test does not apply, and nothing is started")]
        private static void LifecycleNotApplicableWithoutFeatures()
        {
            var watcher = new FakeWatcherProcess
            {
                StartResult = WatcherStartResult.Failed(WatcherStartFailure.NothingToDo,
                    "The helper had nothing to do")
            };

            DiagnosticReport report = Run(new AutoLockSettings(), watcher, true, true);

            Assert.Equal(CheckOutcome.NotApplicable, Check(report, "watcher.lifecycle").Outcome, "not applicable");
            Assert.Equal(0, watcher.StartCount, "no helper is started");
            Assert.Equal(OverallResult.Passed, report.Overall, "a healthy default setup passes");
        }

        [Test("Manual mode does not fail for a power plan it never needs")]
        private static void ReadinessIsInformationInManual()
        {
            DiagnosticReport report = Run(new AutoLockSettings(), new FakeWatcherProcess(), false, false);

            Assert.Equal(CheckOutcome.Info, Check(report, "power.readiness").Outcome, "information only");
            Assert.Equal(0, report.Errors.Count, "no errors");
        }

        [Test("Automatic mode still fails for a power plan that would suspend the machine")]
        private static void ReadinessStillFailsInAutomatic()
        {
            DiagnosticReport report = Run(new AutoLockSettings { Mode = LockMode.Automatic },
                new FakeWatcherProcess { State = WatcherState.Ready }, false, false);

            Assert.Equal(CheckOutcome.Fail, Check(report, "power.readiness").Outcome, "failed");
        }

        [Test("A healthy tray-only helper passes and is described by what it does")]
        private static void TrayOnlyHelperPasses()
        {
            DiagnosticReport report = Run(new AutoLockSettings { TrayIconEnabled = true },
                new FakeWatcherProcess { State = WatcherState.Ready }, true, true);

            DiagnosticCheck state = Check(report, "afk.watcherState");
            Assert.Equal(CheckOutcome.Pass, state.Outcome, "healthy");
            Assert.True(state.Detail.Contains("the tray icon"), "names the feature: " + state.Detail);
            Assert.False(state.Detail.Contains("lid"), "claims nothing about the lid: " + state.Detail);
            Assert.False(Check(report, "watcher.alreadyRunning").Detail.Contains("lid"), "nor here");
        }

        [Test("A dead tray-only helper fails")]
        private static void DeadTrayHelperFails()
        {
            DiagnosticReport report = Run(new AutoLockSettings { TrayIconEnabled = true },
                new FakeWatcherProcess(), true, false);

            Assert.Equal(CheckOutcome.Fail, Check(report, "afk.watcherState").Outcome, "failed");
        }

        [Test("A helper still running when nothing needs it is a warning")]
        private static void LeftoverHelperWarns()
        {
            DiagnosticReport report = Run(new AutoLockSettings(),
                new FakeWatcherProcess { State = WatcherState.Ready }, true, false);

            Assert.Equal(CheckOutcome.Warning, Check(report, "afk.watcherState").Outcome, "warned");
        }
    }

    /// <summary>Windows reports the lid's position on registration; only changes are events.</summary>
    internal static class LidBaselineTests
    {
        [Test("The position reported on registration is not an 'opened' event")]
        private static void InitialReportIsNotAnEvent()
        {
            var provider = new FakeLidEventProvider();
            var test = new LidDetectionTest(provider);
            int progress = 0;
            test.Progress += delegate { progress++; };
            test.Start();

            provider.Emit(LidState.Opened);
            provider.Emit(LidState.Opened);

            Assert.False(test.SawOpen, "nothing was opened");
            Assert.Equal(0, progress, "nothing to show");
            Assert.Equal(CheckOutcome.Fail, test.Outcome, "the test saw nothing");
            Assert.True(test.Detail.StartsWith("No lid events arrived", StringComparison.Ordinal), test.Detail);
            Assert.False(test.Detail.Contains("ACPI Lid"), "a lid that reports its position is not disabled");
        }

        [Test("Closing once after the initial position is a close only")]
        private static void OneCloseIsNotBoth()
        {
            var provider = new FakeLidEventProvider();
            var test = new LidDetectionTest(provider);
            test.Start();

            provider.Emit(LidState.Opened);
            provider.Emit(LidState.Closed);

            Assert.True(test.SawClose, "the close");
            Assert.False(test.SawOpen, "no open yet");
            Assert.Equal(CheckOutcome.Warning, test.Outcome, "half the answer");
        }
    }

    /// <summary>The Diagnostics windows, never shown and driven without any dialog.</summary>
    internal static class DiagnosticsWindowTests
    {
        private static T Field<T>(object owner, string name)
        {
            FieldInfo field = owner.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field, "field " + name);
            return (T)field.GetValue(owner);
        }

        private static void Call(object owner, string name, params object[] args)
        {
            MethodInfo method = owner.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(method, "method " + name);
            method.Invoke(owner, args);
        }

        private static DiagnosticsForm Open()
        {
            var form = new DiagnosticsForm(
                delegate
                {
                    return SelfTestVerdictTests.Run(new AutoLockSettings(), new FakeWatcherProcess(), true, false);
                },
                delegate { return new LidDetectionTest(new FakeLidEventProvider()); });
            Assert.True(form.Handle != IntPtr.Zero, "handle created");
            return form;
        }

        private static LidDetectionTest PassedLidTest()
        {
            var provider = new FakeLidEventProvider();
            var test = new LidDetectionTest(provider);
            test.Start();
            provider.Emit(LidState.Opened);
            provider.Emit(LidState.Closed);
            provider.Emit(LidState.Opened);
            test.Stop();
            return test;
        }

        private static void AssertOnePassedLidEntry(DiagnosticsForm form)
        {
            var report = Field<DiagnosticReport>(form, "_report");
            DiagnosticCheck[] lid = report.Checks.Where(c => c.Id == "lid.detection").ToArray();
            Assert.Equal(1, lid.Length, "one entry for the lid test");
            Assert.Equal(CheckOutcome.Pass, lid[0].Outcome, "the result of the test that was run");
            Assert.Equal((object)"Pass", report.Facts.Single(f => f.Key == "lidTest.result").Value, "fact");
            Assert.False(Field<TextBox>(form, "_output").Text.Contains("Run \"Test lid detection\""),
                "the screen does not still ask for the test");
        }

        [Test("A lid test run before the self-test is in the report")]
        private static void LidTestThenSelfTest()
        {
            using (DiagnosticsForm form = Open())
            {
                Call(form, "AppendLidResult", PassedLidTest());
                Call(form, "OnRun", null, EventArgs.Empty);
                AssertOnePassedLidEntry(form);

                Call(form, "OnRun", null, EventArgs.Empty);
                AssertOnePassedLidEntry(form);
            }
        }

        [Test("A lid test run after the self-test replaces NOT TESTED")]
        private static void SelfTestThenLidTest()
        {
            using (DiagnosticsForm form = Open())
            {
                Call(form, "OnRun", null, EventArgs.Empty);
                Call(form, "AppendLidResult", PassedLidTest());
                AssertOnePassedLidEntry(form);
            }
        }

        [Test("A repeated lid test leaves no stale warning behind")]
        private static void LaterLidTestReplacesEarlierMessages()
        {
            using (DiagnosticsForm form = Open())
            {
                Call(form, "OnRun", null, EventArgs.Empty);

                var test = new LidDetectionTest(new FakeLidEventProvider());
                test.Start();
                Call(form, "AppendLidResult", test);
                var report = Field<DiagnosticReport>(form, "_report");
                Assert.Equal(1, report.Errors.Count, "a failed lid test is listed");

                Call(form, "AppendLidResult", PassedLidTest());
                Assert.Equal(0, report.Errors.Count, "and unlisted once a later one passes");
                Assert.Equal(OverallResult.Passed, report.Overall, "overall follows");
            }
        }

        [Test("The lid test texts say that Automatic mode locks, and promise no unlocked session")]
        private static void LidTestTextsAreHonest()
        {
            FieldInfo prompt = typeof(DiagnosticsForm).GetField("LidTestPrompt",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(prompt, "field LidTestPrompt");

            using (var progress = new LidTestProgressForm(new LidDetectionTest(new FakeLidEventProvider())))
            {
                Assert.True(progress.Handle != IntPtr.Zero, "handle created");
                string labels = string.Join(" ", progress.Controls.OfType<Label>().Select(l => l.Text).ToArray());

                foreach (string text in new[] { (string)prompt.GetRawConstantValue(), labels })
                {
                    Assert.True(text.Contains("Automatic mode"), "names the mode that locks: " + text);
                    Assert.True(text.Contains("will lock"), "says it locks: " + text);
                    Assert.False(text.ToLowerInvariant().Contains("not be locked"), "promises nothing: " + text);
                }

                Field<Label>(progress, "_events").Text = "lid closed : waiting...\r\nlid opened : waiting...";
                Label events = Field<Label>(progress, "_events");
                foreach (Label label in progress.Controls.OfType<Label>().Where(l => l.Top < events.Top && l != events))
                    Assert.True(label.Top + label.PreferredHeight <= events.Top,
                        "the text does not run into the results: " + label.Text);
                UiPump.RenderHidden(progress, Path.Combine(SetupFormTests.ArtifactDirectory, "lid-test.png"));
            }
        }

        [Test("At its smallest size no button covers another and the intro is not cut off")]
        private static void MinimumSizeFitsTheButtons()
        {
            using (DiagnosticsForm form = Open())
            {
                form.Size = new Size(1, 1);
                form.PerformLayout();
                UiPump.RenderHidden(form, Path.Combine(SetupFormTests.ArtifactDirectory, "diagnostics-min.png"));

                Button report = Field<Button>(form, "_reportButton");
                Button close = Field<Button>(form, "_closeButton");
                Assert.True(report.Right < close.Left,
                    "Report a problem ends at " + report.Right + ", Close starts at " + close.Left);

                Label intro = form.Controls.OfType<Label>().Single();
                Assert.True(intro.Left + intro.PreferredSize.Width <= form.ClientSize.Width,
                    "intro needs " + intro.PreferredSize.Width + " of " + form.ClientSize.Width);
                Assert.True(intro.Bottom <= Field<CheckBox>(form, "_testWatcher").Top,
                    "the intro does not run into the first checkbox");
            }
        }
    }
}
