<#
.SYNOPSIS
    Records when Windows reports that a screen lit up, a monitor changed or the
    PC resumed, to find out why a monitor wakes on its own.

.DESCRIPTION
    A diagnostic you run from a copy of this repository. It is not part of the
    installed AFKLocker and does not touch it. It only watches: it never locks,
    never turns a display on or off, changes no setting, needs no administrator
    rights and starts nothing at sign-in. It writes one log file.
    See docs/observe-displays.md.

.PARAMETER Minutes
    How long to observe. Default 10.

.PARAMETER Hours
    How long to observe, for passive use (up to 24). Replaces -Minutes.

.PARAMETER Guided
    Print a few steps to do by hand and tick the ones Windows reports.

.PARAMETER LogPath
    A new file for the log. Default: a file per run in
    %LOCALAPPDATA%\AFKLocker\observe\.

.PARAMETER SelfTest
    Check the program's logic with made-up events and exit. Observes nothing.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Observe-Displays.ps1 -Guided

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\Observe-Displays.ps1 -Hours 12
#>
[CmdletBinding()]
param(
    [ValidateRange(0.05, 1440)]
    [double]$Minutes = 10,
    [ValidateRange(0.001, 24)]
    [double]$Hours,
    [switch]$Guided,
    [string]$LogPath,
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'

# The code is .NET Framework code: from PowerShell 7, run it in Windows PowerShell.
if ($PSVersionTable.PSEdition -eq 'Core') {
    $forward = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
    foreach ($entry in $PSBoundParameters.GetEnumerator()) {
        if ($entry.Value -is [switch]) {
            if ($entry.Value) { $forward += "-$($entry.Key)" }
        } else {
            $forward += "-$($entry.Key)"
            $forward += [string]::Format([cultureinfo]::InvariantCulture, '{0}', $entry.Value)
        }
    }
    & (Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe') @forward
    exit $LASTEXITCODE
}

# Compile in a temporary folder, load from memory, remove the folder.
$csc = @('Framework64', 'Framework') |
    ForEach-Object { Join-Path $env:WINDIR "Microsoft.NET\$_\v4.0.30319\csc.exe" } |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw 'Could not find the .NET Framework C# compiler (csc.exe).' }

$sources = @(
    Get-ChildItem (Join-Path (Split-Path $PSScriptRoot -Parent) 'src\AFKLocker.Core') -Filter *.cs -Recurse
    Get-ChildItem (Join-Path $PSScriptRoot 'observe') -Filter *.cs
) | ForEach-Object { $_.FullName }

$work = Join-Path ([IO.Path]::GetTempPath()) ('afklocker-observe-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $dll = Join-Path $work 'Observe.dll'
    $output = & $csc /nologo /target:library /langversion:5 /warn:4 /warnaserror+ "/out:$dll" `
        /reference:System.dll /reference:System.Core.dll /reference:System.IO.Compression.dll `
        /reference:System.IO.Compression.FileSystem.dll /reference:System.Management.dll `
        /reference:System.Windows.Forms.dll @sources
    if ($LASTEXITCODE -ne 0) {
        $output | ForEach-Object { Write-Host $_ }
        throw 'Compilation failed.'
    }
    [void][Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($SelfTest) {
    if ([AFKLocker.Observe.SelfTest]::Run() -ne 0) { exit 1 }
    exit 0
}

$seconds = $Minutes * 60
if ($PSBoundParameters.ContainsKey('Hours')) { $seconds = $Hours * 3600 }

if ($LogPath) {
    $LogPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LogPath)
} else {
    $folder = Join-Path $env:LOCALAPPDATA 'AFKLocker\observe'
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    $LogPath = Join-Path $folder ('observe-{0}.csv' -f [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss'))
}
if (Test-Path -LiteralPath $LogPath) { throw "The log file already exists, choose another: $LogPath" }

$remove = "Remove-Item -LiteralPath '$($LogPath.Replace("'", "''"))'"
Write-Host "Log file : $LogPath"
Write-Host "Delete it: $remove"
Write-Host ("Observing for up to {0}. Press Ctrl+C to stop early." -f [TimeSpan]::FromSeconds([math]::Round($seconds)))
Write-Host 'Nothing is locked or changed by this program.'

[AFKLocker.Observe.WindowsObserver]::Run($LogPath, $seconds, [bool]$Guided)

Write-Host ''
Write-Host "Log file : $LogPath"
Write-Host "Delete it: $remove"
