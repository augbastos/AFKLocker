using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using AFKLocker.Core;
using AFKLocker.Setup;

namespace AFKLocker.Tests
{
    /// <summary>
    /// What Setup does when a person uses it: the battery box, the hotkey box,
    /// changes made during an open AFK session, and what it says afterwards.
    /// </summary>
    internal static class SetupWindowTests
    {
        private static AutoLockSettings AutomaticMode()
        {
            return new AutoLockSettings { Mode = LockMode.Automatic };
        }

        private static AutoLockSettings WithHotkey(LockMode mode)
        {
            return new AutoLockSettings
            {
                Mode = mode,
                HotkeyEnabled = true,
                Hotkey = new HotkeyBinding(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x4C)
            };
        }

        // ---------------------------------------------------------- battery ---

        [Test("the battery box shows what is applied, and unticking it puts only the battery settings back")]
        private static void BatteryBoxFollowsTheMachine()
        {
            using (var rig = new SetupWindowRig().With(AutomaticMode()))
            {
                rig.Open();
                Assert.False(rig.Battery.Checked, "off on a stock laptop");
                rig.Battery.Checked = true;
                rig.Click("_applyButton");
                Assert.Equal(0u, rig.Power.Get(PowerSettings.LidCloseDc), "applied on battery");

                rig.Open();
                Assert.True(rig.Battery.Checked, "still ticked after reopening");
                Assert.False(rig.Apply.Enabled, "nothing to change");

                rig.Battery.Checked = false;
                Assert.True(rig.Apply.Enabled, "unticking is a change");
                rig.Click("_applyButton");
                Assert.Equal((uint)LidAction.Hibernate, rig.Power.Get(PowerSettings.LidCloseDc), "battery lid back");
                Assert.Equal(900u, rig.Power.Get(PowerSettings.SleepDc), "battery sleep back");
                Assert.Equal(0u, rig.Power.Get(PowerSettings.LidCloseAc), "plugged-in lid kept");
                Assert.Equal(0u, rig.Power.Get(PowerSettings.SleepAc), "plugged-in sleep kept");

                rig.Open();
                Assert.False(rig.Battery.Checked, "unticked after reopening");
                Assert.False(rig.Apply.Enabled, "and nothing left to change");

                rig.Click("_restoreButton");
                Assert.Equal((uint)LidAction.Sleep, rig.Power.Get(PowerSettings.LidCloseAc), "the rest is still saved");
            }
        }

        [Test("unticking the battery box keeps a battery setting the user changed since")]
        private static void BatteryBoxKeepsTheUsersChange()
        {
            using (var rig = new SetupWindowRig().With(AutomaticMode()))
            {
                rig.Open();
                rig.Battery.Checked = true;
                rig.Click("_applyButton");
                rig.Power.Set(PowerSettings.LidCloseDc, (uint)LidAction.Shutdown);

                rig.Open();
                Assert.False(rig.Battery.Checked, "battery no longer keeps running");
                rig.Click("_applyButton");
                Assert.Equal((uint)LidAction.Shutdown, rig.Power.Get(PowerSettings.LidCloseDc), "the user's own choice");
                Assert.Equal(900u, rig.Power.Get(PowerSettings.SleepDc), "what AFKLocker still held");
            }
        }

        [Test("putting the last changed setting back leaves no empty backup behind")]
        private static void BatteryOnlyBackupIsRemoved()
        {
            using (var rig = new SetupWindowRig().With(AutomaticMode()))
            {
                rig.Power.Set(PowerSettings.LidCloseAc, 0);
                rig.Power.Set(PowerSettings.SleepAc, 0);
                rig.Open();
                rig.Battery.Checked = true;
                rig.Click("_applyButton");
                rig.Battery.Checked = false;
                rig.Click("_applyButton");
                Assert.Equal(900u, rig.Power.Get(PowerSettings.SleepDc), "put back");
                Assert.False(rig.Backups.ListSchemes().Any(), "nothing left to restore");
            }
        }

