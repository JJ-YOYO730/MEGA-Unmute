$ErrorActionPreference = 'Stop'

function Assert-SafeArtifactPath([string]$Path, [string]$RepositoryRoot) {
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
    $allowed = [IO.Path]::GetFullPath((Join-Path $RepositoryRoot 'artifacts')).TrimEnd('\', '/') + '\'
    if (-not $full.StartsWith($allowed, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Artifact operation must stay below $allowed : $full"
    }
    $cursor = $full
    while ($cursor) {
        if (Test-Path -LiteralPath $cursor) {
            $item = Get-Item -LiteralPath $cursor -Force
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point is not allowed: $cursor" }
        }
        $parent = [IO.Path]::GetDirectoryName($cursor)
        if ($parent -eq $cursor) { break }
        $cursor = $parent
    }
    return $full
}

function Reset-ArtifactDirectory([string]$Path, [string]$RepositoryRoot) {
    $full = Assert-SafeArtifactPath $Path $RepositoryRoot
    if (Test-Path -LiteralPath $full) { Remove-Item -LiteralPath $full -Recurse -Force }
    New-Item -ItemType Directory -Path $full -Force | Out-Null
}

function Write-Utf8File([string]$Path, [string]$Content) {
    [IO.File]::WriteAllText($Path, $Content, (New-Object Text.UTF8Encoding($false)))
}

function Get-ReleaseFilePrefix([string]$Version) {
    if ([version]$Version -ge [version]'0.17.0') { return "Unmute-$Version-win-x64" }
    return "MeetingAudioAgent-$Version-win-x64"
}

function Get-FfmpegPin([string]$ManifestPath) {
    $pin = (Get-Content -LiteralPath $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json).ffmpeg
    if ($pin.fileSha256 -notmatch '^[0-9a-f]{64}$' -or $pin.fileBytes -le 0 -or
        $pin.targetName -ne 'ffmpeg.exe' -or $pin.bundledPath -ne 'components/ffmpeg/ffmpeg.exe' -or
        $pin.license -ne 'LGPL-2.1-or-later') {
        throw 'Invalid fixed FFmpeg manifest.'
    }
    $sourceNames = @($pin.sourceFiles | ForEach-Object { $_.path })
    foreach ($required in @('ffmpeg-9.0.2.tar.xz', 'build-bundled-ffmpeg.ps1', 'BUILD-INFO.txt', 'SOURCE-INFO.md', 'CONFIGURE-RECORD.txt', 'COPYING.LGPLv2.1', 'LICENSE.md')) {
        if ($sourceNames -cnotcontains $required) { throw "Required fixed FFmpeg source-kit index absent: $required" }
    }
    $sourceArchive = @($pin.sourceFiles | Where-Object { $_.path -ceq 'ffmpeg-9.0.2.tar.xz' })
    if ($sourceArchive.Count -ne 1 -or $sourceArchive[0].sha256 -ne $pin.sourceArchiveSha256 -or
        $sourceArchive[0].bytes -ne $pin.sourceArchiveBytes) { throw 'Fixed FFmpeg source archive metadata disagrees with the source-kit index.' }
    return $pin
}

function Assert-FfmpegFile([string]$Path, $Pin) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "FFmpeg file must be a regular file: $Path" }
    if ($item.Length -gt 200MB -or $item.Length -ne $Pin.fileBytes -or
        (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() -ne $Pin.fileSha256) {
        throw "Fixed FFmpeg SHA-256 or size mismatch: $Path"
    }
    return $item.FullName
}

function Resolve-FfmpegPayload([string]$RepositoryRoot, [string]$BinaryPath) {
    $pin = Get-FfmpegPin (Join-Path $RepositoryRoot 'assets/components.json')
    $cache = Assert-SafeArtifactPath (Join-Path $RepositoryRoot "artifacts/component-cache/ffmpeg-$($pin.version)-$($pin.fileSha256.Substring(0, 12))") $RepositoryRoot
    New-Item -ItemType Directory -Path $cache -Force | Out-Null
    $cachedExe = Join-Path $cache 'ffmpeg.exe'
    # Only explicit build inputs are inspected. Never traverse a user's data or PATH.
    $candidates = @()
    if ($BinaryPath) {
        if (-not (Test-Path -LiteralPath $BinaryPath -PathType Leaf)) { throw "Explicit FFmpeg input absent: $BinaryPath" }
        $candidates += [IO.Path]::GetFullPath($BinaryPath)
    }
    $candidates += @($cachedExe, (Join-Path $RepositoryRoot 'artifacts/ffmpeg-build/output/ffmpeg.exe'))
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            $verified = Assert-FfmpegFile $candidate $pin
            if (-not $verified.Equals($cachedExe, [StringComparison]::OrdinalIgnoreCase)) {
                Copy-Item -LiteralPath $verified -Destination $cachedExe -Force
            }
            return (Assert-FfmpegFile $cachedExe $pin)
        }
    }
    throw 'The fixed source-built FFmpeg is absent. Run scripts/build-bundled-ffmpeg.ps1 before publishing, or supply -FfmpegBinaryPath with the exact pinned binary.'
}

