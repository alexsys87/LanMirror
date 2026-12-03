# Writes the winget manifests of a release (installer, default locale en-US, locale ru-RU) for the MSI of
# the .NET 10 build. The result is the folder layout of microsoft/winget-pkgs:
#   <OutputDirectory>/manifests/a/alexsys87/LanMirror/<Version>/alexsys87.LanMirror*.yaml
# Submit it with "wingetcreate submit --token <PAT> <that folder>" (release.yml does it when WINGET_TOKEN is set).
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$MsiPath,
    [Parameter(Mandatory)][string]$InstallerUrl,
    [string]$OutputDirectory = 'artifacts/winget',
    [string]$PackageIdentifier = 'alexsys87.LanMirror',
    [string]$Repository = 'https://github.com/alexsys87/LanMirror',
    [string]$License = 'MIT',
    [string]$ReleaseDate = (Get-Date -AsUTC -Format 'yyyy-MM-dd')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$manifestVersion = '1.10.0'
$msi = (Resolve-Path -LiteralPath $MsiPath).Path
$sha256 = (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash

$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($msi, 0)
function Get-MsiProperty([string]$Name) {
    $view = $database.OpenView("SELECT ``Value`` FROM ``Property`` WHERE ``Property`` = '$Name'")
    try {
        [void]$view.Execute()
        $record = $view.Fetch()
        if ($null -eq $record) { throw "The MSI has no $Name property." }
        try { return $record.StringData(1) }
        finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) }
    } finally {
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
    }
}
try {
    $productCode = Get-MsiProperty 'ProductCode'
    $upgradeCode = Get-MsiProperty 'UpgradeCode'
    $productName = Get-MsiProperty 'ProductName'
    $manufacturer = Get-MsiProperty 'Manufacturer'
    $productVersion = Get-MsiProperty 'ProductVersion'
} finally {
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
}
if ($productVersion -ne $Version) { throw "The MSI version $productVersion does not match the package version $Version." }

$parts = $PackageIdentifier.Split('.', 2)
$folder = Join-Path $OutputDirectory "manifests/$($parts[0].Substring(0, 1).ToLowerInvariant())/$($parts[0])/$($parts[1])/$Version"
New-Item -ItemType Directory -Force -Path $folder | Out-Null

function Write-Manifest([string]$FileName, [string]$Schema, [string]$Body) {
    $text = "# yaml-language-server: `$schema=https://aka.ms/winget-manifest.$Schema.$manifestVersion.schema.json`n`n" + $Body.Trim() + "`n"
    [IO.File]::WriteAllText((Join-Path $folder $FileName), $text.Replace("`r`n", "`n"), [Text.UTF8Encoding]::new($false))
}

Write-Manifest "$PackageIdentifier.yaml" 'version' @"
PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: $manifestVersion
"@

Write-Manifest "$PackageIdentifier.installer.yaml" 'installer' @"
PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
InstallerType: wix
Scope: machine
InstallModes:
- interactive
- silent
- silentWithProgress
InstallerSwitches:
  InstallLocation: INSTALLFOLDER="<INSTALLPATH>"
UpgradeBehavior: install
ElevationRequirement: elevatesSelf
ReleaseDate: $ReleaseDate
Installers:
- Architecture: x64
  InstallerUrl: $InstallerUrl
  InstallerSha256: $sha256
  ProductCode: '$productCode'
  AppsAndFeaturesEntries:
  - DisplayName: $productName
    Publisher: $manufacturer
    DisplayVersion: $Version
    ProductCode: '$productCode'
    UpgradeCode: '$upgradeCode'
ManifestType: installer
ManifestVersion: $manifestVersion
"@

Write-Manifest "$PackageIdentifier.locale.en-US.yaml" 'defaultLocale' @"
PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
PackageLocale: en-US
Publisher: alexsys87
PublisherUrl: https://github.com/alexsys87
PublisherSupportUrl: $Repository/issues
Author: alexsys87
PackageName: LanMirror
PackageUrl: $Repository
License: $License
LicenseUrl: $Repository/blob/main/LICENSE
Copyright: Copyright (c) 2026 alexsys87
ShortDescription: Share files and folders over HTTP and FTP from Windows, like a Linux mirror.
Description: |-
  LanMirror publishes files and folders of your PC to the local network over HTTP and FTP.
  The browser shows an "Index of /" page like the mirrors of Linux distributions, with resumable downloads,
  ZIP of whole folders (also over 4 GB), optional password, speed limits and a read-only FTP server.
Moniker: lanmirror
Tags:
- file-sharing
- file-server
- ftp
- ftp-server
- http-server
- lan
- mirror
- wpf
ReleaseNotesUrl: $Repository/releases/tag/v$Version
ManifestType: defaultLocale
ManifestVersion: $manifestVersion
"@

Write-Manifest "$PackageIdentifier.locale.ru-RU.yaml" 'locale' @"
PackageIdentifier: $PackageIdentifier
PackageVersion: $Version
PackageLocale: ru-RU
Publisher: alexsys87
PackageName: LanMirror
License: $License
LicenseUrl: $Repository/blob/main/LICENSE
ShortDescription: Раздача файлов и папок по HTTP и FTP с компьютера на Windows, как зеркало Linux.
Description: |-
  LanMirror открывает доступ к файлам и папкам компьютера в локальной сети по HTTP и FTP.
  В браузере видна страница «Index of /», как на зеркалах дистрибутивов Linux: докачка, ZIP целой папки
  (в том числе больше 4 ГБ), необязательный пароль, ограничение скорости и FTP-сервер только для чтения.
Tags:
- ftp
- http
- зеркало
- локальная-сеть
- раздача-файлов
ReleaseNotesUrl: $Repository/releases/tag/v$Version
ManifestType: locale
ManifestVersion: $manifestVersion
"@

Write-Host "winget manifests for $PackageIdentifier $Version ($productCode) written to $folder"
Get-ChildItem -LiteralPath $folder | ForEach-Object { Write-Host "--- $($_.Name)"; Get-Content -LiteralPath $_.FullName | Write-Host }