        [Test("Restore previous unticks the battery box, and a tick not applied yet survives other changes")]
        private static void BatteryBoxAfterRestoreAndRefresh()
        {
            using (var rig = new SetupWindowRig().With(AutomaticMode()))
            {
                rig.Open();
                rig.Battery.Checked = true;
                rig.Tray.Checked = true;
                Assert.True(rig.Battery.Checked, "the pending choice is kept");
                rig.Click("_applyButton");
                rig.Click("_restoreButton");
                Assert.False(rig.Battery.Checked, "restored, so off");
            }
        }

        // ----------------------------------------------------------- hotkey ---

        [Test("typing and editing keys alone never replace the hotkey, and the box shows the saved one")]
        private static void TypingKeysAreRefused()
        {
            using (var rig = new SetupWindowRig().With(WithHotkey(LockMode.Manual)))
            {
                rig.Open();
                foreach (Keys key in new[]
                {
                    Keys.Control | Keys.ControlKey, Keys.Shift | Keys.ShiftKey,
                    Keys.Escape, Keys.Enter, Keys.Space, Keys.A, Keys.Shift | Keys.A, Keys.D1, Keys.NumPad3,
                    Keys.Left, Keys.Home, Keys.Insert, Keys.CapsLock, Keys.Oemcomma
                })
                {
                    // Never reaches Windows: a refused key is not probed.
                    SetupWindowRig.Press(rig.Hotkey, key);
                    Assert.Equal("Ctrl + Alt + L", rig.Hotkey.Text, key + " does not stay in the box");
                    Assert.Equal(0x4Cu, rig.Settings.Load().Hotkey.VirtualKey, key + " is not saved");
                }
                Assert.True(rig.Settings.Load().HotkeyEnabled, "still on");
                Assert.Equal(0, rig.Watcher.StopCount, "the helper was left alone");
                Assert.Equal(0, rig.Dialogs.Count, "no dialog");

                Label status = rig.Get<Label>("_hotkeyStatus");
                Assert.True(status.Text.Contains("Ctrl or Alt"), "says what to do instead: " + status.Text);
                Assert.True(status.Bottom < rig.Get<Label>("_trayHeader").Top, "with room for the longer line");
            }
        }

        [Test("Tab, Shift+Tab and Alt+F4 keep their Windows meaning in the hotkey box")]
        private static void NavigationKeysPassThrough()
        {
            using (var box = new HotkeyBox())
            {
                Assert.False((bool)SetupWindowRig.Invoke(box, "IsInputKey", Keys.Tab), "Tab moves on");
                Assert.False((bool)SetupWindowRig.Invoke(box, "IsInputKey", Keys.Shift | Keys.Tab), "Shift+Tab moves back");

                KeyEventArgs close = SetupWindowRig.Press(box, Keys.Alt | Keys.F4);
                Assert.False(close.Handled || close.SuppressKeyPress, "Windows gets Alt+F4");
                Assert.True(box.Binding.IsEmpty, "and it is not bound");
            }
        }

        [Test("Backspace and Delete clear the hotkey and switch it off")]
        private static void EditingKeysClear()
        {
            foreach (Keys key in new[] { Keys.Back, Keys.Delete })
            {
                using (var rig = new SetupWindowRig().With(WithHotkey(LockMode.Manual)))
                {
                    rig.Open();
                    SetupWindowRig.Press(rig.Hotkey, key);
                    Assert.True(rig.Settings.Load().Hotkey.IsEmpty, key + " clears the key");
                    Assert.False(rig.Settings.Load().HotkeyEnabled, key + " switches it off");
                    Assert.Equal(WatcherState.NotRunning, rig.Watcher.State, "no helper left");
                }
            }
        }