function Get-FfmpegSourceFiles([string]$Directory, $Pin) {
    if ($Pin.PSObject.Properties.Name -notcontains 'sourceFiles' -or @($Pin.sourceFiles).Count -eq 0) { throw 'Fixed FFmpeg source-kit index absent.' }
    $base = [IO.Path]::GetFullPath($Directory).TrimEnd('\', '/') + '\'
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $Pin.sourceFiles) {
        if ($entry.path -notmatch '^[a-zA-Z0-9_.\-/]+$' -or $entry.path -match '(^|/)\.\.?(/|$)|^/|//' -or
            $entry.sha256 -notmatch '^[0-9a-f]{64}$' -or $entry.bytes -lt 0 -or -not $seen.Add($entry.path)) { throw 'Invalid fixed FFmpeg source-kit entry.' }
        # FFmpeg configure appends a full shell-variable dump to this file.
        # The explicit configuration and build recipe are distributed instead.
        if ($entry.path -match '(?i)(^|/)config\.log$') { throw 'Raw FFmpeg configure environment log must not enter a customer package.' }
        $path = [IO.Path]::GetFullPath((Join-Path $base $entry.path))
        if (-not $path.StartsWith($base, [StringComparison]::OrdinalIgnoreCase)) { throw 'Source-kit file escaped its directory.' }
        $cursor = $path
        while ($cursor -and $cursor.StartsWith($base, [StringComparison]::OrdinalIgnoreCase)) {
            $item = Get-Item -LiteralPath $cursor -Force
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Source-kit link is not allowed: $cursor" }
            $cursor = [IO.Path]::GetDirectoryName($cursor)
        }
        $item = Get-Item -LiteralPath $path -Force
        if ($item.PSIsContainer -or $item.Length -ne $entry.bytes -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -ne $entry.sha256) { throw "Fixed FFmpeg source-kit mismatch: $($entry.path)" }
        [pscustomobject]@{ path = $entry.path; source = $path }
    }
}

function Assert-NoPersonalBuildPath([string]$Path) {
    $profilePath = '(?i)(?:[a-z]:[\\/]+|/[a-z]/)Users[\\/]+(?!Public[\\/])[^\\/\x00\r\n<>:"'']+[\\/]'
    $bytes = [IO.File]::ReadAllBytes($Path)
    if ([Text.Encoding]::ASCII.GetString($bytes) -match $profilePath -or
        [Text.Encoding]::Unicode.GetString($bytes) -match $profilePath -or
        ($bytes.Length -gt 1 -and [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) -match $profilePath)) {
        throw "Personal Windows profile path in bundled FFmpeg file: $([IO.Path]::GetFileName($Path)). Rebuild from shared build and tool directories."
    }
}

