[CmdletBinding()]
param([string]$Version = '0.17.0', [switch]$SmallPayload)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'package-common.ps1')
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part release version.' }
$testDirectory = if ($SmallPayload) { 'installer-upgrade-small' } else { 'installer-upgrade' }
$sandbox = Assert-SafeArtifactPath (Join-Path $repo "artifacts/validation/$Version/$testDirectory") $repo
Reset-ArtifactDirectory $sandbox $repo
$profile = Join-Path $sandbox 'profile'
$hive = Join-Path $profile 'profile.hiv'
$previousRelease = Join-Path $repo 'artifacts/releases/0.16.0'
$previous = Join-Path $previousRelease 'MeetingAudioAgent-0.16.0-win-x64-Setup.exe'
$previousHash = (Get-FileHash -LiteralPath $previous -Algorithm SHA256).Hash.ToLowerInvariant()
if ((Get-Content -LiteralPath (Join-Path $previousRelease 'SHA256SUMS.txt') -Encoding UTF8) -cnotcontains
    "$previousHash  MeetingAudioAgent-0.16.0-win-x64-Setup.exe") { throw '0.16.0 installer fails its release checksum.' }

$compiler = & (Join-Path $PSScriptRoot 'initialize-build-tools.ps1')
$installer = Join-Path $sandbox 'upgrade-test-Setup.exe'
$payload = Join-Path $repo "artifacts/publish/$Version/win-x64"
$generated = Join-Path $repo "artifacts/packaging/$Version"
if ($SmallPayload) {
    $payload = Join-Path $repo 'artifacts/packaging-fixture/payload'
    $generated = Join-Path $repo 'artifacts/packaging-fixture/generated'
}
$files = @(Get-PackageFiles $payload)
$sizeKb = [Math]::Ceiling(($files | Measure-Object -Property bytes -Sum).Sum / 1024)
$previousNsisDir = $env:NSISDIR
try {
    $env:NSISDIR = Split-Path $compiler -Parent
    # The shipped setup is checked separately. Faster compression keeps this
    # private build focused on the same payload and normal upgrade sections.
    & $compiler /NOCONFIG /INPUTCHARSET UTF8 /V2 "/XSetCompressor /FINAL zlib" "/DRELEASE_VERSION=$Version" "/DPRODUCT_VERSION=$Version.0" `
        "/DPUBLISH_DIR=$payload" "/DGENERATED_DIR=$generated" "/DOUTPUT_FILE=$installer" "/DESTIMATED_KB=$sizeKb" `
        "/DUPGRADE_FIXTURE_ROOT=$profile" (Join-Path $repo 'packaging/installer.nsi')
    if ($LASTEXITCODE -ne 0) { throw 'Isolated upgrade installer compilation failed.' }
} finally { $env:NSISDIR = $previousNsisDir }

if (-not ('InstallerUpgradeFixture' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
public static class InstallerUpgradeFixture
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegLoadAppKey(string path, out SafeRegistryHandle handle,
        int access, int options, int reserved);
    public static RegistryKey Load(string path)
    {
        SafeRegistryHandle handle;
        int result = RegLoadAppKey(path, out handle, 0xF003F, 0, 0);
        if (result != 0) throw new Win32Exception(result);
        return RegistryKey.FromHandle(handle, RegistryView.Registry64);
    }
}
'@
}
$uninstallParent = 'Software\Microsoft\Windows\CurrentVersion\Uninstall'
$uninstallKey = "$uninstallParent\MeetingAudioAgent"
$runKey = 'Software\Microsoft\Windows\CurrentVersion\Run'
$approvalKey = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$legacyName = '录音助理'
$idPath = '.meeting-audio-agent-install'
$desktop = Join-Path $profile 'Desktop'
$programs = Join-Path $profile 'Start Menu/Programs'
$oldDesktop = Join-Path $desktop "$legacyName.lnk"
$oldStart = Join-Path $programs "$legacyName/$legacyName.lnk"
$oldUninstall = Join-Path $programs "$legacyName/卸载$legacyName.lnk"
$newDesktop = Join-Path $desktop 'Unmute.lnk'
$newStart = Join-Path $programs 'Unmute/Unmute.lnk'
$newUninstall = Join-Path $programs 'Unmute/卸载 Unmute.lnk'
$shell = New-Object -ComObject WScript.Shell