        [Test("keys that do not type, and combinations with Ctrl or Alt, are still captured")]
        private static void UsableKeysAreCaptured()
        {
            foreach (Keys key in new[]
            {
                Keys.Apps, Keys.F1, Keys.F9, Keys.F24, Keys.Pause, Keys.Scroll, Keys.MediaStop,
                Keys.Shift | Keys.F9, Keys.Control | Keys.Alt | Keys.L, Keys.Control | Keys.Back
            })
            {
                using (var box = new HotkeyBox())
                {
                    int changes = 0;
                    box.BindingChanged += delegate { changes++; };
                    SetupWindowRig.Press(box, key);
                    Assert.Equal(1, changes, key + " is offered");
                    Assert.Equal((uint)(key & Keys.KeyCode), box.Binding.VirtualKey, key + " is kept");
                    Assert.Null(box.Binding.NewChoiceProblem, key + " is accepted");
                }
            }
        }

        [Test("a single-letter hotkey saved by an older version keeps working")]
        private static void OldBareKeyStillLoads()
        {
            using (var rig = new SetupWindowRig().With(new AutoLockSettings
            {
                HotkeyEnabled = true,
                Hotkey = new HotkeyBinding(HotkeyModifiers.None, 0x41)
            }))
            {
                rig.Open();
                Assert.Equal("A", rig.Hotkey.Text, "shown");
                Assert.True(rig.HotkeyOn.Checked, "on");
                rig.Tray.Checked = true;
                Assert.Equal(0x41u, rig.Settings.Load().Hotkey.VirtualKey, "kept by other changes");
                Assert.True(rig.Settings.Load().HotkeyEnabled, "still on");
                Assert.Equal(0, rig.Dialogs.Count, "no complaint");
            }
        }

        // --------------------------------------------------------- open AFK ---

        [Test("while AFK is active, changes that would end it or undo its lid setting are refused")]
        private static void OpenAfkRefusesChanges()
        {
            using (var rig = new SetupWindowRig().With(WithHotkey(LockMode.Automatic)))
            {
                rig.Open();
                rig.Click("_applyButton");
                rig.Power.Set(PowerSettings.LidCloseAc, (uint)LidAction.Sleep); // so the session has a lid to hold

                using (rig.StartAfk())
                {
                    rig.Open();
                    string before = rig.Settings.Load().Serialize();

                    var attempts = new Dictionary<string, Action>
                    {
                        { "tray icon", delegate { rig.Tray.Checked = true; } },
                        { "hotkey off", delegate { rig.HotkeyOn.Checked = false; } },
                        { "hotkey cleared", delegate { rig.Click("_hotkeyClear"); } },
                        { "Manual", delegate { rig.Manual.Checked = true; } },
                        { "Restore previous", delegate { rig.Click("_restoreButton"); } }
                    };
                    foreach (KeyValuePair<string, Action> attempt in attempts)
                    {
                        rig.Dialogs.Clear();
                        attempt.Value();
                        Assert.Equal("AFK is active. End it, then open Setup again.",
                            string.Join("|", rig.Dialogs.ToArray()), attempt.Key + " says why");
                        Assert.Equal(before, rig.Settings.Load().Serialize(), attempt.Key + " saves nothing");
                        Assert.Equal(0, rig.Watcher.StopCount, attempt.Key + " leaves the helper running");
                        Assert.Equal(0u, rig.Power.Get(PowerSettings.LidCloseAc), attempt.Key + " leaves the lid");
                    }
                    Assert.False(rig.Tray.Checked, "tray box put back");
                    Assert.True(rig.HotkeyOn.Checked, "hotkey box put back");
                    Assert.Equal("Ctrl + Alt + L", rig.Hotkey.Text, "key put back");
                    Assert.True(rig.Automatic.Checked, "mode put back");
                }

                rig.Tray.Checked = true;
                Assert.True(rig.Settings.Load().TrayIconEnabled, "allowed once AFK has ended");
            }
        }

