<#
.SYNOPSIS
    Installs, upgrades, rolls back and uninstalls AFKLocker on a throwaway machine.

.DESCRIPTION
    Runs the real installer and uninstaller and writes to the registry, to
    %LOCALAPPDATA%\AFKLocker and to the active power plan. Only for a machine
    that is thrown away afterwards, such as a CI runner.

.PARAMETER Setup
    The installer under test. The binaries it packages must be next to it, as in
    the build folder.

.PARAMETER PreviousSetup
    Optional installer of the previous public version. Without it the upgrade and
    rollback steps are skipped.

.PARAMETER DisposableMachine
    Confirms that this machine is disposable. Not needed on GitHub Actions.
#>
[CmdletBinding()]
param(
    [string]$Setup,
    [string]$PreviousSetup,
    [switch]$DisposableMachine
)

$ErrorActionPreference = 'Stop'

# ------------------------------------------------------------------ guards ----
# Nothing above or between these two may change the machine.
if ($env:GITHUB_ACTIONS -ne 'true' -and -not $DisposableMachine) {
    [Console]::Error.WriteLine('Refused: this installs and uninstalls AFKLocker. Use -DisposableMachine only on a throwaway machine.')
    exit 2
}
$id = '{7C4E1F2A-9B3D-4E6F-8A15-2D7C4B9E0A33}_is1'
$uninstallKeys = @(
    "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$id"
    "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$id"
    "HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\$id"
)
$data = Join-Path $env:LOCALAPPDATA 'AFKLocker'
if (@($uninstallKeys + $data | Where-Object { Test-Path -LiteralPath $_ }).Count) {
    [Console]::Error.WriteLine('Refused: AFKLocker is already installed, or has user data, on this machine.')
    exit 3
}

$Setup = (Resolve-Path -LiteralPath $Setup).Path
if ($PreviousSetup) { $PreviousSetup = (Resolve-Path -LiteralPath $PreviousSetup).Path }

# ----------------------------------------------------------------- helpers ----
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$runOnce = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\RunOnce'
$menu = 'HKCU:\Software\Classes\lnkfile\shell\AFKLockerSetup'
$group = Join-Path ([Environment]::GetFolderPath('Programs')) 'AFKLocker'
$desktop = [Environment]::GetFolderPath('DesktopDirectory')
$binaries = 'AFKLocker.exe', 'AFKLockerSetup.exe', 'AFKLockerWatcher.exe', 'AFKLocker.Core.dll'
$silent = '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
$settingsFile = Join-Path $data 'settings.txt'

function Confirm-That($condition, [string]$what) {
    if (-not $condition) { throw "Failed: $what" }
}

function Get-Hashes([string]$directory, [string[]]$names) {
    ($names | ForEach-Object { (Get-FileHash -LiteralPath (Join-Path $directory $_)).Hash }) -join ' '
}

function Test-SwitchedOn {
    (Get-ItemProperty $run -Name 'AFKLocker Watcher' -ErrorAction SilentlyContinue) -or
    (Get-ItemProperty $runOnce -Name 'AFKLocker recovery' -ErrorAction SilentlyContinue) -or
    (Get-Process AFKLockerWatcher -ErrorAction SilentlyContinue)
}

# Installs silently, checks the result and returns the program folder.
function Install-AndCheck([string]$installer) {
    $process = Start-Process $installer -ArgumentList ($silent + '/SP-' + '/CURRENTUSER') -Wait -PassThru
    Confirm-That ($process.ExitCode -eq 0) "$installer exit code $($process.ExitCode)"
    Confirm-That ((Split-Path $installer -Leaf) -match '^AFKLocker-([\d.]+)-setup\.exe$') 'installer file name'
    $version = $Matches[1]
    $entry = Get-ItemProperty -LiteralPath $uninstallKeys[0]
    $app = $entry.InstallLocation.TrimEnd('\')
    Confirm-That ($entry.DisplayVersion -eq $version) "uninstall entry says $($entry.DisplayVersion), not $version"
    foreach ($name in $binaries + 'README.md' + 'LICENSE' + 'unins000.exe') {
        Confirm-That (Test-Path -LiteralPath (Join-Path $app $name)) "installed file $name"
    }
    $fileVersion = (Get-Item (Join-Path $app 'AFKLocker.exe')).VersionInfo.FileVersion
    Confirm-That ($fileVersion -like "$version*") "file version $fileVersion"
    foreach ($link in "$group\AFKLocker.lnk", "$group\AFKLocker Setup.lnk", "$desktop\AFKLocker.lnk") {
        Confirm-That (Test-Path -LiteralPath $link) "shortcut $link"
    }
    Confirm-That (-not (Test-Path "$desktop\AFKLocker Display Off.lnk")) 'optional shortcut stays off'
    Confirm-That (Test-Path "$menu\command") 'right-click menu entry'
    # The installer starts the helper, which leaves at once when the settings need none.
    Wait-Process -Name AFKLockerWatcher -Timeout 30 -ErrorAction SilentlyContinue
    Confirm-That (-not (Test-SwitchedOn)) 'installing switched on no helper or startup entry'
    $app
}

# Uses the parser of the installed version; loading from bytes keeps the file unlocked.
function Get-Core([string]$app) {
    [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $app 'AFKLocker.Core.dll')))
}