function Get-PackageFiles([string]$Directory) {
    $base = [IO.Path]::GetFullPath($Directory).TrimEnd('\', '/') + '\'
    $items = @(Get-ChildItem -LiteralPath $Directory -Recurse -Force)
    foreach ($item in $items) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Package contains a link: $($item.FullName)" }
    }
    return @($items | Where-Object { -not $_.PSIsContainer } | Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{
            path = $_.FullName.Substring($base.Length).Replace('\', '/')
            bytes = $_.Length
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    })
}

function Assert-PackageContent([string]$Directory) {
    $required = @('MeetingAudioAgent.App.exe', 'MeetingAudioAgent.App.dll', 'MeetingAudioAgent.App.runtimeconfig.json',
        'coreclr.dll', 'hostfxr.dll', 'PresentationFramework.dll', 'components.json',
        'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll',
        'Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll',
        'assets/models/model-manifest.json', 'assets/models/3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx',
        'package-versions.json', 'THIRD-PARTY-NOTICES.md', '使用说明.md', '数据与隐私.md',
        'components/ffmpeg/ffmpeg.exe', 'licenses/FFmpeg-LGPL-2.1.txt', 'licenses/FFmpeg-LICENSE.md',
        'licenses/FFmpeg/BUILD-INFO.txt', 'licenses/FFmpeg/SOURCE-INFO.md',
        'sources/ffmpeg/ffmpeg-9.0.2.tar.xz', 'sources/ffmpeg/build-bundled-ffmpeg.ps1')
    $componentManifest = Get-Content -LiteralPath (Join-Path $Directory 'components.json') -Raw | ConvertFrom-Json
    if ($componentManifest.PSObject.Properties['lame']) {
        $required += @('NAudio.Core.dll', 'NAudio.Wasapi.dll', 'NAudio.Lame.dll', 'libmp3lame.64.dll',
            'licenses/NAudio-LICENSE.txt', 'licenses/NAudio.Lame-LICENSE.txt', 'licenses/LAME-LGPL.txt', 'sources/lame/lame-3.100.tar.gz')
        if ($componentManifest.lame.version -ne '3.100') { throw 'Unsupported LAME package pin.' }
    }
    foreach ($relative in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $Directory $relative) -PathType Leaf)) { throw "Required payload file absent: $relative" }
    }
    $files = @(Get-PackageFiles $Directory)
    foreach ($file in $files) {
        if ($file.path -match '(?i)(^|/)(settings\.json|capture-settings\.json|credentials?[^/]*|[^/]*\.key)$|\.(capture\.json|dpapi|db(?:-(?:shm|wal|journal))?|sqlite3?(?:-(?:shm|wal|journal))?|wav|mp3|m4a|flac|aac|ogg|pdb)$') {
            throw "Private, source-audio, or debug file in payload: $($file.path)"
        }
        if ($file.path -match '(?i)(^|/)ffmpeg[^/]*\.exe$' -and $file.path -cne 'components/ffmpeg/ffmpeg.exe') { throw "Unexpected FFmpeg payload path: $($file.path)" }
        if ($file.path -match '(?i)^sources/ffmpeg/(?:.*/)?config\.log$') { throw 'Raw FFmpeg configure environment log must not enter a customer package.' }
    }
    if ($componentManifest.PSObject.Properties['lame']) {
        $lame = $componentManifest.lame
        if ((Get-FileHash -LiteralPath (Join-Path $Directory 'libmp3lame.64.dll') -Algorithm SHA256).Hash -ine $lame.fileSha256 -or
            (Get-FileHash -LiteralPath (Join-Path $Directory 'sources/lame/lame-3.100.tar.gz') -Algorithm SHA256).Hash -ine $lame.sourceArchiveSha256) {
            throw 'LAME binary or source checksum mismatch.'
        }
    }
    $ffmpegPin = Get-FfmpegPin (Join-Path $Directory 'components.json')
    $ffmpeg = Join-Path $Directory $ffmpegPin.bundledPath
    [void](Assert-FfmpegFile $ffmpeg $ffmpegPin)
    Assert-NoPersonalBuildPath $ffmpeg
    foreach ($source in (Get-FfmpegSourceFiles (Join-Path $Directory 'sources/ffmpeg') $ffmpegPin)) {
        if ($source.path -cne 'ffmpeg-9.0.2.tar.xz') { Assert-NoPersonalBuildPath $source.source }
    }
    if (@($files | Where-Object { $_.path -match '^sources/ffmpeg/' }).Count -ne @($ffmpegPin.sourceFiles).Count) { throw 'Unindexed file in FFmpeg source-kit payload.' }
    foreach ($pair in @(
        @('licenses/FFmpeg-LGPL-2.1.txt', 'sources/ffmpeg/COPYING.LGPLv2.1'),
        @('licenses/FFmpeg-LICENSE.md', 'sources/ffmpeg/LICENSE.md'),
        @('licenses/FFmpeg/BUILD-INFO.txt', 'sources/ffmpeg/BUILD-INFO.txt'),
        @('licenses/FFmpeg/SOURCE-INFO.md', 'sources/ffmpeg/SOURCE-INFO.md'))) {
        if ((Get-FileHash -LiteralPath (Join-Path $Directory $pair[0]) -Algorithm SHA256).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path $Directory $pair[1]) -Algorithm SHA256).Hash) { throw "FFmpeg source and license material disagree: $($pair[0])" }
    }
    if (@($files | Where-Object { $_.path -match '(^|/)sherpa-onnx-c-api\.dll$' }).Count -eq 0) { throw 'Windows sherpa native runtime absent.' }
    if (@($files | Where-Object { $_.path -match '(^|/)onnxruntime\.dll$' }).Count -eq 0) { throw 'Windows ONNX runtime absent.' }
    if (@($files | Where-Object { $_.path -match '(^|/)e_sqlite3\.dll$' }).Count -eq 0) { throw 'SQLite native runtime absent.' }
    if (@($files | Where-Object { $_.path -match '(^|/)WebView2Loader\.dll$' }).Count -eq 0) { throw 'WebView2 native loader absent.' }
    if (@($files | Where-Object { $_.path -match '^licenses/' }).Count -eq 0) { throw 'Third-party license files absent.' }
    foreach ($licenseName in @('CAMPlus-LICENSE.txt', 'DotNet-LICENSE.txt', 'ONNXRuntime-LICENSE.txt', 'FFmpeg-LGPL-2.1.txt', 'FFmpeg-LICENSE.md', 'WebView2-SDK-LICENSE.txt', 'WebView2-SDK-NOTICE.txt')) {
        $licenseFile = $files | Where-Object { $_.path -eq "licenses/$licenseName" }
        if (-not $licenseFile -or $licenseFile.bytes -lt 500) { throw "Required license full text absent or too short: $licenseName" }
    }
    $packageVersions = @(Get-Content -LiteralPath (Join-Path $Directory 'package-versions.json') -Raw -Encoding UTF8 | ConvertFrom-Json)
    if ($packageVersions.Count -eq 0) { throw 'NuGet package version metadata is empty.' }
    foreach ($id in 'Microsoft.Data.Sqlite', 'Microsoft.Data.Sqlite.Core') {
        $pinned = @($packageVersions | Where-Object { $_.StartsWith($id + '/', [StringComparison]::Ordinal) })
        if ($pinned.Count -ne 1) { throw "Missing or ambiguous NuGet version for $id" }
        $version = $pinned[0].Split('/')[1]
        $notice = "licenses/$id-$version/$($id.ToLowerInvariant()).nuspec"
        if (-not ($files | Where-Object { $_.path -ceq $notice -and $_.bytes -gt 0 })) {
            throw "Required NuGet notice missing: $notice"
        }
    }
    $model = $files | Where-Object { $_.path -eq 'assets/models/3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx' }
    if ($model.sha256 -ne 'f682b514c05d947ee3fa91cd6ec6c5c7543479a128373fa29b1faedccd21fd11') { throw 'CAM++ model SHA-256 mismatch.' }
    $modelPin = Get-Content -LiteralPath (Join-Path $Directory 'assets/models/model-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($modelPin.sha256 -ne $model.sha256 -or $modelPin.bytes -ne $model.bytes) { throw 'Bundled model disagrees with model manifest.' }
    if ($componentManifest.PSObject.Properties['sileroVad']) {
        $vad = $componentManifest.sileroVad
        $modelFile = $files | Where-Object { $_.path -ceq 'assets/models/silero_vad.onnx' }
        if (!$modelFile -or $vad.bundledPath -cne $modelFile.path -or
            $modelFile.bytes -ne $vad.fileBytes -or $modelFile.sha256 -ne $vad.fileSha256 -or
            !($files | Where-Object { $_.path -ceq 'licenses/Silero-VAD-MIT.txt' })) {
            throw 'Bundled speech detector disagrees with the fixed model manifest.'
        }
    }
    $runtime = Get-Content -LiteralPath (Join-Path $Directory 'MeetingAudioAgent.App.runtimeconfig.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $runtime.runtimeOptions.includedFrameworks) { throw 'Payload is not self-contained.' }
    return $files
}

function New-PortableArchive([string]$Directory, [string]$Archive, [string]$RepositoryRoot) {
    $Directory = Assert-SafeArtifactPath $Directory $RepositoryRoot
    $Archive = Assert-SafeArtifactPath $Archive $RepositoryRoot
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path -LiteralPath $Archive) { Remove-Item -LiteralPath $Archive -Force }
    $zip = [IO.Compression.ZipFile]::Open($Archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        # .NET Framework's CreateFromDirectory uses backslashes for nested
        # entries. Use the manifest's explicit standard ZIP names on PS 5.1 too.
        foreach ($file in @(Get-PackageFiles $Directory)) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,
                (Join-Path $Directory $file.path), $file.path, [IO.Compression.CompressionLevel]::Optimal)
        }
    } finally { $zip.Dispose() }
}

