[CmdletBinding()]
param([string]$Version = '', [switch]$VersionedPublish)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'package-common.ps1')
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not $Version) {
    $props = [xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\Directory.Build.props') -Raw)
    $Version = [string]$props.Project.PropertyGroup.Version
}
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw 'Version must have three or four numeric parts.' }
$publishRelative = if ($VersionedPublish) { "artifacts/publish/$Version/win-x64" } else { 'artifacts/publish/win-x64' }
$publish = Assert-SafeArtifactPath (Join-Path $repo $publishRelative) $repo
$release = Assert-SafeArtifactPath (Join-Path $repo "artifacts/releases/$Version") $repo
$files = @(Assert-PackageContent $publish)
if ((Get-FileHash -LiteralPath (Join-Path $publish 'components.json') -Algorithm SHA256).Hash -ne
    (Get-FileHash -LiteralPath (Join-Path $repo 'assets/components.json') -Algorithm SHA256).Hash) { throw 'Published FFmpeg pin differs from the fixed repository manifest.' }
$manifest = Get-Content -LiteralPath (Join-Path $publish 'package-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.ffmpegBundled -ne $true -or $manifest.selfContained -ne $true) { throw 'Release must bundle FFmpeg and the .NET runtime.' }
$releaseManifest = Get-Content -LiteralPath (Join-Path $release 'release-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($releaseManifest.ffmpegBundled -ne $true -or $releaseManifest.selfContained -ne $true) { throw 'Release metadata disagrees with bundled components.' }
$indexedFiles = @($files | Where-Object { $_.path -notin @('package-manifest.json', 'SHA256SUMS.txt') })
if ($indexedFiles.Count -ne $manifest.files.Count) { throw 'Payload manifest file count mismatch.' }
foreach ($file in $manifest.files) {
    $actual = $indexedFiles | Where-Object { $_.path -eq $file.path }
    if (-not $actual -or $actual.bytes -ne $file.bytes -or $actual.sha256 -ne $file.sha256) { throw "Payload manifest mismatch: $($file.path)" }
}
foreach ($directory in @($publish, $release)) {
    $allFiles = @(Get-PackageFiles $directory | Where-Object { $_.path -ne 'SHA256SUMS.txt' })
    $checksums = @(Get-Content -LiteralPath (Join-Path $directory 'SHA256SUMS.txt') -Encoding UTF8)
    if ($allFiles.Count -ne $checksums.Count) { throw "Checksum list count mismatch: $directory" }
    foreach ($file in $allFiles) {
        if (-not ($checksums -ccontains "$($file.sha256)  $($file.path)")) { throw "Checksum mismatch: $($file.path)" }
    }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$filePrefix = Get-ReleaseFilePrefix $Version
$zipPath = Join-Path $release "$filePrefix-portable.zip"
if ([version]$Version -ge [version]'0.17.0') {
    if ($manifest.displayName -cne 'Unmute' -or $manifest.product -cne 'MeetingAudioAgent' -or $manifest.version -cne $Version) {
        throw 'Package identity or display metadata mismatch.'
    }
    $appVersion = (Get-Item -LiteralPath (Join-Path $publish 'MeetingAudioAgent.App.exe')).VersionInfo
    $expectedFileVersion = [version]$Version
    if ($expectedFileVersion.Revision -lt 0) { $expectedFileVersion = [version]"$Version.0" }
    if ($appVersion.ProductName -cne 'Unmute' -or $appVersion.FileDescription -cne 'Unmute' -or
        [version]$appVersion.FileVersion -ne $expectedFileVersion) {
        throw 'Application executable product or version metadata mismatch.'
    }
    $setup = Join-Path $release "$filePrefix-Setup.exe"
    if (Test-Path -LiteralPath $setup -PathType Leaf) {
        $setupVersion = (Get-Item -LiteralPath $setup).VersionInfo
        if ($setupVersion.ProductName -cne 'Unmute' -or $setupVersion.ProductVersion -cne $Version) {
            throw 'Installer product or version metadata mismatch.'
        }
    }
}
$zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    if ($zip.Entries.Count -ne $files.Count) { throw 'Portable ZIP file count mismatch.' }
    foreach ($file in $files) {
        $entry = $zip.GetEntry($file.path)
        if (-not $entry -or $entry.Length -ne $file.bytes) { throw "Portable ZIP member mismatch: $($file.path)" }
        $stream = $entry.Open()
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
        finally { $sha.Dispose(); $stream.Dispose() }
        if ($actual -ne $file.sha256) { throw "Portable ZIP hash mismatch: $($file.path)" }
    }
} finally { $zip.Dispose() }
Write-Output "Verified $($files.Count) payload files, portable ZIP, and release SHA-256 indexes."