        [Test("opening Setup during AFK does not restart the helper, and Automatic cannot be turned on")]
        private static void OpenAfkIsNotRepairedOver()
        {
            using (var rig = new SetupWindowRig().With(WithHotkey(LockMode.Manual)))
            {
                rig.Autostart.Preset(null); // repairing this restarts the helper
                using (rig.StartAfk())
                {
                    rig.Open();
                    Assert.Equal(0, rig.Watcher.StopCount, "the session's helper was left running");
                    rig.Automatic.Checked = true;
                    Assert.Equal(LockMode.Manual, rig.Settings.Load().Mode, "mode unchanged");
                    Assert.True(rig.Manual.Checked, "mode put back");
                    Assert.Equal(0, rig.Watcher.StopCount, "still running");
                }
                rig.Open();
                Assert.True(rig.Autostart.IsRegistered, "repaired once AFK has ended");
            }
        }

        // --------------------------------------------------------- messages ---

        [Test("when Manual cannot be reached, Setup says Automatic could not be turned off")]
        private static void FailedManualSaysSo()
        {
            using (var rig = new SetupWindowRig().With(WithHotkey(LockMode.Automatic)))
            {
                rig.Open();
                rig.Watcher.StartResult = WatcherStartResult.Failed(WatcherStartFailure.ReadyTimeout, "The helper did not answer.");
                rig.Watcher.FailStartWhile = delegate { return rig.Settings.Load().Mode == LockMode.Manual; };
                rig.Manual.Checked = true;

                Assert.Equal(LockMode.Automatic, rig.Settings.Load().Mode, "rolled back");
                Assert.True(rig.Dialogs[0].StartsWith("Automatic locking could not be turned off."), rig.Dialogs[0]);
                Assert.True(rig.Automatic.Checked, "and the window agrees");
            }
        }

        [Test("when only the power settings cannot be put back, Setup says Automatic is off")]
        private static void FailedPowerRestoreSaysSo()
        {
            using (var rig = new SetupWindowRig().With(AutomaticMode()))
            {
                rig.Open();
                rig.Click("_applyButton");
                rig.Dialogs.Clear();
                rig.Power.WriteFailsWithErrorCode = 5;
                rig.Manual.Checked = true;

                Assert.Equal(LockMode.Manual, rig.Settings.Load().Mode, "off");
                Assert.Equal(1, rig.Dialogs.Count, "one dialog");
                Assert.True(rig.Dialogs[0].StartsWith("Automatic locking is off, but"), rig.Dialogs[0]);
                Assert.True(rig.Dialogs[0].Contains("Restore previous"), "and how to finish");
                Assert.True(rig.Summary.Text.Contains("Restore previous"), "the window says it too: " + rig.Summary.Text);
            }
        }

        [Test("a failed repair on open does not claim everything was put back, and names the power settings left")]
        private static void FailedRepairIsConsistent()
        {
            using (var rig = new SetupWindowRig().With(AutomaticMode()))
            {
                rig.Open();
                rig.Click("_applyButton");
                rig.Dialogs.Clear();
                rig.Watcher.State = WatcherState.NotRunning;
                rig.Watcher.StartResult = WatcherStartResult.Failed(WatcherStartFailure.ReadyTimeout, "The helper did not answer.");
                rig.Open();

                Assert.Equal(1, rig.Dialogs.Count, "one dialog");
                Assert.True(rig.Dialogs[0].Contains("have been switched off"), rig.Dialogs[0]);
                Assert.False(rig.Dialogs[0].Contains("put back"), "no contradiction: " + rig.Dialogs[0]);
                Assert.True(rig.Manual.Checked, "Manual now");
                Assert.False(rig.Summary.Text.Contains("Nothing to configure"), rig.Summary.Text);
                Assert.True(rig.Summary.Text.Contains("Restore previous"), rig.Summary.Text);

                rig.Click("_restoreButton");
                Assert.True(rig.Summary.Text.Contains("Nothing to configure"), "true again once restored");
            }
        }

