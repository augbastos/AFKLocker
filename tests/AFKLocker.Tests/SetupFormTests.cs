using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using AFKLocker.Core;
using AFKLocker.Setup;

namespace AFKLocker.Tests
{
    /// <summary>
    /// Setup built with fakes. The form is never shown: only its handle is
    /// created, and it is rendered to a bitmap. Every dialog is intercepted,
    /// the keyboard lighting probe is replaced, and the watcher, autostart
    /// registry, settings file and power plan are all fakes.
    /// </summary>
    internal static class SetupFormTests
    {
        internal static string ArtifactDirectory
        {
            get
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test-artifacts");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        private static readonly string ExistingWatcher = typeof(SetupFormTests).Assembly.Location;

        private sealed class Rig : IDisposable
        {
            public readonly FakeSettingsStore Settings = new FakeSettingsStore();
            public readonly FakeAutostartRegistry Autostart = new FakeAutostartRegistry();
            public readonly FakeWatcherProcess Watcher = new FakeWatcherProcess();
            public readonly FakePowerConfiguration Power = new FakePowerConfiguration();
            public readonly FakePowerInformation Info = new FakePowerInformation();
            public readonly InMemoryBackupStore Backups = new InMemoryBackupStore();
            public readonly List<string> Dialogs = new List<string>();
            public SetupForm Form;
            public TemporaryPowerMode Afk;

            public Rig()
            {
                // Nothing may reach a screen, and nothing may probe real hardware.
                SetupForm.DialogHook = delegate(string text, MessageBoxButtons buttons, MessageBoxIcon icon)
                {
                    Dialogs.Add(text);
                    return DialogResult.Cancel;
                };
                SetupForm.LightingDetectionHook = delegate
                {
                    return new KeyboardLightingDetection(KeyboardLightingSupport.Unsupported, null, null);
                };
                SetupForm.LightingInstalledHook = delegate { return false; };
            }

            public AutoLockManager Manager(bool elevated)
            {
                return new AutoLockManager(Settings, Autostart, Watcher, ExistingWatcher,
                    delegate { return elevated; });
            }

            public SetupForm Open(bool elevated)
            {
                if (Form != null) Form.Dispose();
                Form = new SetupForm(Power, Info, Backups, Manager(elevated), false, Afk);
                IntPtr handle = Form.Handle; // builds the controls, shows nothing
                Assert.True(handle != IntPtr.Zero, "handle created");
                Assert.False(Form.Visible, "the form is never shown");
                return Form;
            }

            public void Dispose()
            {
                if (Form != null) Form.Dispose();
                SetupForm.DialogHook = null;
                SetupForm.LightingDetectionHook = null;
                SetupForm.LightingInstalledHook = null;
            }
        }

        private static T Field<T>(object owner, string name)
        {
            FieldInfo field = typeof(SetupForm).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field, "field " + name);
            return (T)field.GetValue(owner);
        }

        private static readonly MethodInfo GetState =
            typeof(Control).GetMethod("GetState", BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { typeof(int) }, null);

        /// <summary>The control's own visible flag. Control.Visible is false for every child of a form that was never shown.</summary>
        private static bool OwnVisible(Control control)
        {
            const int StateVisible = 0x2;
            return GetState == null || (bool)GetState.Invoke(control, new object[] { StateVisible });
        }

        private static void Render(Form form, string name)
        {
            UiPump.RenderHidden(form, Path.Combine(ArtifactDirectory, name));
        }

        private static CheckBox Protected(SetupForm form) { return Field<CheckBox>(form, "_protectedCheck"); }
        private static CheckBox Signal(SetupForm form) { return Field<CheckBox>(form, "_signalCheck"); }
        private static CheckBox Guard(SetupForm form) { return Field<CheckBox>(form, "_guardCheck"); }

        private static void AssertNoSideEffects(Rig rig, string when)
        {
            Assert.Equal(0, rig.Watcher.StartCount, "the helper is never started " + when);
            Assert.Equal(0, rig.Watcher.StopCount, "the helper is never stopped " + when);
            Assert.Equal(0, rig.Autostart.RegisterCount, "autostart is never registered " + when);
            Assert.Equal(0, rig.Autostart.UnregisterCount, "autostart is never removed " + when);
            Assert.False(rig.Autostart.IsRegistered, "no sign-in entry exists " + when);
            Assert.Equal(0, rig.Dialogs.Count, "no dialog was raised " + when + ": " + string.Join(" | ", rig.Dialogs.ToArray()));
        }

