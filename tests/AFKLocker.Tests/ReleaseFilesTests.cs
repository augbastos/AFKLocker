using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace AFKLocker.Tests
{
    /// <summary>The installer, the release and the repository files. Nothing here installs or publishes.</summary>
    internal static class ReleaseFilesTests
    {
        private static string Read(string path)
        {
            return CiWorkflowTests.Read(path);
        }

        [Test("An install, silent or not, starts the helper again without raising its rights")]
        private static void InstallerStartsTheHelper()
        {
            string installer = Read("installer/AFKLocker.iss");
            var entry = Regex.Match(installer, @"^Filename: ""\{app\}\\\{#WatcherExe\}""; Flags: (.+)$",
                RegexOptions.Multiline);
            Assert.True(entry.Success, "a [Run] entry starts the helper");
            Assert.Equal("nowait runasoriginaluser; Check: HelperMayStart", entry.Groups[1].Value,
                "also on silent installs, without waiting, as the person who started the installer");
            Assert.True(installer.Contains("function HelperMayStart: Boolean;"), "the check exists");
            Assert.True(installer.Contains("ExecAsOriginalUser(ExpandConstant('{sys}\\fltmc.exe')"),
                "an installer started as administrator does not start an elevated helper");
        }

        [Test("The uninstaller only says a startup entry is left when one may be")]
        private static void UninstallerHelperMessage()
        {
            string installer = Read("installer/AFKLocker.iss");
            Assert.True(installer.Contains("if Started and (ResultCode = 2) then"),
                "exit code 2 means only the running helper is left");
            Assert.True(installer.Contains("background helper is still running"), "and says so");
        }

        [Test("The uninstaller asks about power settings only when AFKLocker saved some")]
        private static void UninstallerRestoreQuestion()
        {
            string installer = Read("installer/AFKLocker.iss");
            int search = installer.IndexOf(@"FindFirst(ExpandConstant('{localappdata}\AFKLocker\power-backup-*.txt')",
                StringComparison.Ordinal);
            int question = installer.IndexOf("MsgBox('Restore the Windows power settings", StringComparison.Ordinal);
            Assert.True(search >= 0 && search < question, "looks for a backup before asking");
        }

        // A throwaway copy of the files the version check reads, so the real changelog can be dated
        // or not without changing what this test sees.
        private static int CheckVersion(string heading, string arguments)
        {
            string work = Path.Combine(Path.GetTempPath(), "afklocker-version-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (string folder in new[] { "tools", "src", "installer" })
                    Directory.CreateDirectory(Path.Combine(work, folder));
                string script = Path.Combine(work, "tools", "Check-Version.ps1");
                File.Copy(Path.Combine(CiWorkflowTests.Root, "tools", "Check-Version.ps1"), script);
                File.WriteAllText(Path.Combine(work, "src", "AssemblyVersion.cs"),
                    "[assembly: AssemblyVersion(\"1.2.3.0\")]\n[assembly: AssemblyFileVersion(\"1.2.3.0\")]\n" +
                    "[assembly: AssemblyInformationalVersion(\"1.2.3\")]\n");
                File.WriteAllText(Path.Combine(work, "installer", "AFKLocker.iss"), "#define AppVersion \"1.2.3\"\n");
                File.WriteAllText(Path.Combine(work, "CHANGELOG.md"), "# Changelog\n\n" + heading + "\n\n- x\n");

                var start = new ProcessStartInfo("pwsh.exe",
                    "-NoProfile -NonInteractive -File \"" + script + "\" " + arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var process = Process.Start(start))
                {
                    if (!process.WaitForExit(30000))
                    {
                        process.Kill();
                        throw new AssertionException("Check-Version.ps1 timed out.");
                    }
                    return process.ExitCode;
                }
            }
            finally
            {
                Directory.Delete(work, true);
            }
        }

        [Test("A tag is refused while its changelog heading has no date")]
        private static void TagNeedsADatedHeading()
        {
            Assert.Equal(1, CheckVersion("## [1.2.3] - Unreleased", "-Tag v1.2.3"), "unreleased");
            Assert.Equal(0, CheckVersion("## [1.2.3] - 2026-01-31", "-Tag v1.2.3"), "dated");
            Assert.Equal(0, CheckVersion("## [1.2.3] - Unreleased", ""), "without a tag, work in progress passes");
        }

        [Test("A release carries its changelog section as the notes")]
        private static void ReleaseHasNotes()
        {
            string release = Read(".github/workflows/release.yml");
            Assert.True(release.Contains("body_path: ${{ runner.temp }}/release-notes.md"), "the release has a body");
            Assert.True(release.Contains("Set-Content \"$env:RUNNER_TEMP/release-notes.md\""), "and it is written");
        }

        [Test("The problem report covers every platform and way of locking")]
        private static void IssueForm()
        {
            string form = Read(".github/ISSUE_TEMPLATE/problem-report.yml");
            foreach (string required in new[] { "id: platform", "- Linux", "- macOS", "- Hotkey", "- Tray icon",
                "- Protected AFK", "doctor --json" })
                Assert.True(form.Contains(required), "issue form: " + required);
            var lidTest = Regex.Match(form, @"id: lid-test\n.*?required: (\w+)", RegexOptions.Singleline);
            Assert.Equal("false", lidTest.Groups[1].Value, "the Windows lid test is optional");
        }

        [Test("CI has room for the suite, checks the observer and keeps action pins moving")]
        private static void Maintenance()
        {
            string workflow = Read(".github/workflows/ci.yml");
            Assert.True(workflow.Contains("runs-on: windows-latest\n    timeout-minutes: 5\n    permissions:"),
                "room for the build");
            Assert.True(workflow.Contains("run: ./tools/Observe-Displays.ps1 -SelfTest"), "observer self-test");
            Assert.True(File.Exists(Path.Combine(CiWorkflowTests.Root, ".github", "dependabot.yml")),
                "Dependabot is configured");
            Assert.True(Read(".github/dependabot.yml").Contains("package-ecosystem: github-actions"), "for actions");
        }
    }
}