        [Test("turning on the tray icon shows the helper line at once")]
        private static void HelperLineAppears()
        {
            using (var rig = new SetupWindowRig())
            {
                rig.Open();
                Assert.False(UiPump.OwnVisible(rig.HelperLine), "no helper, no line");
                rig.Tray.Checked = true;
                Assert.True(UiPump.OwnVisible(rig.HelperLine), "shown");
                Assert.True(rig.HelperLine.Bottom < rig.Get<Label>("_hotkeyHeader").Top, "with room for it");
                rig.Tray.Checked = false;
                Assert.False(UiPump.OwnVisible(rig.HelperLine), "gone again");
            }
        }

        [Test("a helper that will not stop is not also called not running")]
        private static void HelperLineDoesNotContradictItself()
        {
            using (var rig = new SetupWindowRig().With(new AutoLockSettings { TrayIconEnabled = true }))
            {
                rig.Open();
                rig.Watcher.RefuseToStop = true;
                rig.Tray.Checked = false;
                Assert.True(rig.HelperLine.Text.Contains("still running"), rig.HelperLine.Text);
                Assert.False(rig.HelperLine.Text.Contains("not running"), rig.HelperLine.Text);
            }
        }

        [Test("Apply changes the power plan that is active now, not the one from when Setup opened")]
        private static void ApplyUsesTheActivePlan()
        {
            using (var rig = new SetupWindowRig().With(AutomaticMode()))
            {
                rig.Open();
                Guid opened = rig.Power.ActiveScheme;
                var chosen = new Guid("22222222-2222-2222-2222-222222222222");
                rig.Power.SetForScheme(chosen, PowerSettings.LidCloseAc, (uint)LidAction.Sleep);
                rig.Power.SetForScheme(chosen, PowerSettings.SleepAc, 1800);
                rig.Power.ActiveScheme = chosen;

                rig.Click("_applyButton");
                Assert.Equal(chosen, rig.Power.ActiveScheme, "the user's plan stays active");
                Assert.Equal(0u, rig.Power.GetForScheme(chosen, PowerSettings.LidCloseAc), "and is the one configured");
                Assert.Equal((uint)LidAction.Sleep, rig.Power.GetForScheme(opened, PowerSettings.LidCloseAc),
                    "the old one is untouched");
            }
        }

        [Test("the readiness summary points at the notes above it")]
        private static void SummaryPointsUp()
        {
            PowerSnapshot snapshot = SnapshotBuilder.ReadyLaptop();
            snapshot.Capabilities.ModernStandby = true;
            Assert.Equal("Ready for AFKLocker - with notes above", ReadinessEvaluator.Evaluate(snapshot).Summary, "summary");
        }

        // --------------------------------------------------------- settings ---

        [Test("switching a feature while the settings file cannot be read changes nothing")]
        private static void UnreadableSettingsAreNotErased()
        {
            var changes = new Dictionary<string, Func<AutoLockManager, AutoLockResult>>
            {
                { "tray icon", m => m.SetTrayIcon(false) },
                { "hotkey", m => m.SetHotkey(false, HotkeyBinding.Empty) },
                { "Manual", m => m.Disable() },
                { "Automatic", m => m.Enable() }
            };
            foreach (KeyValuePair<string, Func<AutoLockManager, AutoLockResult>> change in changes)
            {
                AutoLockSettings all = WithHotkey(LockMode.Automatic);
                all.TrayIconEnabled = true;
                all.AfkMode = AfkMode.Protected;
                all.AfkSwitchSignal = true;
                all.RemoteGuard = true;
                using (var rig = new SetupWindowRig().With(all))
                {
                    string before = rig.Settings.Load().Serialize();
                    rig.Settings.FailLoadWith = "in use by another program";
                    AutoLockResult result = change.Value(rig.Manager());
                    rig.Settings.FailLoadWith = null;

                    Assert.False(result.Success, change.Key + " is refused");
                    Assert.Equal(AutoLockFailure.SettingsWriteFailed, result.Failure, change.Key + " names the settings");
                    Assert.Equal(before, rig.Settings.Load().Serialize(), change.Key + " erases nothing");
                    Assert.Equal(WatcherState.Ready, rig.Watcher.State, change.Key + " leaves the helper running");
                }
            }
        }
    }
}