        [Test("Setup defaults: standard AFK, signal off, both boxes enabled, rendered to a PNG")]
        private static void DefaultsAndRender()
        {
            using (var rig = new Rig())
            {
                SetupForm form = rig.Open(false);
                Assert.False(Protected(form).Checked, "protected AFK is off by default");
                Assert.False(Signal(form).Checked, "the AFKSwitch signal is off by default");
                Assert.True(Protected(form).Enabled, "protected box usable");
                Assert.True(Signal(form).Enabled, "signal box usable");
                Render(form, "setup-defaults.png");
                AssertNoSideEffects(rig, "on open");
            }
        }

        [Test("toggling the two AFK boxes saves through the manager and never touches the helper or autostart")]
        private static void TogglesSaveOnly()
        {
            using (var rig = new Rig())
            {
                SetupForm form = rig.Open(false);
                int savesBefore = rig.Settings.SaveCount;

                Protected(form).Checked = true;
                AutoLockSettings afterProtected = rig.Settings.Load();
                Assert.Equal(AfkMode.Protected, afterProtected.AfkMode, "afk-mode saved");
                Assert.False(afterProtected.AfkSwitchSignal, "the other option is untouched");
                Assert.True(rig.Settings.SaveCount > savesBefore, "saved through the store");

                Signal(form).Checked = true;
                AutoLockSettings afterSignal = rig.Settings.Load();
                Assert.True(afterSignal.AfkSwitchSignal, "afkswitch-signal saved");
                Assert.Equal(AfkMode.Protected, afterSignal.AfkMode, "mode kept");

                Protected(form).Checked = false;
                Assert.Equal(AfkMode.Standard, rig.Settings.Load().AfkMode, "mode back to standard");
                Signal(form).Checked = false;
                Assert.False(rig.Settings.Load().AfkSwitchSignal, "signal off again");

                AssertNoSideEffects(rig, "after four toggles");
            }
        }

        [Test("the cover for remote use can only be switched on together with protected AFK, and is remembered")]
        private static void GuardNeedsProtectedAfk()
        {
            using (var rig = new Rig())
            {
                SetupForm form = rig.Open(false);
                Assert.False(Guard(form).Checked || Guard(form).Enabled, "off, and unavailable in standard AFK");
                Protected(form).Checked = true;
                Assert.True(Guard(form).Enabled, "available in protected AFK");
                Guard(form).Checked = true;
                Assert.True(rig.Settings.Load().RemoteGuard, "saved");
                Assert.True(Guard(rig.Open(false)).Checked, "still on when Setup is opened again");
                Render(rig.Form, "setup-remote-guard.png");
                AssertNoSideEffects(rig, "after the cover option");
                Assert.False(Guard(rig.Open(true)).Enabled, "disabled while elevated");
            }
        }

        [Test("a reopened Setup shows the saved protected AFK and signal values, rendered to a PNG")]
        private static void ReopenShowsSavedValues()
        {
            using (var rig = new Rig())
            {
                SetupForm first = rig.Open(false);
                Protected(first).Checked = true;
                Signal(first).Checked = true;

                SetupForm second = rig.Open(false);
                Assert.True(Protected(second).Checked, "protected AFK is still on");
                Assert.True(Signal(second).Checked, "the signal is still on");
                Render(second, "setup-protected-signal.png");
                AssertNoSideEffects(rig, "after reopening");
            }
        }

        private sealed class NoExecutionState : IExecutionStateController
        {
            public void PreventSystemSleep() { }
            public void RestoreDefault() { }
        }

