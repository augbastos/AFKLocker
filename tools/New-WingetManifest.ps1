<#
.SYNOPSIS
    Writes the winget manifests for a built AFKLocker setup file.

.DESCRIPTION
    Writes the version, installer and defaultLocale files for the winget
    community repository. It only writes files: it sends and installs nothing.

    After a release is published, submit the three files as a pull request to
    github.com/microsoft/winget-pkgs, under
    manifests/a/augbastos/AFKLocker/<version>/. Microsoft reviews it. Use
    the setup file of the release itself (or the files the release workflow
    keeps as the "winget-manifests" artifact): a local build has another hash.

.PARAMETER Setup
    Path to AFKLocker-<version>-setup.exe.

.PARAMETER OutputDirectory
    Where to write the files. Defaults to build\winget.

.EXAMPLE
    pwsh -File tools/New-WingetManifest.ps1 -Setup AFKLocker-<version>-setup.exe
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Setup,
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'build/winget' }

$installer = Get-Content (Join-Path $root 'installer/AFKLocker.iss') -Raw
function Get-Define([string] $Name) {
    if ($installer -notmatch "(?m)^#define $Name\s+`"([^`"]+)`"") { throw "AFKLocker.iss does not define $Name." }
    return $Matches[1]
}

$name = Get-Define 'AppName'
$version = Get-Define 'AppVersion'
$publisher = Get-Define 'AppPublisher'
$url = Get-Define 'AppUrl'
# "{{" is how Inno Setup writes one literal brace. Its uninstall key is the AppId followed by _is1.
if ($installer -notmatch '(?m)^AppId=\{(\{[0-9A-Fa-f-]+\})') { throw 'AFKLocker.iss has no GUID AppId.' }
$productCode = "$($Matches[1])_is1"
$license = (Get-Content (Join-Path $root 'LICENSE') -TotalCount 1) -replace ' License$', ''

$file = "$name-$version-setup.exe"
if ((Split-Path $Setup -Leaf) -ne $file) { throw "Expected $file (version $version), got $(Split-Path $Setup -Leaf)." }
$hash = (Get-FileHash -LiteralPath $Setup -Algorithm SHA256).Hash

$id = "$(($url -split '/')[-2]).$name"  # the GitHub account, as individual publishers do in winget
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

function Write-Manifest([string] $Suffix, [string] $Type, [string] $Body) {
    $schema = "# yaml-language-server: `$schema=https://aka.ms/winget-manifest.$Type.1.28.0.schema.json"
    $text = "$schema`nPackageIdentifier: $id`nPackageVersion: '$version'`n$Body`nManifestType: $Type`nManifestVersion: 1.28.0`n" -replace "`r", ''
    Set-Content -LiteralPath (Join-Path $OutputDirectory "$id$Suffix.yaml") -Value $text -NoNewline -Encoding utf8NoBOM
}

Write-Manifest '' 'version' 'DefaultLocale: en-US'

# /CURRENTUSER: the installer would otherwise be free to ask which kind of install to make.
Write-Manifest '.installer' 'installer' @"
InstallerType: inno
Scope: user
InstallerSwitches:
  Custom: /CURRENTUSER
ProductCode: '$productCode'
Installers:
- Architecture: neutral
  InstallerUrl: $url/releases/download/v$version/$file
  InstallerSha256: $hash
"@

Write-Manifest '.locale.en-US' 'defaultLocale' @"
PackageLocale: en-US
Publisher: $publisher
PublisherUrl: $url
PublisherSupportUrl: $url/issues
PackageName: $name
PackageUrl: $url
License: $license
LicenseUrl: $url/blob/v$version/LICENSE
ShortDescription: Lock your PC, close the lid and keep it running, with the screens off.
ReleaseNotesUrl: $url/releases/tag/v$version
"@

Write-Host "winget manifests for $id $version written to $OutputDirectory"
