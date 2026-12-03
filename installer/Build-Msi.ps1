# Builds a self-contained x64 MSI from a published LanMirror directory.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][ValidateSet('8', '10')][string]$DotNetMajor,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$ProductVersion = '0.1.0',
    [string]$WixPath = 'wix',
    [string]$OutputPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$version = [version]$ProductVersion
if ($version.Major -gt 255 -or $version.Minor -gt 255 -or $version.Build -gt 65535) {
    throw 'MSI version limits: major/minor <= 255, build <= 65535.'
}
$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
if (-not (Test-Path -LiteralPath (Join-Path $publish 'LanMirror.exe') -PathType Leaf)) {
    throw 'The publish directory must contain LanMirror.exe.'
}
if (-not $OutputPath) { $OutputPath = "artifacts/LanMirror-net$DotNetMajor-win-x64.msi" }
$output = [IO.Path]::GetFullPath($OutputPath)
$outputDirectory = Split-Path -Parent $output
New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null
$wxsPath = Join-Path $outputDirectory "LanMirror-net$DotNetMajor.wxs"
$upgradeCodes = @{
    '8' = '{6B1E3C52-8F0A-4D7E-9C41-2A5D7B3E9F18}'
    '10' = '{D4A8F2E7-3B65-4C19-8E2A-7F1C9B5D6A03}'
}
$ns = 'http://wixtoolset.org/schemas/v4/wxs'
$uiNs = 'http://wixtoolset.org/schemas/v4/wxs/ui'
$doc = [xml]"<Wix xmlns='$ns' xmlns:ui='$uiNs'/>"
function Add-Element($Parent, [string]$Name, [hashtable]$Attributes = @{}) {
    $node = $doc.CreateElement($Name, $ns)
    foreach ($key in $Attributes.Keys) { $node.SetAttribute($key, [string]$Attributes[$key]) }
    [void]$Parent.AppendChild($node)
    return $node
}
function Get-StableId([string]$Prefix, [string]$RelativePath) {
    $bytes = [Text.Encoding]::UTF8.GetBytes("net${DotNetMajor}/$($RelativePath.ToLowerInvariant())")
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    return "$Prefix$hash"
}
$package = Add-Element $doc.DocumentElement 'Package' @{
    Name = "LanMirror (.NET $DotNetMajor)"; Manufacturer = 'LanMirror'; Version = $ProductVersion
    UpgradeCode = $upgradeCodes[$DotNetMajor]; Scope = 'perMachine'; Language = '1033'
}
# A pre-release and its final release share the MSI version (see release.yml): let one replace the other.
[void](Add-Element $package 'MajorUpgrade' @{
    DowngradeErrorMessage = 'A newer version of this LanMirror variant is already installed.'; AllowSameVersionUpgrades = 'yes'
})
[void](Add-Element $package 'MediaTemplate' @{ EmbedCab = 'yes' })
[void](Add-Element $package 'Icon' @{ Id = 'LanMirror.exe'; SourceFile = (Join-Path $PSScriptRoot '../src/LanMirror/Assets/app.ico') })
[void](Add-Element $package 'Property' @{ Id = 'ARPPRODUCTICON'; Value = 'LanMirror.exe' })
$wixUi = $doc.CreateElement('ui', 'WixUI', $uiNs)
$wixUi.SetAttribute('Id', 'WixUI_InstallDir')
$wixUi.SetAttribute('InstallDirectory', 'INSTALLFOLDER')
[void]$package.AppendChild($wixUi)
[void](Add-Element $package 'UIRef' @{ Id = 'WixUI_ErrorProgressText' })
# The repository has no product EULA. Skip WiX's placeholder license page.
# For NewDialog events Windows Installer uses the last matching event.
$ui = Add-Element $package 'UI'
[void](Add-Element $ui 'Publish' @{
    Dialog = 'WelcomeDlg'; Control = 'Next'; Event = 'NewDialog'; Value = 'InstallDirDlg'
    Order = '3'; Condition = 'NOT Installed'
})
[void](Add-Element $ui 'Publish' @{
    Dialog = 'InstallDirDlg'; Control = 'Back'; Event = 'NewDialog'; Value = 'WelcomeDlg'
    Order = '3'; Condition = '1'
})
$programFiles = Add-Element $package 'StandardDirectory' @{ Id = 'ProgramFiles64Folder' }
$install = Add-Element $programFiles 'Directory' @{ Id = 'INSTALLFOLDER'; Name = "LanMirror-net$DotNetMajor" }
$menu = Add-Element $package 'StandardDirectory' @{ Id = 'ProgramMenuFolder' }
$appMenu = Add-Element $menu 'Directory' @{ Id = 'ApplicationProgramsFolder'; Name = "LanMirror (.NET $DotNetMajor)" }
$desktop = Add-Element $package 'StandardDirectory' @{ Id = 'DesktopFolder' }
$feature = Add-Element $package 'Feature' @{ Id = 'MainFeature'; Title = 'LanMirror'; Level = '1' }
$directories = @{ '' = $install }
function Get-DirectoryNode([string]$RelativePath) {
    if ($directories.ContainsKey($RelativePath)) { return $directories[$RelativePath] }
    $parentPath = [IO.Path]::GetDirectoryName($RelativePath)
    if (-not $parentPath) { $parentPath = '' }
    $parentNode = Get-DirectoryNode $parentPath
    $node = Add-Element $parentNode 'Directory' @{
        Id = (Get-StableId 'D' $RelativePath); Name = [IO.Path]::GetFileName($RelativePath)
    }
    $directories[$RelativePath] = $node
    return $node
}
foreach ($file in (Get-ChildItem -LiteralPath $publish -File -Recurse | Sort-Object FullName)) {
    $relative = [IO.Path]::GetRelativePath($publish, $file.FullName)
    $parentPath = [IO.Path]::GetDirectoryName($relative)
    if (-not $parentPath) { $parentPath = '' }
    $parentNode = Get-DirectoryNode $parentPath
    $componentId = Get-StableId 'C' $relative
    $component = Add-Element $parentNode 'Component' @{ Id = $componentId; Guid = '*'; Bitness = 'always64' }
    $fileNode = Add-Element $component 'File' @{
        Id = (Get-StableId 'F' $relative); Source = $file.FullName; KeyPath = 'yes'
    }
    # The Start menu shortcut is authored below with an explicit exe target and icon index.
    [void](Add-Element $feature 'ComponentRef' @{ Id = $componentId })
}
# The program reads this value to tell that it was installed by the MSI and updates itself from the
# MSI of a newer release (UpdateService.BuildVariant).
$registryComponent = Add-Element $install 'Component' @{ Id = 'InstallFolderRegistry'; Guid = '*'; Bitness = 'always64' }
[void](Add-Element $registryComponent 'RegistryValue' @{
    Root = 'HKLM'; Key = "Software\LanMirror\Installer\net$DotNetMajor"; Name = 'InstallFolder'
    Type = 'string'; Value = '[INSTALLFOLDER]'; KeyPath = 'yes'
})
[void](Add-Element $feature 'ComponentRef' @{ Id = 'InstallFolderRegistry' })
$menuComponent = Add-Element $appMenu 'Component' @{ Id = 'MenuCleanup'; Guid = '*'; Bitness = 'always64' }
[void](Add-Element $menuComponent 'Shortcut' @{
    Id = 'StartMenuShortcut'; Name = "LanMirror (.NET $DotNetMajor)"
    Target = '[INSTALLFOLDER]LanMirror.exe'; WorkingDirectory = 'INSTALLFOLDER'
    Icon = 'LanMirror.exe'; IconIndex = '0'; Advertise = 'no'
})
[void](Add-Element $menuComponent 'RemoveFolder' @{ Id = 'RemoveAppMenu'; On = 'uninstall' })
[void](Add-Element $menuComponent 'RegistryValue' @{
    Root = 'HKCU'; Key = "Software\LanMirror\Installer\net$DotNetMajor"; Name = 'Installed'
    Type = 'integer'; Value = '1'; KeyPath = 'yes'
})
[void](Add-Element $feature 'ComponentRef' @{ Id = 'MenuCleanup' })
$desktopComponent = Add-Element $desktop 'Component' @{ Id = 'DesktopShortcutComponent'; Guid = '*'; Bitness = 'always64' }
[void](Add-Element $desktopComponent 'Shortcut' @{
    Id = 'DesktopShortcut'; Name = "LanMirror (.NET $DotNetMajor)"
    Target = '[INSTALLFOLDER]LanMirror.exe'; WorkingDirectory = 'INSTALLFOLDER'
    Icon = 'LanMirror.exe'; IconIndex = '0'; Advertise = 'no'
})
[void](Add-Element $desktopComponent 'RegistryValue' @{
    Root = 'HKCU'; Key = "Software\LanMirror\Installer\net$DotNetMajor"; Name = 'DesktopShortcutInstalled'
    Type = 'integer'; Value = '1'; KeyPath = 'yes'
})
[void](Add-Element $feature 'ComponentRef' @{ Id = 'DesktopShortcutComponent' })
$doc.Save($wxsPath)
& $WixPath build $wxsPath -arch x64 -ext WixToolset.UI.wixext -culture en-US -o $output
if ($LASTEXITCODE -ne 0) { throw "WiX build failed with exit code $LASTEXITCODE." }
if (-not (Test-Path -LiteralPath $output -PathType Leaf)) { throw 'WiX did not create an MSI.' }
Write-Host "Created $output"
