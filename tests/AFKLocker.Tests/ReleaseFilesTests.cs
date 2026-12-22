using System;
using System.Collections.Generic;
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

        // Runs the real script on a dummy setup file; returns the exit code and what it wrote, by file name.
        private static int WingetManifests(string setupName, Dictionary<string, string> written)
        {
            string work = Path.Combine(Path.GetTempPath(), "afklocker-winget-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(work);
                string setup = Path.Combine(work, setupName);
                File.WriteAllText(setup, "abc");
                string output = Path.Combine(work, "out");
                var start = new ProcessStartInfo("pwsh.exe", "-NoProfile -NonInteractive -File \"" +
                    Path.Combine(CiWorkflowTests.Root, "tools", "New-WingetManifest.ps1") +
                    "\" -Setup \"" + setup + "\" -OutputDirectory \"" + output + "\"")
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
                        throw new AssertionException("New-WingetManifest.ps1 timed out.");
                    }
                    if (Directory.Exists(output))
                        foreach (string file in Directory.GetFiles(output))
                            written[Path.GetFileName(file)] = File.ReadAllText(file);
                    return process.ExitCode;
                }
            }
            finally
            {
                Directory.Delete(work, true);
            }
        }

        [Test("The winget manifests carry the repository version, the file hash and the release address")]
        private static void WingetManifestContents()
        {
            string version = Regex.Match(Read("installer/AFKLocker.iss"), "#define AppVersion +\"(.+)\"").Groups[1].Value;
            var written = new Dictionary<string, string>();
            Assert.Equal(0, WingetManifests("AFKLocker-" + version + "-setup.exe", written), "exit code");
            Assert.Equal(3, written.Count, "three files");
            foreach (string manifest in written.Values)
                Assert.True(manifest.Contains("PackageVersion: '" + version + "'\n"), "version in every file");
            string installer = written["AugustoBastos.AFKLocker.installer.yaml"];
            foreach (string required in new[] {
                // SHA-256 of "abc".
                "InstallerSha256: BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD\n",
                "InstallerUrl: https://github.com/augbastos/AFKLocker/releases/download/v" + version +
                    "/AFKLocker-" + version + "-setup.exe\n",
                "InstallerType: inno\n", "Scope: user\n", "Custom: /CURRENTUSER\n",
                "ProductCode: '{7C4E1F2A-9B3D-4E6F-8A15-2D7C4B9E0A33}_is1'\n" })
                Assert.True(installer.Contains(required), "installer manifest: " + required);
            Assert.True(written["AugustoBastos.AFKLocker.locale.en-US.yaml"].Contains("License: MIT\n"), "licence");
            Assert.True(Read(".github/workflows/release.yml").Contains("./tools/New-WingetManifest.ps1 -Setup"),
                "the release writes them too");
        }

        [Test("No winget manifest is written for a setup file of another version")]
        private static void WingetManifestRefusal()
        {
            var written = new Dictionary<string, string>();
            Assert.Equal(1, WingetManifests("AFKLocker-0.0.1-setup.exe", written), "refused");
            Assert.Equal(0, written.Count, "nothing written");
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