function Invoke-SilentInstaller([string]$Executable, [string]$Arguments) {
    $process = Start-Process -FilePath $Executable -ArgumentList $Arguments -PassThru -Wait -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "Installer exited with $($process.ExitCode): $Executable $Arguments" }
}

function New-Shortcut([string]$Path, [string]$Target) {
    New-Item -ItemType Directory -Path (Split-Path $Path -Parent) -Force | Out-Null
    $shortcut = $shell.CreateShortcut($Path)
    $shortcut.TargetPath = $Target
    $shortcut.Save()
}

function Assert-ShortcutTarget([string]$Path, [string]$Target) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf) -or $shell.CreateShortcut($Path).TargetPath -ine $Target) {
        throw "Shortcut target mismatch: $Path"
    }
}

$checks = foreach ($withShortcuts in @($true, $false)) {
    Reset-ArtifactDirectory $profile $repo
    $target = Join-Path $profile 'Custom Programs/MeetingAudioAgent'
    $alternate = Join-Path $profile 'Should not install here/MeetingAudioAgent'
    $app = Join-Path $target 'MeetingAudioAgent.App.exe'
    $uninstall = Join-Path $target 'Uninstall.exe'
    Invoke-SilentInstaller $previous ('/S /EXTRACTONLY /D=' + $target)
    if ((Get-Item -LiteralPath $app).VersionInfo.FileVersion -cne '0.16.0.0') { throw 'The seed is not the 0.16.0 payload.' }
    $identity = Get-Content -LiteralPath (Join-Path $target $idPath) -Raw
    if ($identity -cne 'MeetingAudioAgent.84052ead-cd21-481b-a9e0-9e0df58c80d7') { throw '0.16.0 identity mismatch.' }
    Write-Utf8File (Join-Path $target '.meeting-audio-agent-mode') '0'
    $data = Join-Path $profile 'LocalAppData/MeetingAudioAgent'
    New-Item -ItemType Directory -Path $data -Force | Out-Null
    $settings = Join-Path $data 'capture-settings.json'
    Write-Utf8File $settings '{"AutoRecordMeetings":false}'
    $settingsHash = (Get-FileHash -LiteralPath $settings).Hash
    $startupCommand = '"' + $app + '" --review-only'
    [byte[]]$startupApproval = @(3, 0, 0, 0, 96, 76, 155, 78, 230, 47, 220, 1)
    $registry = [InstallerUpgradeFixture]::Load($hive)
    try {
        $key = $registry.CreateSubKey($uninstallKey)
        try {
            $key.SetValue('DisplayName', $legacyName)
            $key.SetValue('DisplayVersion', '0.16.0')
            $key.SetValue('InstallLocation', $target)
        } finally { $key.Dispose() }
        if ($withShortcuts) {
            $key = $registry.CreateSubKey($runKey)
            try { $key.SetValue($legacyName, $startupCommand, 'ExpandString') } finally { $key.Dispose() }
            $key = $registry.CreateSubKey($approvalKey)
            try { $key.SetValue($legacyName, $startupApproval, 'Binary') } finally { $key.Dispose() }
        }
    } finally { $registry.Dispose() }
    if ($withShortcuts) {
        New-Shortcut $oldDesktop $app
        New-Shortcut $oldStart $app
        New-Shortcut $oldUninstall $uninstall
    }
    Invoke-SilentInstaller $installer ('/S /D=' + $alternate)
    if (Test-Path -LiteralPath $alternate) { throw 'Upgrade wrote a second install directory.' }
    $markers = @(Get-ChildItem -LiteralPath $profile -Filter $idPath -Recurse -File -Force)
    if ($markers.Count -ne 1 -or $markers[0].DirectoryName -ine $target -or
        (Get-Content -LiteralPath $markers[0].FullName -Raw) -cne $identity) { throw 'Install identity or location changed.' }
    foreach ($file in $files) {
        if ((Get-FileHash -LiteralPath (Join-Path $target $file.path)).Hash -ine $file.sha256) {
            throw "Updated payload mismatch: $($file.path)"
        }
    }
    if (-not $SmallPayload) {
        $appVersion = (Get-Item -LiteralPath $app).VersionInfo
        if ($appVersion.ProductName -cne 'Unmute' -or $appVersion.FileDescription -cne 'Unmute' -or $appVersion.FileVersion -cne "$Version.0") {
            throw 'Executable display name or version was not updated.'
        }
    }
    foreach ($path in @($oldDesktop, $oldStart, $oldUninstall)) {
        if (Test-Path -LiteralPath $path) { throw "Legacy shortcut remains: $path" }
    }
    if ($withShortcuts) {
        Assert-ShortcutTarget $newDesktop $app
        Assert-ShortcutTarget $newStart $app
        Assert-ShortcutTarget $newUninstall $uninstall
    } else {
        foreach ($path in @($newDesktop, $newStart, $newUninstall)) {
            if (Test-Path -LiteralPath $path) { throw "Upgrade added a shortcut the user skipped: $path" }
        }
    }
    $registry = [InstallerUpgradeFixture]::Load($hive)
    try {
        $parent = $registry.OpenSubKey($uninstallParent)
        try {
            if ($parent.SubKeyCount -ne 1 -or $parent.GetSubKeyNames()[0] -cne 'MeetingAudioAgent') {
                throw 'Upgrade introduced a second uninstall registration.'
            }
        } finally { $parent.Dispose() }
        $key = $registry.OpenSubKey($uninstallKey)
        try {
            if ($key.GetValue('DisplayName') -cne 'Unmute' -or $key.GetValue('DisplayVersion') -cne $Version -or
                $key.GetValue('InstallLocation') -ine $target) { throw 'Upgraded registration mismatch.' }
        } finally { $key.Dispose() }
        $key = $registry.OpenSubKey($runKey)
        if ($withShortcuts) {
            try {
                if ($null -eq $key -or $key.ValueCount -ne 1 -or $key.GetValueNames()[0] -cne 'Unmute' -or
                    $key.GetValueKind('Unmute') -ne 'ExpandString' -or
                    $key.GetValue('Unmute', $null, 'DoNotExpandEnvironmentNames') -cne $startupCommand) {
                    throw 'Startup display name, command or registry type mismatch.'
                }
            } finally { if ($null -ne $key) { $key.Dispose() } }
            $key = $registry.OpenSubKey($approvalKey)
            try {
                if ($key.ValueCount -ne 1 -or $key.GetValueNames()[0] -cne 'Unmute' -or
                    [Convert]::ToBase64String($key.GetValue('Unmute')) -cne [Convert]::ToBase64String($startupApproval)) {
                    throw 'Startup approval was not preserved.'
                }
            } finally { $key.Dispose() }
        } elseif ($null -ne $key) {
            try { if ($key.ValueCount -ne 0) { throw 'Upgrade enabled auto-start.' } } finally { $key.Dispose() }
        }
    } finally { $registry.Dispose() }
    if ((Get-FileHash -LiteralPath $settings).Hash -cne $settingsHash -or
        (Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json).AutoRecordMeetings -ne $false) {
        throw 'Synthetic legacy data changed or no longer reads.'
    }
    [ordered]@{
        shortcutsAndStartupPresent = $withShortcuts; installedCopies = 1; uninstallEntries = 1
        originalInstallPathReused = $true; legacyShortcutsRemoved = $true; shortcutChoicePreserved = $true
        originalDataReadableAndUnchanged = $true; startupChoiceAndCommandPreserved = $true
    }
}
$result = [ordered]@{
    source = '0.16.0'; sourceSetupSha256 = $previousHash; target = $Version; payloadFilesVerified = $files.Count
    fullReleasePayload = -not $SmallPayload; standardUpgradeSections = $true
    privateRegistryHive = $true; realProgramsInstallPerformed = $false; cases = @($checks)
}
$json = $result | ConvertTo-Json -Depth 5
Write-Utf8File (Join-Path $sandbox 'result.json') $json
Write-Output $json