function Read-Settings([string]$app) {
    $type = (Get-Core $app).GetType('AFKLocker.Core.AutoLockSettings')
    $settings = $type.GetMethod('Deserialize').Invoke($null, @([IO.File]::ReadAllText($settingsFile)))
    Confirm-That ($settings.Hotkey.Serialize() -eq '3:76') 'the installed version reads the saved hotkey'
    $settings
}

function Get-AcValue([string]$subgroup, [string]$setting) {
    $text = (powercfg /qh $scheme $subgroup $setting) -join ' '
    Confirm-That ($LASTEXITCODE -eq 0) "powercfg read $setting"
    # The last two numbers are the current AC and DC values, in every language.
    $values = [regex]::Matches($text, '0x[0-9a-fA-F]{8}')
    [Convert]::ToInt32($values[$values.Count - 2].Value, 16)
}

function Write-Backup([string]$name, [string]$entry) {
    [IO.File]::WriteAllText((Join-Path $data $name),
        "version=1`ncreated-utc=2026-01-01T00:00:00Z`nscheme=$scheme`n$entry`n")
}

# ------------------------------------------------------------------- cycle ----
$scheme = [regex]::Match((powercfg /getactivescheme), '[0-9a-fA-F-]{36}').Value
Confirm-That $scheme 'active power plan'

$first = if ($PreviousSetup) { $PreviousSetup } else { $Setup }
$app = Install-AndCheck $first
$firstHashes = Get-Hashes $app $binaries

# Data as 0.7.0 writes it.
New-Item -ItemType Directory -Force $data | Out-Null
[IO.File]::WriteAllText($settingsFile,
    "version=2`nlock-mode=manual`nhotkey-enabled=false`nhotkey=3:76`ntray-icon-enabled=false`n")
Write-Backup "power-backup-$scheme.txt" 'sleep-ac=1800'
$dataFiles = 'settings.txt', "power-backup-$scheme.txt"
$dataHashes = Get-Hashes $data $dataFiles

$newHashes = Get-Hashes (Split-Path $Setup) $binaries
if ($PreviousSetup) {
    Write-Host 'Upgrade'
    $app = Install-AndCheck $Setup
    Confirm-That ((Get-Hashes $app $binaries) -eq $newHashes) 'upgrade installed the new binaries'
    Confirm-That ((Get-Hashes $data $dataFiles) -eq $dataHashes) 'upgrade kept the user data'
    $settings = Read-Settings $app

    Write-Host 'Rollback'
    $settings.AfkMode = 'Protected'
    $settings.AfkSwitchSignal = $true
    [IO.File]::WriteAllText($settingsFile, $settings.Serialize())
    $dataHashes = Get-Hashes $data $dataFiles
    $app = Install-AndCheck $PreviousSetup
    Confirm-That ((Get-Hashes $app $binaries) -eq $firstHashes) 'rollback installed the previous binaries'
    Confirm-That ((Get-Hashes $data $dataFiles) -eq $dataHashes) 'rollback kept the user data'
    Read-Settings $app | Out-Null

    Write-Host 'Upgrade again'
    $app = Install-AndCheck $Setup
    Confirm-That ((Read-Settings $app).AfkMode -eq 'Protected') 'newer settings are still there'
}
Confirm-That ((Get-Hashes $app $binaries) -eq $newHashes) 'the new binaries are installed'

Write-Host 'Uninstall'
# Leave what a real installation can leave: both startup entries and an
# interrupted AFK session with the lid still set to "Do nothing".
New-Item $runOnce -ErrorAction SilentlyContinue | Out-Null
Set-ItemProperty $run -Name 'AFKLocker Watcher' -Value "`"$app\AFKLockerWatcher.exe`""
Set-ItemProperty $runOnce -Name 'AFKLocker recovery' -Value "`"$app\AFKLocker.exe`" --recover"
Write-Backup 'power-session.txt' 'lid-ac=1'
powercfg /setacvalueindex $scheme SUB_BUTTONS LIDACTION 0
Confirm-That ($LASTEXITCODE -eq 0) 'powercfg set lid action'

$settingsHash = Get-Hashes $data 'settings.txt'
$process = Start-Process (Join-Path $app 'unins000.exe') -ArgumentList $silent -Wait -PassThru
Confirm-That ($process.ExitCode -eq 0) "uninstaller exit code $($process.ExitCode)"
# The uninstaller finishes from a copy of itself, so the folder can outlive it briefly.
for ($i = 0; $i -lt 60 -and (Test-Path -LiteralPath $app); $i++) { Start-Sleep 1 }

foreach ($gone in @($app, $group, "$desktop\AFKLocker.lnk", $menu) + $uninstallKeys) {
    Confirm-That (-not (Test-Path -LiteralPath $gone)) "removed: $gone"
}
Confirm-That (-not (Test-SwitchedOn)) 'no helper or startup entry is left'
Confirm-That ((Get-AcValue SUB_SLEEP STANDBYIDLE) -eq 1800) 'power backup restored'
Confirm-That ((Get-AcValue SUB_BUTTONS LIDACTION) -eq 1) 'interrupted session recovered'
# Documented leftovers: the settings, and the empty lock file of AFK sessions.
$left = @(Get-ChildItem $data -Force | ForEach-Object Name | Where-Object { $_ -notin 'settings.txt', 'power-session.txt.lock' })
Confirm-That (-not $left) "unexpected user data left: $($left -join ', ')"
Confirm-That ((Get-Hashes $data 'settings.txt') -eq $settingsHash) 'settings kept'

Write-Host 'Installer cycle passed.'
