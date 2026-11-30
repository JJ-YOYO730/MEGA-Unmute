# SPDX-License-Identifier: LGPL-2.1-or-later
[CmdletBinding()]
param(
    [string]$BuildRoot = (Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts\ffmpeg-build'),
    [string]$BuildToolsRoot = (Join-Path $env:LOCALAPPDATA 'MeetingAudioAgent.BuildTools\ffmpeg-native-tools'),
    [string]$GitBash = 'C:\Program Files\Git\bin\bash.exe',
    [string]$VcVars = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat',
    [ValidateRange(1, 32)][int]$Jobs = 4,
    [switch]$Offline,
    [switch]$FinalizeOnly
)

$ErrorActionPreference = 'Stop'
$BuildRoot = [IO.Path]::GetFullPath($BuildRoot)
$BuildToolsRoot = [IO.Path]::GetFullPath($BuildToolsRoot)
foreach ($required in @($GitBash, $VcVars)) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Build prerequisite missing: $required" }
}
foreach ($directory in @($BuildRoot, $BuildToolsRoot, (Join-Path $BuildRoot 'downloads'), (Join-Path $BuildRoot 'source'), (Join-Path $BuildRoot 'work'), (Join-Path $BuildRoot 'output'), (Join-Path $BuildRoot 'sourcekit'))) {
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
}

