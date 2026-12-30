using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using AFKLocker.Core;
using AFKLocker.Setup;

namespace AFKLocker.Tests
{
    /// <summary>
    /// A Setup window over fakes, for a stock laptop that sleeps on lid close
    /// and when idle. The form is never shown and every dialog is recorded.
    /// </summary>
    internal sealed class SetupWindowRig : IDisposable
    {
        public static readonly string ExistingWatcher = typeof(SetupWindowRig).Assembly.Location;

        public readonly FakeSettingsStore Settings = new FakeSettingsStore();
        public readonly FakeAutostartRegistry Autostart = new FakeAutostartRegistry();
        public readonly FakeWatcherProcess Watcher = new FakeWatcherProcess();
        public readonly FakePowerConfiguration Power = new FakePowerConfiguration();
        public readonly FakePowerInformation Info = new FakePowerInformation();
        public readonly InMemoryBackupStore Backups = new InMemoryBackupStore();
        public readonly List<string> Dialogs = new List<string>();
        public Rectangle Area = new Rectangle(0, 0, 1920, 1040);
        public TemporaryPowerMode Afk;
        public SetupForm Form;

        public SetupWindowRig()
        {
            SetupForm.DialogHook = delegate(string text, MessageBoxButtons buttons, MessageBoxIcon icon)
            {
                Dialogs.Add(text);
                return DialogResult.OK;
            };
            SetupForm.LightingDetectionHook = delegate
            {
                return new KeyboardLightingDetection(KeyboardLightingSupport.Unsupported, null, null);
            };
            SetupForm.LightingInstalledHook = delegate { return false; };
            SetupForm.WorkingAreaHook = delegate { return Area; };

            Power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Sleep);
            Power.Set(PowerSettings.SleepAc, 1800);
            Power.Set(PowerSettings.LidCloseDc, (uint)LidAction.Hibernate);
            Power.Set(PowerSettings.SleepDc, 900);
        }

        /// <summary>Starts from saved settings, with the helper they need running.</summary>
        public SetupWindowRig With(AutoLockSettings settings)
        {
            Settings.Save(settings);
            if (settings.RequiredFeatures != HelperFeatures.None)
            {
                Watcher.State = WatcherState.Ready;
                Autostart.Preset(AutostartCommand.For(ExistingWatcher));
            }
            return this;
        }

        public AutoLockManager Manager()
        {
            return new AutoLockManager(Settings, Autostart, Watcher, ExistingWatcher, TestElevation.No);
        }

        public SetupForm Open()
        {
            if (Form != null) Form.Dispose();
            Form = new SetupForm(Power, Info, Backups, Manager(), false, Afk);
            // What showing it would do, without showing it: scrolling needs created controls.
            typeof(Control).GetMethod("CreateControl", BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { typeof(bool) }, null).Invoke(Form, new object[] { true });
            Assert.True(Form.Created, "created");
            Assert.False(Form.Visible, "the form is never shown");
            return Form;
        }

        /// <summary>A second session on the same fake machine, as another AFKLocker process would hold it.</summary>
        public TemporaryPowerMode StartAfk()
        {
            string path = Path.Combine(Path.GetTempPath(), "afklocker-setup-window-" + Guid.NewGuid().ToString("N") + ".txt");
            Afk = new TemporaryPowerMode(Power, new NoExecutionState(), path);
            var session = new TemporaryPowerMode(Power, new NoExecutionState(), path);
            session.Enter();
            return session;
        }

        public T Get<T>(string name)
        {
            FieldInfo field = typeof(SetupForm).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field, "field " + name);
            return (T)field.GetValue(Form);
        }

        public CheckBox Battery { get { return Get<CheckBox>("_batteryCheck"); } }
        public CheckBox Tray { get { return Get<CheckBox>("_trayCheck"); } }
        public CheckBox HotkeyOn { get { return Get<CheckBox>("_hotkeyCheck"); } }
        public HotkeyBox Hotkey { get { return Get<HotkeyBox>("_hotkeyBox"); } }
        public Button Apply { get { return Get<Button>("_applyButton"); } }
        public Label Summary { get { return Get<Label>("_summaryLabel"); } }
        public Label HelperLine { get { return Get<Label>("_watcherStatus"); } }
        public RadioButton Manual { get { return Get<RadioButton>("_manualRadio"); } }
        public RadioButton Automatic { get { return Get<RadioButton>("_automaticRadio"); } }

        /// <summary>PerformClick does nothing on a form that was never shown.</summary>
        public void Click(string button)
        {
            var target = Get<Button>(button);
            Assert.True(target.Enabled, button + " can be pressed");
            Invoke(target, "OnClick", EventArgs.Empty);
        }

        public static object Invoke(Control control, string method, object argument)
        {
            MethodInfo found = control.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance,
                null, new[] { argument.GetType() }, null);
            Assert.NotNull(found, "method " + method);
            return found.Invoke(control, new[] { argument });
        }

        public static KeyEventArgs Press(HotkeyBox box, Keys keys)
        {
            var e = new KeyEventArgs(keys);
            Invoke(box, "OnKeyDown", e);
            return e;
        }

        public void Dispose()
        {
            if (Form != null) Form.Dispose();
            SetupForm.DialogHook = null;
            SetupForm.LightingDetectionHook = null;
            SetupForm.LightingInstalledHook = null;
            SetupForm.WorkingAreaHook = null;
        }

        private sealed class NoExecutionState : IExecutionStateController
        {
            public void PreventSystemSleep() { }
            public void RestoreDefault() { }
        }
    }
}
