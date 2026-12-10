[CmdletBinding()]
param(
    [string]$Version = '',
    [string]$DotnetPath,
    [string]$NsisCompiler,
    [string]$FfmpegBinaryPath,
    [switch]$SkipPublish,
    [switch]$SkipInstaller,
    [switch]$VersionedPublish,
    [switch]$LegacyWindows10
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'package-common.ps1')
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not $Version) {
    $props = [xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\Directory.Build.props') -Raw)
    $Version = [string]$props.Project.PropertyGroup.Version
}
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw 'Version must have three or four numeric parts.' }
$versionParts = @($Version.Split('.'))
while ($versionParts.Count -lt 4) { $versionParts += '0' }
$productVersion = $versionParts -join '.'
$publishRelative = if ($VersionedPublish) { "artifacts/publish/$Version/win-x64" } else { 'artifacts/publish/win-x64' }
$publish = Assert-SafeArtifactPath (Join-Path $repo $publishRelative) $repo
$release = Assert-SafeArtifactPath (Join-Path $repo "artifacts/releases/$Version") $repo
$generated = Assert-SafeArtifactPath (Join-Path $repo "artifacts/packaging/$Version") $repo
# Resolve before resetting publish. Only the exact pinned component can enter a release.
$ffmpegPayload = Resolve-FfmpegPayload $repo $FfmpegBinaryPath
$ffmpegPin = Get-FfmpegPin (Join-Path $repo 'assets/components.json')
$ffmpegSources = @(Get-FfmpegSourceFiles (Assert-SafeArtifactPath (Join-Path $repo 'artifacts/ffmpeg-build/sourcekit') $repo) $ffmpegPin)
$lamePin = (Get-Content -LiteralPath (Join-Path $repo 'assets/components.json') -Raw | ConvertFrom-Json).lame
$lameSource = Assert-SafeArtifactPath (Join-Path $repo 'artifacts/capture-components/lame-3.100.tar.gz') $repo
if (-not (Test-Path -LiteralPath $lameSource -PathType Leaf)) {
    New-Item -ItemType Directory -Path (Split-Path $lameSource -Parent) -Force | Out-Null
    $partial = "$lameSource.$([Guid]::NewGuid().ToString('N')).tmp"
    try {
        Invoke-WebRequest -Uri $lamePin.sourceArchiveUrl -OutFile $partial -TimeoutSec 60
        if ((Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ine $lamePin.sourceArchiveSha256) { throw 'LAME source checksum mismatch.' }
        Move-Item -LiteralPath $partial -Destination $lameSource -Force
    } finally {
        if (Test-Path -LiteralPath $partial -PathType Leaf) { Remove-Item -LiteralPath $partial -Force }
    }
}
if ((Get-FileHash -LiteralPath $lameSource -Algorithm SHA256).Hash -ine $lamePin.sourceArchiveSha256) { throw 'LAME source checksum mismatch.' }

if (-not $SkipPublish) {
    if (-not $DotnetPath) {
        $pinned = Join-Path $env:LOCALAPPDATA 'MeetingAudioAgent.BuildTools/dotnet-10.0.404/dotnet.exe'
        if (Test-Path -LiteralPath $pinned) { $DotnetPath = $pinned }
        else { $DotnetPath = (Get-Command dotnet.exe -ErrorAction Stop).Source }
    }
    Reset-ArtifactDirectory $publish $repo
    $appHostOptions = @()
    if ($LegacyWindows10) {
        # AppHost creation is incremental. Keep its intermediate files separate from the standard build.
        $legacyArtifacts = Assert-SafeArtifactPath (Join-Path $repo "artifacts/build/legacy-windows10/$Version") $repo
        $appHostOptions += @('-p:CETCompat=false', '--artifacts-path', $legacyArtifacts)
    }
    & $DotnetPath publish (Join-Path $repo 'src/MeetingAudioAgent.App/MeetingAudioAgent.App.csproj') `
        -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishTrimmed=false -p:PublishReadyToRun=true `
        -p:DebugType=None -p:DebugSymbols=false "-p:Version=$Version" -o $publish @appHostOptions
    if ($LASTEXITCODE -ne 0) { throw 'Application publish failed.' }
} elseif (-not (Test-Path -LiteralPath $publish -PathType Container)) { throw 'No existing publish directory. Remove -SkipPublish.' }

# Copy only explicit distributable inputs; never copy the workspace or user data.
$modelDirectory = Join-Path $publish 'assets/models'
New-Item -ItemType Directory -Path $modelDirectory -Force | Out-Null
foreach ($name in @('3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx', 'model-manifest.json', 'silero_vad.onnx')) {
    Copy-Item -LiteralPath (Join-Path $repo "assets/models/$name") -Destination $modelDirectory -Force
}
Copy-Item -LiteralPath (Join-Path $repo 'assets/components.json') -Destination (Join-Path $publish 'components.json') -Force
$legacyEncoder = Join-Path $publish 'libmp3lame.32.dll'
if (Test-Path -LiteralPath $legacyEncoder -PathType Leaf) { Remove-Item -LiteralPath $legacyEncoder -Force }
$lameSourcesDirectory = Join-Path $publish 'sources/lame'
New-Item -ItemType Directory -Path $lameSourcesDirectory -Force | Out-Null
Copy-Item -LiteralPath $lameSource -Destination $lameSourcesDirectory -Force
$ffmpegDestination = Join-Path $publish $ffmpegPin.bundledPath
New-Item -ItemType Directory -Path (Split-Path $ffmpegDestination -Parent) -Force | Out-Null
Copy-Item -LiteralPath $ffmpegPayload -Destination $ffmpegDestination -Force
[void](Assert-FfmpegFile $ffmpegDestination $ffmpegPin)
foreach ($source in $ffmpegSources) {
    $destination = Join-Path $publish "sources/ffmpeg/$($source.path)"
    New-Item -ItemType Directory -Path (Split-Path $destination -Parent) -Force | Out-Null
    Copy-Item -LiteralPath $source.source -Destination $destination -Force
}
Copy-Item -LiteralPath (Join-Path $repo 'assets/package-versions.json') -Destination (Join-Path $publish 'package-versions.json') -Force
Copy-Item -LiteralPath (Join-Path $repo 'THIRD-PARTY-NOTICES.md') -Destination $publish -Force
foreach ($name in @('使用说明.md', '数据与隐私.md')) { Copy-Item -LiteralPath (Join-Path $repo "docs/$name") -Destination $publish -Force }
$licenses = Join-Path $repo 'assets/licenses'
if (-not (Test-Path -LiteralPath $licenses -PathType Container)) { throw 'assets/licenses must be collected before release.' }
Get-ChildItem -LiteralPath $licenses -Recurse -Force | ForEach-Object {
    if ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "License link is not allowed: $($_.FullName)" }
}
Copy-Item -LiteralPath $licenses -Destination $publish -Recurse -Force
Copy-Item -LiteralPath (Join-Path $repo 'packaging/build-tools.lock.json') -Destination $publish -Force
if (-not $SkipInstaller) {
    if (-not $NsisCompiler) { $NsisCompiler = & (Join-Path $PSScriptRoot 'initialize-build-tools.ps1') }
    $NsisCompiler = [IO.Path]::GetFullPath($NsisCompiler)
    if (-not (Test-Path -LiteralPath $NsisCompiler -PathType Leaf)) { throw 'Portable NSIS compiler absent.' }
    $nsisLicense = Join-Path (Split-Path (Split-Path $NsisCompiler -Parent) -Parent) 'LICENSE'
    Copy-Item -LiteralPath $nsisLicense -Destination (Join-Path $publish 'licenses/NSIS-LICENSE.txt') -Force
}

