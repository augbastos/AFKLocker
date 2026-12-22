using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AFKLocker.Core
{
    public interface IExecutionStateController
    {
        void PreventSystemSleep();
        void RestoreDefault();
    }

    /// <summary>
    /// Holds only the process-scoped execution request. AFKLocker no longer
    /// sets the user's normal sleep and hibernate timeouts to Never.
    /// </summary>
    public sealed class WindowsExecutionStateController : IExecutionStateController
    {
        [Flags]
        private enum ExecutionState : uint
        {
            SystemRequired = 0x00000001,
            Continuous = 0x80000000
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern ExecutionState SetThreadExecutionState(ExecutionState executionState);

        public void PreventSystemSleep()
        {
            ExecutionState result = SetThreadExecutionState(
                ExecutionState.Continuous | ExecutionState.SystemRequired);
            if (result == 0)
                throw new PowerConfigurationException(
                    "Windows refused the temporary keep-awake request.",
                    Marshal.GetLastWin32Error());
        }

        public void RestoreDefault()
        {
            SetThreadExecutionState(ExecutionState.Continuous);
        }
    }

    /// <summary>
    /// Makes lid-close harmless only for the lifetime of one AFK session.
    /// Original AC and battery values are written to a crash-recovery snapshot
    /// before either setting changes, and restored when input/unlock ends the
    /// mode. Normal display, sleep and hibernate timeouts are never written.
    /// </summary>
    public sealed class TemporaryPowerMode : IDisposable
    {
        private readonly IPowerConfiguration _power;
        private readonly IExecutionStateController _execution;
        private readonly string _snapshotPath;
        private readonly string _lockPath;
        private FileStream _sessionLock;
        private bool _entered;
        private bool _ownsPowerValues;
        private bool _disposed;

        public TemporaryPowerMode(IPowerConfiguration power, IExecutionStateController execution)
            : this(power, execution,
                Path.Combine(FileBackupStore.DefaultDirectory, "power-session.txt"))
        {
        }

        public TemporaryPowerMode(IPowerConfiguration power, IExecutionStateController execution,
            string snapshotPath)
        {
            if (power == null) throw new ArgumentNullException("power");
            if (execution == null) throw new ArgumentNullException("execution");
            if (string.IsNullOrEmpty(snapshotPath))
                throw new ArgumentException("snapshot path must not be empty", "snapshotPath");

            _power = power;
            _execution = execution;
            _snapshotPath = snapshotPath;
            _lockPath = snapshotPath + ".lock";
        }

        public void Enter()
        {
            if (_entered) return;

            AcquireSessionLock();
            try
            {
                // Only the lock owner writes shared power-plan values. A second
                // AFKLocker process still holds its own execution request, while
                // the first process remains responsible for restoring the plan.
                if (_ownsPowerValues)
                {
                    SetAsideDamagedSnapshot(); // it must not refuse every AFK session from now on
                    RestoreStaleSnapshot();
                    Guid scheme = _power.GetActiveScheme();
                    PowerBackup snapshot = CaptureOriginals(scheme);
                    if (snapshot.Count > 0)
                    {
                        AtomicFile.WriteAllText(_snapshotPath, snapshot.Serialize());
                        ApplyDoNothing(snapshot);
                    }
                }

                _execution.PreventSystemSleep();
                _entered = true;
            }
            catch
            {
                try
                {
                    if (_ownsPowerValues) RestoreStaleSnapshot();
                }
                finally
                {
                    ReleaseSessionLock();
                    _execution.RestoreDefault();
                }
                throw;
            }
        }

        /// <summary>True while original lid values are saved and not yet put back.</summary>
        public bool HasPendingRestore
        {
            get { return File.Exists(_snapshotPath); }
        }

        /// <summary>
        /// Puts back lid values left by a session that never finished. Does
        /// nothing while another AFK session still owns them.
        /// </summary>
        public void Recover()
        {
            AcquireSessionLock();
            try
            {
                if (_ownsPowerValues) RestoreStaleSnapshot();
            }
            finally
            {
                ReleaseSessionLock();
            }
        }

        private void AcquireSessionLock()
        {
            string directory = Path.GetDirectoryName(_snapshotPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            try
            {
                _sessionLock = new FileStream(_lockPath, FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
                _ownsPowerValues = true;
            }
            catch (IOException)
            {
                _sessionLock = null;
                _ownsPowerValues = false;
            }
        }

        private PowerBackup CaptureOriginals(Guid scheme)
        {
            var snapshot = new PowerBackup
            {
                Scheme = scheme,
                SchemeName = SafeSchemeName(scheme)
            };

            Capture(snapshot, PowerSettings.LidCloseAc);
            Capture(snapshot, PowerSettings.LidCloseDc);
            return snapshot;
        }

        private string SafeSchemeName(Guid scheme)
        {
            try
            {
                return _power.GetSchemeName(scheme);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void Capture(PowerBackup snapshot, PowerSettingRef setting)
        {
            try
            {
                uint current = _power.ReadValue(
                    snapshot.Scheme, setting.Subgroup, setting.Setting, setting.Source);
                snapshot.RecordOriginal(setting.Key, current);
            }
            catch (PowerSettingNotFoundException)
            {
                // Desktops and a few firmware implementations expose no lid
                // setting. The execution request still prevents idle sleep.
            }
        }

        private void ApplyDoNothing(PowerBackup snapshot)
        {
            foreach (KeyValuePair<string, uint> entry in snapshot.Values)
            {
                PowerSettingRef setting = PowerSettings.ByKey(entry.Key);
                if (!IsLidSetting(setting) || entry.Value == (uint)LidAction.DoNothing) continue;
                _power.WriteValue(snapshot.Scheme, setting.Subgroup, setting.Setting,
                    setting.Source, (uint)LidAction.DoNothing);
            }
            _power.ApplyScheme(snapshot.Scheme);
        }

        /// <summary>True when a snapshot nobody can read was there. It is kept beside the real one.</summary>
        private bool SetAsideDamagedSnapshot()
        {
            if (!File.Exists(_snapshotPath)) return false;
            try
            {
                PowerBackup.Deserialize(File.ReadAllText(_snapshotPath, Encoding.UTF8));
                return false;
            }
            catch (BackupFormatException)
            {
                File.Delete(_snapshotPath + ".damaged");
                File.Move(_snapshotPath, _snapshotPath + ".damaged");
                return true;
            }
        }

        private void RestoreStaleSnapshot()
        {
            if (SetAsideDamagedSnapshot())
                throw new PowerConfigurationException(
                    "The saved lid settings were damaged and could not be read. Check in Windows' power "
                    + "settings what closing the lid does.");
            if (!File.Exists(_snapshotPath)) return;

            PowerBackup snapshot = PowerBackup.Deserialize(
                File.ReadAllText(_snapshotPath, Encoding.UTF8));
            var failures = new List<string>();
            bool wrote = false;

            foreach (KeyValuePair<string, uint> entry in snapshot.Values)
            {
                PowerSettingRef setting = PowerSettings.ByKey(entry.Key);
                if (!IsLidSetting(setting)) continue;

                // Only undo what this session did: a value that was already
                // Do nothing was never changed, and one that is no longer Do
                // nothing was changed by the user since, and wins.
                if (entry.Value == (uint)LidAction.DoNothing || !StillDoNothing(snapshot.Scheme, setting))
                    continue;

                try
                {
                    _power.WriteValue(snapshot.Scheme, setting.Subgroup, setting.Setting,
                        setting.Source, entry.Value);
                    wrote = true;
                }
                catch (Exception ex)
                {
                    failures.Add(setting.DisplayName + ": " + ex.Message);
                }
            }

            // Re-activate only when this is still the active plan; otherwise
            // activating it would switch the user's plan back.
            if (wrote && snapshot.Scheme == _power.GetActiveScheme())
            {
                try
                {
                    _power.ApplyScheme(snapshot.Scheme);
                }
                catch (Exception ex)
                {
                    failures.Add("activate restored power plan: " + ex.Message);
                }
            }

            if (failures.Count > 0)
                throw new PowerConfigurationException(
                    "Temporary lid settings could not be fully restored: " +
                    string.Join("; ", failures.ToArray()));

            File.Delete(_snapshotPath);
        }

        private bool StillDoNothing(Guid scheme, PowerSettingRef setting)
        {
            try
            {
                return _power.ReadValue(scheme, setting.Subgroup, setting.Setting, setting.Source)
                    == (uint)LidAction.DoNothing;
            }
            catch (PowerSettingNotFoundException)
            {
                return false;
            }
            catch (Exception)
            {
                // Unreadable: restoring is the safer guess, as before this check existed.
                return true;
            }
        }

        /// <summary>
        /// The active plan's battery "low" level, the point where AFKLocker gives
        /// power back to Windows so the plan's own battery actions apply.
        /// </summary>
        public int ReadLowBatteryPercent(int fallback)
        {
            try
            {
                PowerSettingRef low = PowerSettings.LowBatteryLevelDc;
                uint value = _power.ReadValue(_power.GetActiveScheme(), low.Subgroup, low.Setting, low.Source);
                return value <= 100 ? (int)value : fallback;
            }
            catch (Exception)
            {
                return fallback;
            }
        }

        private static bool IsLidSetting(PowerSettingRef setting)
        {
            return setting != null &&
                (string.Equals(setting.Key, PowerSettings.LidCloseAc.Key,
                    StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(setting.Key, PowerSettings.LidCloseDc.Key,
                    StringComparison.OrdinalIgnoreCase));
        }

        private void ReleaseSessionLock()
        {
            if (_sessionLock != null)
            {
                _sessionLock.Dispose();
                _sessionLock = null;
            }
            _ownsPowerValues = false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            try
            {
                Release();
            }
            finally
            {
                _disposed = true;
            }
        }

        /// <summary>
        /// Gives the power behaviour back to Windows while the session goes on.
        /// <see cref="Enter"/> takes it again, saving the values it then finds.
        /// </summary>
        public void Release()
        {
            if (_disposed) return;

            Exception restoreError = null;
            try
            {
                // If this was a secondary activation and the original owner
                // crashed, the file lock is now available and this process can
                // recover the snapshot before it exits.
                if (!_ownsPowerValues) AcquireSessionLock();
                if (_ownsPowerValues) RestoreStaleSnapshot();
            }
            catch (Exception ex)
            {
                restoreError = ex;
            }
            finally
            {
                ReleaseSessionLock();
                if (_entered) _execution.RestoreDefault();
                _entered = false;
            }

            if (restoreError != null) throw restoreError;
        }
    }
}