function Write-ReleaseIndexes([string]$Directory, [string]$Version, [string]$RepositoryRoot) {
    $Directory = Assert-SafeArtifactPath $Directory $RepositoryRoot
    foreach ($name in @('release-manifest.json', 'SHA256SUMS.txt')) {
        $index = Join-Path $Directory $name
        if (Test-Path -LiteralPath $index) { Remove-Item -LiteralPath $index -Force }
    }
    $releaseFiles = @(Get-PackageFiles $Directory)
    $releaseManifest = [ordered]@{
        schemaVersion = 1; product = 'MeetingAudioAgent'; version = $Version; runtimeIdentifier = 'win-x64'
        selfContained = $true; ffmpegBundled = $true; files = $releaseFiles
        buildTools = (Get-Content -LiteralPath (Join-Path $RepositoryRoot 'packaging/build-tools.lock.json') -Raw -Encoding UTF8 | ConvertFrom-Json)
    }
    Write-Utf8File (Join-Path $Directory 'release-manifest.json') ($releaseManifest | ConvertTo-Json -Depth 10)
    $releaseFiles = @(Get-PackageFiles $Directory)
    Write-Utf8File (Join-Path $Directory 'SHA256SUMS.txt') (($releaseFiles | ForEach-Object { "$($_.sha256)  $($_.path)" }) -join "`n")
}