# Remove only regenerated metadata files before collecting this release's index.
foreach ($name in @('package-manifest.json', 'SHA256SUMS.txt')) {
    $metadata = Join-Path $publish $name
    if (Test-Path -LiteralPath $metadata) { Remove-Item -LiteralPath $metadata -Force }
}
$files = @(Assert-PackageContent $publish)
$manifest = [ordered]@{
    schemaVersion = 1; product = 'MeetingAudioAgent'; displayName = 'Unmute'; version = $Version
    runtimeIdentifier = 'win-x64'; selfContained = $true; ffmpegBundled = $true
    generatedUtc = [DateTime]::UtcNow.ToString('o'); files = $files
}
Write-Utf8File (Join-Path $publish 'package-manifest.json') ($manifest | ConvertTo-Json -Depth 8)
$checksumFiles = @(Get-PackageFiles $publish)
Write-Utf8File (Join-Path $publish 'SHA256SUMS.txt') (($checksumFiles | ForEach-Object { "$($_.sha256)  $($_.path)" }) -join "`n")
$payloadFiles = @(Get-PackageFiles $publish)
Reset-ArtifactDirectory $release $repo
Reset-ArtifactDirectory $generated $repo

function ConvertTo-NsisString([string]$Value) {
    if ($Value -match '[\r\n]') { throw 'Newline in package path.' }
    return $Value.Replace('$', '$$').Replace('"', '$\"')
}
$installLines = New-Object 'System.Collections.Generic.List[string]'
$guardLines = New-Object 'System.Collections.Generic.List[string]'
$uninstallGuardLines = New-Object 'System.Collections.Generic.List[string]'
$uninstallLines = New-Object 'System.Collections.Generic.List[string]'
$directories = New-Object 'System.Collections.Generic.HashSet[string]'
foreach ($file in $payloadFiles) {
    $relative = $file.path.Replace('/', '\')
    $escaped = ConvertTo-NsisString $relative
    $parent = [IO.Path]::GetDirectoryName($relative)
    $outputDirectory = '$INSTDIR'
    if ($parent) { $outputDirectory += '\' + (ConvertTo-NsisString $parent) }
    $installLines.Add('SetOutPath "' + $outputDirectory + '"')
    $installLines.Add('ClearErrors')
    $installLines.Add('File "${PUBLISH_DIR}\' + $escaped + '"')
    $installLines.Add('IfErrors 0 +2')
    $installLines.Add('IntOp $FailedWrites $FailedWrites + 1')
    $guardLines.Add('Push "$INSTDIR\' + $escaped + '"')
    $guardLines.Add('Call GuardPath')
    $uninstallGuardLines.Add('Push "$INSTDIR\' + $escaped + '"')
    $uninstallGuardLines.Add('Call un.GuardPath')
    $uninstallLines.Add('ClearErrors')
    $uninstallLines.Add('Delete "$INSTDIR\' + $escaped + '"')
    $uninstallLines.Add('IfErrors 0 +2')
    $uninstallLines.Add('IntOp $FailedDeletes $FailedDeletes + 1')
    while ($parent) {
        [void]$directories.Add($parent)
        $parent = [IO.Path]::GetDirectoryName($parent)
    }
}
foreach ($directory in @($directories | Sort-Object { $_.Length } -Descending)) {
    $uninstallLines.Add('RMDir "$INSTDIR\' + (ConvertTo-NsisString $directory) + '"')
}
Write-Utf8File (Join-Path $generated 'payload-install.nsh') ($installLines -join "`n")
Write-Utf8File (Join-Path $generated 'payload-guard.nsh') ($guardLines -join "`n")
Write-Utf8File (Join-Path $generated 'payload-uninstall-guard.nsh') ($uninstallGuardLines -join "`n")
Write-Utf8File (Join-Path $generated 'payload-uninstall.nsh') ($uninstallLines -join "`n")
Copy-Item -LiteralPath (Join-Path $publish 'package-manifest.json') -Destination $release -Force

$filePrefix = Get-ReleaseFilePrefix $Version
$zip = Join-Path $release "$filePrefix-portable.zip"
New-PortableArchive $publish $zip $repo
if (-not $SkipInstaller) {
    $installer = Join-Path $release "$filePrefix-Setup.exe"
    $installerDefines = @()
    if ([version]$Version -ge [version]'0.26.0') {
        $bootstrapper = Assert-SafeArtifactPath (Join-Path $repo 'artifacts/component-cache/webview2/MicrosoftEdgeWebview2Setup.exe') $repo
        $bootstrapperSha = 'FC2972DA71D43E0C57B8D85A5CB9B200ED221F723CF43052D08CA722EB0BB22E'
        if (-not (Test-Path -LiteralPath $bootstrapper -PathType Leaf)) {
            New-Item -ItemType Directory -Path (Split-Path $bootstrapper -Parent) -Force | Out-Null
            $partial = "$bootstrapper.$([Guid]::NewGuid().ToString('N')).tmp"
            try {
                $url = 'https://msedge.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/cc1101bc-3d8a-4c67-8678-b753ccdc08ad/MicrosoftEdgeWebview2Setup.exe'
                Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $partial -TimeoutSec 60
                if ((Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ne $bootstrapperSha) { throw 'WebView2 bootstrapper checksum mismatch.' }
                Move-Item -LiteralPath $partial -Destination $bootstrapper -Force
            } finally {
                if (Test-Path -LiteralPath $partial -PathType Leaf) { Remove-Item -LiteralPath $partial -Force }
            }
        }
        if ((Get-FileHash -LiteralPath $bootstrapper -Algorithm SHA256).Hash -ne $bootstrapperSha) { throw 'WebView2 bootstrapper checksum mismatch.' }
        $installerDefines += "/DWEBVIEW2_BOOTSTRAPPER=$bootstrapper"
    }
    $previousNsisDir = $env:NSISDIR
    try {
        $env:NSISDIR = Split-Path $NsisCompiler -Parent
        $sizeKb = [Math]::Ceiling(($payloadFiles | Measure-Object -Property bytes -Sum).Sum / 1024)
        & $NsisCompiler /NOCONFIG /INPUTCHARSET UTF8 /V2 "/DRELEASE_VERSION=$Version" "/DPRODUCT_VERSION=$productVersion" `
            "/DPUBLISH_DIR=$publish" "/DGENERATED_DIR=$generated" "/DOUTPUT_FILE=$installer" "/DESTIMATED_KB=$sizeKb" @installerDefines `
            (Join-Path $repo 'packaging/installer.nsi')
        if ($LASTEXITCODE -ne 0) { throw 'NSIS compilation failed.' }
    } finally { $env:NSISDIR = $previousNsisDir }
}
Write-ReleaseIndexes $release $Version $repo
& (Join-Path $PSScriptRoot 'verify-release.ps1') -Version $Version -VersionedPublish:$VersionedPublish
Write-Host "Release ready: $release"