        [Test("while an AFK session holds the lid, Setup does not call the PC configured")]
        private static void OpenAfkSessionIsNotConfiguration()
        {
            string path = Path.Combine(Path.GetTempPath(), "afklocker-setup-test-" + Guid.NewGuid().ToString("N") + ".txt");
            using (var rig = new Rig())
            {
                rig.Settings.Save(new AutoLockSettings { Mode = LockMode.Automatic });
                rig.Power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Sleep);
                rig.Afk = new TemporaryPowerMode(rig.Power, new NoExecutionState(), path);
                using (var session = new TemporaryPowerMode(rig.Power, new NoExecutionState(), path))
                {
                    session.Enter();
                    SetupForm form = rig.Open(false);
                    Assert.False(Field<Button>(form, "_applyButton").Enabled, "nothing to apply now");
                    Assert.True(Field<Label>(form, "_summaryLabel").Text.Contains("AFK is active"), "says why");
                    Assert.Equal((uint)LidAction.DoNothing, rig.Power.Get(PowerSettings.LidCloseAc), "the session keeps its lid");
                }
                Assert.True(Field<Button>(rig.Open(false), "_applyButton").Enabled, "the lid change is offered afterwards");
            }
        }

        [Test("in the elevated window both AFK boxes are disabled, rendered to a PNG")]
        private static void ElevatedDisablesBoth()
        {
            using (var rig = new Rig())
            {
                rig.Settings.Save(new AutoLockSettings { AfkMode = AfkMode.Protected, AfkSwitchSignal = true });
                SetupForm form = rig.Open(true);
                Assert.False(Protected(form).Enabled, "protected box disabled while elevated");
                Assert.False(Signal(form).Enabled, "signal box disabled while elevated");
                Assert.True(Protected(form).Checked, "the saved value is still shown");
                Assert.True(Signal(form).Checked, "the saved value is still shown");
                Render(form, "setup-elevated.png");

                Assert.Equal(1, rig.Settings.SaveCount, "only the seed save; opening elevated writes nothing");
                Assert.Equal(0, rig.Watcher.StartCount, "no helper started");
                Assert.Equal(0, rig.Watcher.StopCount, "no helper stopped");
                Assert.Equal(0, rig.Autostart.RegisterCount, "no autostart touched");
                Assert.Equal(0, rig.Dialogs.Count, "no dialog");
            }
        }

        [Test("the AFK boxes and notes lie inside the client area and overlap no other visible control")]
        private static void AfkControlsAreLaidOutCleanly()
        {
            foreach (bool elevated in new[] { false, true })
            {
                using (var rig = new Rig())
                {
                    SetupForm form = rig.Open(elevated);
                    var subjects = new Dictionary<string, Control>
                    {
                        { "protected box", Protected(form) },
                        { "protected note", Field<Label>(form, "_protectedNote") },
                        { "guard box", Guard(form) },
                        { "guard note", Field<Label>(form, "_guardNote") },
                        { "signal box", Signal(form) },
                        { "signal note", Field<Label>(form, "_signalNote") }
                    };

                    Rectangle client = form.ClientRectangle;
                    foreach (KeyValuePair<string, Control> pair in subjects)
                    {
                        Rectangle bounds = pair.Value.Bounds;
                        Assert.True(bounds.Width > 0 && bounds.Height > 0, pair.Key + " has a size");
                        Assert.True(client.Contains(bounds),
                            pair.Key + " " + bounds + " lies inside the client area " + client);

                        foreach (Control other in form.Controls)
                        {
                            if (ReferenceEquals(other, pair.Value) || !OwnVisible(other)) continue;
                            Assert.False(bounds.IntersectsWith(other.Bounds),
                                pair.Key + " " + bounds + " overlaps " + other.GetType().Name + " '" + other.Text
                                + "' " + other.Bounds + (elevated ? " (elevated)" : ""));
                        }
                    }
                }
            }
        }

        [Test("no code path can show a real message box under test: the hook catches every dialog")]
        private static void DialogsAreIntercepted()
        {
            using (var rig = new Rig())
            {
                // A failing save makes the form report it. It must land in the hook, not on screen.
                SetupForm form = rig.Open(false);
                rig.Settings.FailSaveWith = "simulated disk failure";
                Protected(form).Checked = true;
                Assert.True(rig.Dialogs.Count >= 1, "the failure was reported through the hook");
                Assert.Equal(0, rig.Watcher.StartCount, "still no helper");
            }
        }
    }
}