function Get-PinnedDownload([string]$Url, [string]$Destination, [string]$Sha256) {
    if (Test-Path -LiteralPath $Destination -PathType Leaf) {
        if ((Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -eq $Sha256) { return }
        if ($Offline) { throw "Offline file hash mismatch: $Destination" }
    } elseif ($Offline) { throw "Offline file missing: $Destination" }
    & curl.exe --silent --show-error --fail --location --connect-timeout 20 --max-time 1800 --output $Destination $Url
    if ($LASTEXITCODE -ne 0) { throw "Download failed: $Url" }
    if ((Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -ne $Sha256) { throw "Download hash mismatch: $Destination" }
}

function ConvertTo-BashPath([string]$Path) {
    $fullPath = [IO.Path]::GetFullPath($Path)
    if ($fullPath -notmatch '^[A-Za-z]:\\') { throw "A local drive path is required: $fullPath" }
    return '/' + $fullPath.Substring(0, 1).ToLowerInvariant() + $fullPath.Substring(2).Replace('\', '/')
}

$sourceArchive = Join-Path $BuildRoot 'downloads\ffmpeg-9.0.2.tar.xz'
$sourceHash = '8C3850283EB25FA026482078A04051E0BE17347B09EF81A0849BEC15A96E002E'
$sourceBesideScript = Join-Path $PSScriptRoot 'ffmpeg-9.0.2.tar.xz'
if ((Test-Path -LiteralPath $sourceBesideScript -PathType Leaf) -and -not (Test-Path -LiteralPath $sourceArchive)) { Copy-Item -LiteralPath $sourceBesideScript -Destination $sourceArchive }
Get-PinnedDownload 'https://ffmpeg.org/releases/ffmpeg-9.0.2.tar.xz' $sourceArchive $sourceHash

$makeArchive = Join-Path $BuildRoot 'downloads\make-4.4.1-3-x86_64.pkg.tar.zst'
Get-PinnedDownload 'https://repo.msys2.org/msys/x86_64/make-4.4.1-3-x86_64.pkg.tar.zst' $makeArchive 'AF0BDBA17F06FE037F0194069ADAA31A8FE45F1A11381501896AEA1FAE37BD5D'
$zstdArchive = Join-Path $BuildRoot 'downloads\zstd-v1.5.7-win64.zip'
Get-PinnedDownload 'https://github.com/facebook/zstd/releases/download/v1.5.7/zstd-v1.5.7-win64.zip' $zstdArchive 'ACB4E8111511749DC7A3EBEDCA9B04190E37A17AFEB73F55D4425DBF0B90FAD9'

Expand-Archive -LiteralPath $zstdArchive -DestinationPath $BuildToolsRoot -Force
$zstd = Get-ChildItem -LiteralPath $BuildToolsRoot -Recurse -Filter zstd.exe | Select-Object -First 1
if ($null -eq $zstd) { throw 'Portable zstd executable missing after extraction.' }
$makeTar = Join-Path $BuildRoot 'downloads\make.tar'
& $zstd.FullName -d -f $makeArchive -o $makeTar
if ($LASTEXITCODE -ne 0) { throw 'Cannot unpack the pinned portable make archive.' }
& "$env:SystemRoot\System32\tar.exe" -xf $makeTar -C $BuildToolsRoot
if ($LASTEXITCODE -ne 0) { throw 'Cannot extract the pinned portable make archive.' }

$buildUnix = ConvertTo-BashPath $BuildRoot
$toolsUnix = ConvertTo-BashPath $BuildToolsRoot
$compilerWrapper = @'
#!/usr/bin/env bash
# SPDX-License-Identifier: LGPL-2.1-or-later
# MSVC installations without English resources ignore VSLANG=1033. FFmpeg's
# compiler detection requires an English Microsoft banner. Only version/banner
# probes are normalized; every compilation/preprocessing argument is forwarded.
if [[ $# -eq 0 || ( $# -eq 1 && "$1" == '-nologo-' ) ]]; then
    version="$(cl.exe 2>&1 | grep -Eo '[0-9]+\.[0-9]+\.[0-9]+' | head -n 1)"
    [[ -n "$version" ]] || exit 1
    printf 'Microsoft (R) C/C++ Optimizing Compiler Version %s for x64\n' "$version"
    exit 0
fi
exec cl.exe "$@"
'@
[IO.File]::WriteAllText((Join-Path $BuildRoot 'cl-msvc.sh'), $compilerWrapper.Replace("`r`n", "`n") + "`n", [Text.UTF8Encoding]::new($false))
$configureArguments = @(
    '--toolchain=msvc', "--cc=$buildUnix/cl-msvc.sh", "--cxx=$buildUnix/cl-msvc.sh", '--arch=x86_64', '--target-os=win64', '--disable-autodetect',
    '--disable-gpl', '--disable-version3', '--disable-nonfree', '--enable-small',
    '--disable-debug', '--disable-x86asm', '--disable-doc', '--disable-ffplay', '--disable-ffprobe',
    '--disable-shared', '--enable-static', '--disable-avdevice', '--disable-swscale',
    '--disable-network', '--disable-hwaccels', '--disable-devices',
    '--disable-encoders', '--enable-encoder=pcm_s16le', '--disable-muxers', '--enable-muxer=wav',
    '--disable-protocols', '--enable-protocol=file', '--disable-filters', '--enable-filter=aresample,aformat,anull',
    '--disable-bzlib', '--disable-iconv', '--disable-lzma', '--disable-schannel', '--disable-sdl2', '--disable-zlib',
    '--disable-amf', '--disable-cuda-llvm', '--disable-cuvid', '--disable-d3d11va', '--disable-d3d12va',
    '--disable-dxva2', '--disable-ffnvcodec', '--disable-nvdec', '--disable-nvenc', '--disable-mediafoundation',
    '--disable-vaapi', '--disable-vdpau', '--disable-vulkan',
    '--extra-cflags=-MT -Brepro', '--extra-ldflags=-Brepro'
)
$quotedArguments = ($configureArguments | ForEach-Object { "'" + $_.Replace("'", "'\''") + "'" }) -join ' '
$shellScript = @'
#!/usr/bin/env bash
# SPDX-License-Identifier: LGPL-2.1-or-later
set -euo pipefail
export PATH="$(dirname "$(command -v cl.exe)"):__TOOLS__/usr/bin:/usr/bin:$PATH"
export SOURCE_DATE_EPOCH=1789698612
mkdir -p '__BUILD__/source' '__BUILD__/work'
chmod +x '__BUILD__/cl-msvc.sh'
cd '__BUILD__/work'
printf 'Compiler: '; cl.exe 2>&1 | head -n 1 || true
printf 'Make: '; make --version | head -n 1
if [[ "${MEETING_AUDIO_FINALIZE_ONLY:-no}" != yes ]]; then
    tar -xJf '__BUILD__/downloads/ffmpeg-9.0.2.tar.xz' -C '__BUILD__/source'
    '__BUILD__/source/ffmpeg-9.0.2/configure' __CONFIGURE__
    make -r -j__JOBS__ ffmpeg.exe
fi
dumpbin.exe -dependents ffmpeg.exe > '__BUILD__/output/imports.txt'
cp ffmpeg.exe '__BUILD__/output/ffmpeg.exe'
'__BUILD__/output/ffmpeg.exe' -version > '__BUILD__/output/version.txt'
'__BUILD__/output/ffmpeg.exe' -L > '__BUILD__/output/license.txt' 2>&1
'__BUILD__/output/ffmpeg.exe' -decoders > '__BUILD__/output/decoders.txt' 2>&1
'__BUILD__/output/ffmpeg.exe' -encoders > '__BUILD__/output/encoders.txt' 2>&1
'__BUILD__/output/ffmpeg.exe' -protocols > '__BUILD__/output/protocols.txt' 2>&1
'__BUILD__/output/ffmpeg.exe' -demuxers > '__BUILD__/output/demuxers.txt' 2>&1
'@.Replace('__BUILD__', $buildUnix).Replace('__TOOLS__', $toolsUnix).Replace('__CONFIGURE__', $quotedArguments).Replace('__JOBS__', $Jobs.ToString())
$shellPath = Join-Path $BuildRoot 'build-native.sh'
[IO.File]::WriteAllText($shellPath, $shellScript.Replace("`r`n", "`n") + "`n", [Text.UTF8Encoding]::new($false))
$commandPath = Join-Path $BuildRoot 'build-native.cmd'
$finalizeFlag = if ($FinalizeOnly) { 'yes' } else { 'no' }
$commandScript = "@echo off`r`nchcp 65001 >nul`r`ncall `"$VcVars`" >nul`r`nif errorlevel 1 exit /b %errorlevel%`r`nset `"MEETING_AUDIO_FINALIZE_ONLY=$finalizeFlag`"`r`n`"$GitBash`" --noprofile --norc `"$($shellPath.Replace('\', '/'))`"`r`n"
[IO.File]::WriteAllText($commandPath, $commandScript, [Text.UTF8Encoding]::new($false))
$buildLog = Join-Path $BuildRoot 'build.log'
if ($FinalizeOnly) { Add-Content -LiteralPath $buildLog -Value "`nResuming executable audit and source-kit preparation after native build." }
try {
    & $env:ComSpec /d /c $commandPath 2>&1 | Tee-Object -FilePath $buildLog -Append:$FinalizeOnly
    $nativeBuildExitCode = $LASTEXITCODE
}
finally {
    # Only these two known files can contain upstream's inherited-environment dump.
    # Delete them without reading their contents, including after failed builds.
    foreach ($relativeLog in @('work\ffbuild\config.log', 'sourcekit\config.log')) {
        $rawLog = [IO.Path]::GetFullPath((Join-Path $BuildRoot $relativeLog))
        if (-not $rawLog.StartsWith($BuildRoot.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Raw-log cleanup target is outside BuildRoot.' }
        if (Test-Path -LiteralPath $rawLog -PathType Leaf) { Remove-Item -LiteralPath $rawLog }
    }
}
if ($nativeBuildExitCode -ne 0) { throw "FFmpeg build failed. See $buildLog. The upstream environment-dump log was removed." }

$output = Join-Path $BuildRoot 'output'
$source = Join-Path $BuildRoot 'source\ffmpeg-9.0.2'
$sourceKit = Join-Path $BuildRoot 'sourcekit'
$imports = Get-Content -LiteralPath (Join-Path $output 'imports.txt') -Raw
if ($imports -match '(?im)^\s*(vcruntime\S*|msvcp\S*|ucrtbase|msys-\S*|lib\S*)\.dll\s*$') { throw 'Unexpected non-system or dynamic C runtime import. Inspect output\imports.txt.' }
$version = Get-Content -LiteralPath (Join-Path $output 'version.txt') -Raw
if ($version -match '--enable-(gpl|version3|nonfree|lib\S+)') { throw 'Unexpected GPL/version3/nonfree/external library configure switch.' }
Copy-Item -LiteralPath $sourceArchive -Destination (Join-Path $sourceKit 'ffmpeg-9.0.2.tar.xz')
Copy-Item -LiteralPath $PSCommandPath -Destination (Join-Path $sourceKit 'build-bundled-ffmpeg.ps1')
Copy-Item -LiteralPath $shellPath -Destination (Join-Path $sourceKit 'build-native.sh')
Copy-Item -LiteralPath (Join-Path $BuildRoot 'cl-msvc.sh') -Destination (Join-Path $sourceKit 'cl-msvc.sh')
foreach ($name in @('config.h', 'config_components.h')) { Copy-Item -LiteralPath (Join-Path $BuildRoot "work\$name") -Destination (Join-Path $sourceKit $name) }
Copy-Item -LiteralPath (Join-Path $BuildRoot 'work\ffbuild\config.mak') -Destination (Join-Path $sourceKit 'config.mak')
# Upstream configure writes every inherited shell variable to its raw log.
# Never distribute that file or try to redact selected environment field names.
$buildLines = [IO.File]::ReadAllLines($buildLog)
$summaryStart = [Array]::FindIndex($buildLines, [Predicate[string]]{ param($line) $line -match '^install prefix\s+' })
$summaryEnd = [Array]::FindIndex($buildLines, [Predicate[string]]{ param($line) $line -match '^License: ' })
if ($summaryStart -lt 0 -or $summaryEnd -le $summaryStart) { throw 'The configure standard-output summary is missing from build.log.' }
$safeConfigureLog = @"
Distribution-safe configure record; this is NOT the raw ffbuild/config.log.
The upstream raw log dumps inherited environment variables and is deliberately excluded from distribution.
This record contains only the explicit build arguments and configure's normal standard-output summary.

Configure arguments:
$($configureArguments -join "`r`n")

Configure standard-output summary:
$($buildLines[$summaryStart..$summaryEnd] -join "`r`n")
"@
[IO.File]::WriteAllText((Join-Path $sourceKit 'CONFIGURE-RECORD.txt'), $safeConfigureLog, [Text.UTF8Encoding]::new($false))
foreach ($name in @('COPYING.LGPLv2.1', 'LICENSE.md')) { Copy-Item -LiteralPath (Join-Path $source $name) -Destination (Join-Path $sourceKit $name) }
foreach ($name in @('imports.txt', 'version.txt', 'license.txt', 'decoders.txt', 'encoders.txt', 'protocols.txt', 'demuxers.txt')) { Copy-Item -LiteralPath (Join-Path $output $name) -Destination (Join-Path $sourceKit $name) }
$buildInfo = @"
FFmpeg 9.0.2, Windows x64, standalone ffmpeg.exe
Official source: https://ffmpeg.org/releases/ffmpeg-9.0.2.tar.xz
Source SHA-256: $sourceHash
Executable SHA-256: $((Get-FileHash -LiteralPath (Join-Path $output 'ffmpeg.exe') -Algorithm SHA256).Hash)
Source modifications: none. The original release archive is included unchanged.
Compiler adapter: included cl-msvc.sh normalizes only version banners for MSVC installations without English resources; all compilation arguments pass through unchanged.
Build tools: Microsoft Visual C++ from $VcVars; Git Bash from $GitBash; GNU Make 4.4.1-3; zstd 1.5.7 (archive extraction only).
Runtime: MSVC static CRT (-MT); no FFmpeg shared libraries or external codec libraries.
SOURCE_DATE_EPOCH=1789698612; -Brepro is requested. Bit-identical rebuilds across toolchain versions/paths have not been established.
Configure arguments:
$($configureArguments -join "`r`n")

$version
$imports
"@
[IO.File]::WriteAllText((Join-Path $sourceKit 'BUILD-INFO.txt'), $buildInfo, [Text.UTF8Encoding]::new($false))
$sourceInfo = @'
# Corresponding FFmpeg source and build

The included ffmpeg-9.0.2.tar.xz is the complete, unmodified official release archive. No patches or external codec libraries were used. The included cl-msvc.sh adapter normalizes only compiler-version banners on localized MSVC installations; all compilation arguments are forwarded unchanged. FFmpeg is built as a separate executable; the desktop app communicates with it through command-line arguments and WAV files.

The build-bundled-ffmpeg.ps1, build-native.sh and cl-msvc.sh build scripts supplied in this source kit are licensed under LGPL-2.1-or-later, with permission to modify and redistribute under those terms. See COPYING.LGPLv2.1. This grant applies to these build scripts and does not change the desktop application's license.

This configuration disables GPL, version3, nonfree, network protocols, hardware acceleration, capture devices and external-library autodetection. Native decoders/demuxers remain available subject to their built-in dependencies. Only the pcm_s16le encoder, WAV muxer and file protocol are enabled. The effective configuration and lists are included.

The original ffbuild/config.log is deliberately removed after the build because upstream configure dumps inherited shell/environment variables into it. CONFIGURE-RECORD.txt contains only the fixed build arguments and configure's normal standard-output summary, without reading or copying the raw environment dump. The generated config.h, config_components.h and config.mak are also included.

To rebuild on Windows x64, provide Visual Studio 2022 C++ Build Tools with a Windows SDK and Git for Windows. Run the included PowerShell script with -BuildRoot <directory>. It downloads only pinned official source/build-tool archives unless -Offline is supplied. The original source archive next to the script is reused. Offline builds additionally require the pinned make and zstd archives in <directory>/downloads. No system PATH or installed tools are modified; compiler environment changes exist only in the build subprocess. Source files are extracted unchanged, then built out of tree.

See COPYING.LGPLv2.1 and LICENSE.md for license terms. Build-tool archives are used only to compile/extract and are not linked into or distributed with ffmpeg.exe. The imported DLL list is included for checking the static C-runtime build.
'@
[IO.File]::WriteAllText((Join-Path $sourceKit 'SOURCE-INFO.md'), $sourceInfo, [Text.UTF8Encoding]::new($false))
$hashes = Get-ChildItem -LiteralPath $sourceKit -File | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object Name | ForEach-Object { "{0}  {1}" -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name }
[IO.File]::WriteAllLines((Join-Path $sourceKit 'SHA256SUMS.txt'), $hashes, [Text.UTF8Encoding]::new($false))
Write-Output "FFmpeg executable: $(Join-Path $output 'ffmpeg.exe')"
Write-Output "Corresponding source kit: $sourceKit"
