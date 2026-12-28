using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AFKLocker.Core;

namespace AFKLocker.Tests
{
    internal static class InstallerTests
    {
        [Test("A silent uninstall also recovers an interrupted AFK session, without a dialog")]
        private static void SilentUninstallRecovers()
        {
            string installer = CiWorkflowTests.Read("installer/AFKLocker.iss");
            Assert.True(installer.Contains("'--recover --quiet'"), "silent uninstall runs recovery");
            string app = CiWorkflowTests.Read("src/AFKLocker.App/Program.cs");
            Assert.True(app.Contains("if (!quiet) ShowError("), "quiet recovery never waits on a dialog");
        }

        [Test("The installer cycle script refuses to run outside a disposable machine")]
        private static void CycleScriptRefuses()
        {
            // The setup path does not exist: even a broken guard could not install anything.
            var start = new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" +
                Path.Combine(CiWorkflowTests.Root, "tools", "Test-Installer.ps1") + "\" -Setup missing-setup.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.EnvironmentVariables.Remove("GITHUB_ACTIONS");
            using (var process = Process.Start(start))
            {
                if (!process.WaitForExit(30000))
                {
                    process.Kill();
                    throw new AssertionException("Test-Installer.ps1 timed out.");
                }
                Assert.Equal(2, process.ExitCode, process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd());
            }
        }

        // What 0.7.0 wrote, byte for byte apart from line endings.
        private static readonly string[] OldSettings =
        {
            "# AFKLocker settings",
            "# lock-mode: manual (double-click to lock) or automatic (lock when the lid closes)",
            "# hotkey: modifiers:virtual-key, both decimal. Set through AFKLocker Setup.",
            "version=2",
            "lock-mode=automatic",
            "hotkey-enabled=true",
            "hotkey=3:76",
            "tray-icon-enabled=true"
        };

        [Test("This version only adds keys to the 0.7.0 settings format")]
        private static void NewSettingsFormatOnlyAddsKeys()
        {
            AutoLockSettings settings = AutoLockSettings.Deserialize(string.Join("\r\n", OldSettings));
            settings.AfkMode = AfkMode.Protected;
            settings.AfkSwitchSignal = true;
            settings.RemoteGuard = true;

            string[] written = settings.Serialize().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(string.Join("\n", OldSettings), string.Join("\n", written.Take(OldSettings.Length)),
                "version number and 0.7.0 lines are unchanged");
            Assert.Equal("afk-mode=protected\nafkswitch-signal=true\nremote-guard=true", string.Join("\n", written.Skip(OldSettings.Length)),
                "only new keys follow");
        }

        [Test("A power backup written by 0.7.0 loads and is written back unchanged")]
        private static void OldBackupLoads()
        {
            string old = string.Join(Environment.NewLine,
                "# AFKLocker power settings backup",
                "# These are the values this machine had before AFKLocker changed them.",
                "# Run \"AFKLocker Setup\" and choose Restore to put them back.",
                "version=1",
                "created-utc=2026-11-07T12:00:00Z",
                "scheme=33333333-3333-3333-3333-333333333333",
                "scheme-name=Balanced",
                "lid-ac=1",
                "sleep-ac=1800") + Environment.NewLine;

            Assert.Equal(old, PowerBackup.Deserialize(old).Serialize(), "same format both ways");
        }
    }
}
