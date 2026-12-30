using System;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    internal static class AfkModeSettingsTests
    {
        private static readonly string ExistingWatcher = typeof(AfkModeSettingsTests).Assembly.Location;

        private static AutoLockManager Manager(FakeSettingsStore settings, FakeWatcherProcess watcher)
        {
            return new AutoLockManager(settings, new FakeAutostartRegistry(), watcher, ExistingWatcher,
                TestElevation.No);
        }

        [Test("AFK options default to standard and off")]
        private static void DefaultsAreStandardAndOff()
        {
            var settings = new AutoLockSettings();
            Assert.Equal(AfkMode.Standard, settings.AfkMode, "new settings are standard");
            Assert.False(settings.AfkSwitchSignal, "new settings do not signal AFKSwitch");

            AutoLockSettings empty = AutoLockSettings.Deserialize(string.Empty);
            Assert.Equal(AfkMode.Standard, empty.AfkMode, "an empty file is standard");
            Assert.False(empty.AfkSwitchSignal, "an empty file is off");
        }

        [Test("Protected mode and the AFKSwitch signal survive a round trip")]
        private static void RoundTrip()
        {
            AutoLockSettings on = AutoLockSettings.Deserialize(new AutoLockSettings
            {
                AfkMode = AfkMode.Protected,
                AfkSwitchSignal = true
            }.Serialize());
            Assert.Equal(AfkMode.Protected, on.AfkMode, "protected is kept");
            Assert.True(on.AfkSwitchSignal, "the signal is kept");

            AutoLockSettings off = AutoLockSettings.Deserialize(new AutoLockSettings().Serialize());
            Assert.Equal(AfkMode.Standard, off.AfkMode, "standard is kept");
            Assert.False(off.AfkSwitchSignal, "off is kept");
        }

        [Test("AFK option values are case-insensitive")]
        private static void CaseInsensitive()
        {
            AutoLockSettings s = AutoLockSettings.Deserialize("afk-mode=PrOtEcTeD\nafkswitch-signal=TRUE\n");
            Assert.Equal(AfkMode.Protected, s.AfkMode, "PrOtEcTeD reads as protected");
            Assert.True(s.AfkSwitchSignal, "TRUE reads as on");
        }

        [Test("Any other AFK option value falls back to standard and off")]
        private static void UnknownValuesFallBack()
        {
            AutoLockSettings s = AutoLockSettings.Deserialize(
                "afk-mode=strict\nafkswitch-signal=yes\n");
            Assert.Equal(AfkMode.Standard, s.AfkMode, "an unknown mode is standard");
            Assert.False(s.AfkSwitchSignal, "an unknown signal value is off");

            AutoLockSettings blank = AutoLockSettings.Deserialize("afk-mode=\nafkswitch-signal=\n");
            Assert.Equal(AfkMode.Standard, blank.AfkMode, "an empty mode is standard");
            Assert.False(blank.AfkSwitchSignal, "an empty signal value is off");
        }

        [Test("A version-2 file from 0.7.0 loads with both AFK options off and keeps its values")]
        private static void VersionTwoFileWithoutNewKeys()
        {
            AutoLockSettings s = AutoLockSettings.Deserialize(
                "# AFKLocker settings\nversion=2\nlock-mode=automatic\nhotkey-enabled=true\n"
                + "hotkey=6:76\ntray-icon-enabled=true\n");
            Assert.Equal(AfkMode.Standard, s.AfkMode, "no afk-mode key means standard");
            Assert.False(s.AfkSwitchSignal, "no signal key means off");
            Assert.Equal(LockMode.Automatic, s.Mode, "lock mode is kept");
            Assert.True(s.HotkeyEnabled, "hotkey flag is kept");
            Assert.True(s.TrayIconEnabled, "tray flag is kept");
            Assert.True(s.Hotkey.IsUsable, "the hotkey binding is kept");
        }

        [Test("Clone copies both AFK options")]
        private static void CloneCopiesBoth()
        {
            AutoLockSettings copy = new AutoLockSettings
            {
                AfkMode = AfkMode.Protected,
                AfkSwitchSignal = true
            }.Clone();
            Assert.Equal(AfkMode.Protected, copy.AfkMode, "mode copied");
            Assert.True(copy.AfkSwitchSignal, "signal copied");
        }

        [Test("Saving one AFK option leaves every other setting and the helper alone")]
        private static void SavingOneChangesNothingElse()
        {
            var store = new FakeSettingsStore();
            store.Save(new AutoLockSettings
            {
                Mode = LockMode.Automatic,
                TrayIconEnabled = true,
                AfkSwitchSignal = true
            });
            var watcher = new FakeWatcherProcess();
            AutoLockManager manager = Manager(store, watcher);

            Assert.True(manager.SetAfkMode(AfkMode.Protected).Success, "protected saved");
            AutoLockSettings s = store.Load();
            Assert.Equal(AfkMode.Protected, s.AfkMode, "mode changed");
            Assert.True(s.AfkSwitchSignal, "the signal was not touched");
            Assert.Equal(LockMode.Automatic, s.Mode, "lock mode was not touched");
            Assert.True(s.TrayIconEnabled, "tray was not touched");

            Assert.True(manager.SetAfkSwitchSignal(false).Success, "signal saved");
            s = store.Load();
            Assert.False(s.AfkSwitchSignal, "signal changed");
            Assert.Equal(AfkMode.Protected, s.AfkMode, "the mode was not touched");

            Assert.Equal(0, watcher.StartCount + watcher.StopCount, "the helper was never restarted");
        }

        [Test("The cover for remote use is off unless the file says exactly true, and saving it changes nothing else")]
        private static void RemoteGuardSetting()
        {
            Assert.False(new AutoLockSettings().RemoteGuard, "off by default");
            Assert.False(AutoLockSettings.Deserialize("afk-mode=protected\nremote-guard=yes\n").RemoteGuard, "anything else is off");
            Assert.True(AutoLockSettings.Deserialize("remote-guard=TRUE\n").RemoteGuard, "true is on");

            var store = new FakeSettingsStore();
            store.Save(new AutoLockSettings { AfkMode = AfkMode.Protected, AfkSwitchSignal = true });
            var watcher = new FakeWatcherProcess();
            Assert.True(Manager(store, watcher).SetRemoteGuard(true).Success, "saved");
            AutoLockSettings s = AutoLockSettings.Deserialize(store.Load().Clone().Serialize());
            Assert.True(s.RemoteGuard && s.AfkSwitchSignal && s.AfkMode == AfkMode.Protected, "only that changed");
            Assert.Equal(0, watcher.StartCount + watcher.StopCount, "the helper was never restarted");

            Assert.NotNull(AfkOptions.FromSettings(s).RemoteGuard, "used by protected AFK");
            s.AfkMode = AfkMode.Standard;
            Assert.Null(AfkOptions.FromSettings(s).RemoteGuard, "not by standard AFK");
        }

        [Test("An unreadable settings file is not overwritten by an AFK option change")]
        private static void UnreadableFileIsNotOverwritten()
        {
            var store = new FakeSettingsStore();
            store.FailLoadWith = "locked";
            AutoLockResult result = Manager(store, new FakeWatcherProcess()).SetAfkMode(AfkMode.Protected);

            Assert.False(result.Success, "the change is refused");
            Assert.Equal(AutoLockFailure.SettingsWriteFailed, result.Failure, "reported as a settings failure");
            Assert.Equal(0, store.SaveCount, "nothing was written");
        }

        [Test("A failed save of an AFK option is reported, not thrown")]
        private static void SaveFailureIsReported()
        {
            var store = new FakeSettingsStore();
            store.FailSaveWith = "disk full";
            AutoLockResult result = Manager(store, new FakeWatcherProcess()).SetAfkSwitchSignal(true);

            Assert.False(result.Success, "the change failed");
            Assert.Equal(AutoLockFailure.SettingsWriteFailed, result.Failure, "reported as a settings failure");
        }

        [Test("The elevated window changes no AFK option")]
        private static void ElevatedRefuses()
        {
            var store = new FakeSettingsStore();
            var manager = new AutoLockManager(store, new FakeAutostartRegistry(), new FakeWatcherProcess(),
                ExistingWatcher, delegate { return true; });

            AutoLockResult result = manager.SetAfkMode(AfkMode.Protected);
            Assert.Equal(AutoLockFailure.RequiresStandardUser, result.Failure, "refused when elevated");
            Assert.Equal(0, store.SaveCount, "nothing was written");
        }
    }
}
