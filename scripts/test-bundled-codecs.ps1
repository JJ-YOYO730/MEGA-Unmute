#requires -Version 7.0
<#
.SYNOPSIS
Checks the bundled audio converter against frozen, synthetic format fixtures.
.EXAMPLE
./scripts/test-bundled-codecs.ps1 -FfmpegPath ./artifacts/ffmpeg-build/output/ffmpeg.exe
.EXAMPLE
./scripts/test-bundled-codecs.ps1 -FfmpegPath ./artifacts/validation/component-user/tools/ffmpeg.exe -PrepareFixtures -ReferenceFfmpegPath ./artifacts/validation/component-user/tools/ffmpeg.exe
This development-only operation regenerates fixtures with the exact pinned
reference encoder, then performs a reference self-check. It does not verify a
new bundled binary.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$FfmpegPath,
    [switch]$PrepareFixtures,
    [string]$ReferenceFfmpegPath,
    [string]$FixtureDirectory,
    [string]$ReportPath
)

# Development-only verification. Fixture files and the GPL reference encoder are
# not part of the customer payload. Normal checks need only the saved fixtures
# and the candidate binary named by -FfmpegPath; no reference encoder is run.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactRoot = [IO.Path]::GetFullPath((Join-Path $repo 'artifacts/simple-setup'))
$referenceSha256 = '3256173f3f8bffd7df12227c68adf68025edb1832273a9530688a7bb1ed8edec'
if (-not $FixtureDirectory) { $FixtureDirectory = Join-Path $artifactRoot 'codec-fixtures' }
if (-not $ReportPath) { $ReportPath = Join-Path $artifactRoot 'bundled-codecs.json' }

function Assert-ArtifactPath([string]$Path) {
    $resolved = [IO.Path]::GetFullPath($Path)
    if (-not $resolved.StartsWith($artifactRoot.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Codec checks may write only below $artifactRoot. Rejected: $resolved"
    }
    $cursor = $resolved
    while ($cursor) {
        $item = Get-Item -LiteralPath $cursor -Force -ErrorAction SilentlyContinue
        if ($null -ne $item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Reparse point is not allowed in codec artifacts: $cursor" }
        $parent = [IO.Path]::GetDirectoryName($cursor)
        if ($parent -eq $cursor) { break }
        $cursor = $parent
    }
    return $resolved
}
function Join-FixturePath([string]$RelativePath) {
    $resolved = [IO.Path]::GetFullPath((Join-Path $FixtureDirectory $RelativePath))
    if (-not $resolved.StartsWith($FixtureDirectory.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Fixture path escapes its directory: $RelativePath"
    }
    return Assert-ArtifactPath $resolved
}
function Get-Sha256([string]$Path) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
function Write-Json([string]$Path, $Value) {
    $Path = Assert-ArtifactPath $Path
    [IO.Directory]::CreateDirectory((Split-Path $Path -Parent)) | Out-Null
    [IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth 12) + "`n", [Text.UTF8Encoding]::new($false))
}
function Invoke-Ffmpeg([string]$Executable, [string[]]$Arguments) {
    $lines = & $Executable @Arguments 2>&1
    $code = $LASTEXITCODE
    $output = (@($lines) | ForEach-Object { $_.ToString() }) -join "`n"
    if ($code -ne 0) { throw "FFmpeg exited with $code. $output" }
    return $output
}
function Convert-ToMono16k([string]$Executable, [string]$Source, [string]$Destination) {
    $Destination = Assert-ArtifactPath $Destination
    [void](Invoke-Ffmpeg $Executable @('-nostdin', '-hide_banner', '-loglevel', 'error', '-y', '-i', $Source,
        '-vn', '-ac', '1', '-ar', '16000', '-c:a', 'pcm_s16le', $Destination))
}
function Read-WaveInfo([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $reader = [IO.BinaryReader]::new($stream)
    try {
        if ([Text.Encoding]::ASCII.GetString($reader.ReadBytes(4)) -cne 'RIFF') { throw "Not a RIFF WAV: $Path" }
        $riffBytes = [long]$reader.ReadUInt32() + 8
        if ([Text.Encoding]::ASCII.GetString($reader.ReadBytes(4)) -cne 'WAVE' -or $riffBytes -gt $stream.Length) { throw "Truncated or invalid WAV: $Path" }
        $format = $null; $dataBytes = [long]0; $dataChunks = 0
        while ($stream.Position + 8 -le $riffBytes) {
            $id = [Text.Encoding]::ASCII.GetString($reader.ReadBytes(4))
            $bytes = [long]$reader.ReadUInt32()
            $end = $stream.Position + $bytes
            if ($end -gt $riffBytes) { throw "WAV chunk extends beyond RIFF: $Path" }
            if ($id -ceq 'fmt ') {
                if ($bytes -lt 16) { throw "Invalid WAV format chunk: $Path" }
                $format = [ordered]@{
                    formatTag = [int]($reader.ReadUInt16()); channels = [int]($reader.ReadUInt16())
                    sampleRate = [int]($reader.ReadUInt32()); byteRate = [int]($reader.ReadUInt32())
                    blockAlign = [int]($reader.ReadUInt16()); bitsPerSample = [int]($reader.ReadUInt16())
                    codec = 'unknown'
                }
                if ($format.formatTag -eq 1 -and $format.bitsPerSample -eq 16) { $format.codec = 'pcm_s16le' }
                if ($format.formatTag -eq 65534 -and $bytes -ge 40) {
                    $extensionBytes = $reader.ReadUInt16()
                    $validBits = $reader.ReadUInt16()
                    [void]$reader.ReadUInt32() # channel mask
                    $subFormat = [Guid]::new($reader.ReadBytes(16))
                    if ($extensionBytes -ge 22 -and $validBits -eq 16 -and $subFormat -eq [Guid]'00000001-0000-0010-8000-00aa00389b71') { $format.codec = 'pcm_s16le' }
                }
            }
            if ($id -ceq 'data') { $dataBytes += $bytes; $dataChunks++ }
            $stream.Position = $end + ($bytes % 2)
        }
        if ($null -eq $format -or $dataChunks -eq 0 -or $format.blockAlign -le 0 -or $format.sampleRate -le 0 -or $dataBytes % $format.blockAlign -ne 0) {
            throw "WAV lacks complete audio frames: $Path"
        }
        $samples = [long]($dataBytes / $format.blockAlign)
        return [pscustomobject]([ordered]@{
            container = 'wav'; codec = $format.codec; formatTag = $format.formatTag
            sampleRate = $format.sampleRate; channels = $format.channels; bitsPerSample = $format.bitsPerSample
            blockAlign = $format.blockAlign; byteRate = $format.byteRate
            dataBytes = $dataBytes; sampleCount = $samples; durationSeconds = $samples / [double]$format.sampleRate
        })
    } finally { $reader.Dispose(); $stream.Dispose() }
}
function Assert-Mono16kPcm16($Info, [string]$Label) {
    if ($Info.codec -cne 'pcm_s16le' -or $Info.sampleRate -ne 16000 -or $Info.channels -ne 1 -or
        $Info.bitsPerSample -ne 16 -or $Info.blockAlign -ne 2 -or $Info.byteRate -ne 32000 -or $Info.sampleCount -le 0) {
        throw "Expected 16 kHz mono PCM16 WAV for $Label; got $($Info | ConvertTo-Json -Compress)."
    }
}
function Write-SyntheticWave([string]$Path) {
    $Path = Assert-ArtifactPath $Path
    $sampleRate = 48000; $sampleCount = 3 * $sampleRate; $channels = 2; $dataBytes = $sampleCount * $channels * 2
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Create, [IO.FileAccess]::Write)
    $writer = [IO.BinaryWriter]::new($stream)
    try {
        $writer.Write([Text.Encoding]::ASCII.GetBytes('RIFF')); $writer.Write([uint32](36 + $dataBytes))
        $writer.Write([Text.Encoding]::ASCII.GetBytes('WAVEfmt ')); $writer.Write([uint32]16)
        $writer.Write([uint16]1); $writer.Write([uint16]$channels); $writer.Write([uint32]$sampleRate)
        $writer.Write([uint32]($sampleRate * $channels * 2)); $writer.Write([uint16]($channels * 2)); $writer.Write([uint16]16)
        $writer.Write([Text.Encoding]::ASCII.GetBytes('data')); $writer.Write([uint32]$dataBytes)
        for ($sample = 0; $sample -lt $sampleCount; $sample++) {
            $fade = [Math]::Min(1.0, [Math]::Min($sample, $sampleCount - 1 - $sample) / 4800.0)
            foreach ($frequency in @(440, 660)) {
                $value = [int16][Math]::Round(8191 * $fade * [Math]::Sin(2 * [Math]::PI * $frequency * $sample / $sampleRate))
                $writer.Write($value)
            }
        }
    } finally { $writer.Dispose(); $stream.Dispose() }
}

$FixtureDirectory = Assert-ArtifactPath $FixtureDirectory
$ReportPath = Assert-ArtifactPath $ReportPath
$FfmpegPath = [IO.Path]::GetFullPath($FfmpegPath)
if (-not (Test-Path -LiteralPath $FfmpegPath -PathType Leaf)) { throw "Candidate FFmpeg does not exist: $FfmpegPath" }
[IO.Directory]::CreateDirectory($FixtureDirectory) | Out-Null
$manifestPath = Join-FixturePath 'manifest.json'
$definitions = @(
    @{ id = 'wav'; file = 'synthetic.wav'; container = 'wav'; codec = 'pcm_s16le'; encode = @() },
    @{ id = 'mp3'; file = 'synthetic.mp3'; container = 'mp3'; codec = 'mp3'; encode = @('-c:a', 'libmp3lame', '-b:a', '128k') },
    @{ id = 'aac'; file = 'synthetic.aac'; container = 'adts'; codec = 'aac'; encode = @('-c:a', 'aac', '-b:a', '128k', '-f', 'adts') },
    @{ id = 'm4a'; file = 'synthetic.m4a'; container = 'm4a'; codec = 'aac'; encode = @('-c:a', 'aac', '-b:a', '128k', '-movflags', '+faststart') },
    @{ id = 'm4a-alac'; file = 'synthetic-alac.m4a'; container = 'm4a'; codec = 'alac'; encode = @('-c:a', 'alac') },
    @{ id = 'flac'; file = 'synthetic.flac'; container = 'flac'; codec = 'flac'; encode = @('-c:a', 'flac', '-compression_level', '5') },
    @{ id = 'ogg'; file = 'synthetic.ogg'; container = 'ogg'; codec = 'vorbis'; encode = @('-c:a', 'libvorbis', '-q:a', '4') },
    @{ id = 'ogg-opus'; file = 'synthetic-opus.ogg'; container = 'ogg'; codec = 'opus'; encode = @('-c:a', 'libopus', '-b:a', '96k', '-vbr', 'off', '-f', 'ogg') }
)
if ($PrepareFixtures) {
    if (-not $ReferenceFfmpegPath) { throw '-PrepareFixtures requires the pinned development encoder via -ReferenceFfmpegPath.' }
    $ReferenceFfmpegPath = [IO.Path]::GetFullPath($ReferenceFfmpegPath)
    if ((Get-Sha256 $ReferenceFfmpegPath) -cne $referenceSha256) { throw 'The development reference FFmpeg SHA256 does not match the pinned Gyan 9.0.2 binary.' }
    foreach ($subdirectory in @('sources', 'reference')) { [IO.Directory]::CreateDirectory((Join-FixturePath $subdirectory)) | Out-Null }
    $wavePath = Join-FixturePath 'sources/synthetic.wav'
    Write-SyntheticWave $wavePath
    $sourceWaveInfo = Read-WaveInfo $wavePath
    if ($sourceWaveInfo.sampleRate -ne 48000 -or $sourceWaveInfo.channels -ne 2 -or $sourceWaveInfo.bitsPerSample -ne 16 -or $sourceWaveInfo.sampleCount -ne 144000) { throw 'Synthetic source generation failed.' }
    $sourceWaveHash = Get-Sha256 $wavePath
    $fixtures = @()
    foreach ($definition in $definitions) {
        $sourceRelative = 'sources/' + $definition.file
        $source = Join-FixturePath $sourceRelative
        if ($definition.id -cne 'wav') {
            [void](Invoke-Ffmpeg $ReferenceFfmpegPath (@('-nostdin', '-hide_banner', '-loglevel', 'error', '-y', '-i', $wavePath, '-map_metadata', '-1') + $definition.encode + @($source)))
        }
        $referenceRelative = 'reference/' + $definition.id + '.wav'
        $reference = Join-FixturePath $referenceRelative
        $sourceHash = Get-Sha256 $source
        Convert-ToMono16k $ReferenceFfmpegPath $source $reference
        $referenceInfo = Read-WaveInfo $reference
        Assert-Mono16kPcm16 $referenceInfo $definition.id
        if ((Get-Sha256 $source) -cne $sourceHash) { throw "Reference decoding modified its source: $($definition.id)" }
        $fixtures += [ordered]@{
            id = $definition.id; container = $definition.container; codec = $definition.codec
            source = $sourceRelative; sourceSha256 = $sourceHash; sourceBytes = (Get-Item -LiteralPath $source).Length
            sourceSampleRate = 48000; sourceChannels = 2; encodingArguments = $definition.encode
            reference = $referenceRelative; referenceSha256 = Get-Sha256 $reference; expected = $referenceInfo
        }
    }
    if ((Get-Sha256 $wavePath) -cne $sourceWaveHash) { throw 'Fixture encoding modified the synthetic WAV.' }
    $referenceVersion = (Invoke-Ffmpeg $ReferenceFfmpegPath @('-version')).Split("`n")[0].Trim()
    Write-Json $manifestPath ([ordered]@{
        schemaVersion = 1; generatedUtc = [DateTime]::UtcNow.ToString('o')
        origin = 'Only a script-generated 3-second 48 kHz stereo PCM16 sine wave; no user audio.'
        synthetic = $true; customerPayload = $false
        sourceSignal = @{ sampleRate = 48000; channels = 2; sampleCount = 144000; durationSeconds = 3; frequenciesHz = @(440, 660); fadeMilliseconds = 100; peakPcmAmplitude = 8191; sha256 = $sourceWaveHash }
        referenceEncoder = @{ sha256 = $referenceSha256; version = $referenceVersion; role = 'Development fixture generation and reference decoding only; never required for candidate checks.' }
        conversionArguments = @('-vn', '-ac', '1', '-ar', '16000', '-c:a', 'pcm_s16le')
        expectedSampleCountBasis = 'Actual data-chunk sample count from the pinned reference decode for each encoded file. AAC/container padding is retained; no fixed 3-second output assumption.'
        fixtures = $fixtures
    })
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.schemaVersion -ne 1 -or $manifest.synthetic -ne $true -or $manifest.customerPayload -ne $false -or $manifest.referenceEncoder.sha256 -cne $referenceSha256) { throw 'Fixture manifest provenance is invalid.' }
if (@($manifest.fixtures).Count -ne $definitions.Count) { throw 'The complete fixture set must contain the six default formats plus M4A ALAC and Ogg Opus.' }
foreach ($definition in $definitions) {
    $entries = @($manifest.fixtures | Where-Object { $_.id -ceq $definition.id })
    if ($entries.Count -ne 1 -or $entries[0].source -cne ('sources/' + $definition.file) -or $entries[0].reference -cne ('reference/' + $definition.id + '.wav')) { throw "Missing or unexpected fixture: $($definition.id)" }
}
$candidateHash = Get-Sha256 $FfmpegPath
$candidateVersion = (Invoke-Ffmpeg $FfmpegPath @('-version')).Split("`n")[0].Trim()
$resultDirectory = Join-FixturePath ('results/' + $candidateHash.Substring(0, 16))
[IO.Directory]::CreateDirectory($resultDirectory) | Out-Null
$results = @()
foreach ($fixture in $manifest.fixtures) {
    $source = Join-FixturePath $fixture.source; $reference = Join-FixturePath $fixture.reference
    $destination = Join-FixturePath ('results/' + $candidateHash.Substring(0, 16) + '/' + $fixture.id + '.wav')
    $result = [ordered]@{ id = $fixture.id; source = $fixture.source; sourceSha256 = $fixture.sourceSha256; expectedSampleCount = $fixture.expected.sampleCount; success = $false }
    try {
        if ((Get-Sha256 $source) -cne $fixture.sourceSha256) { throw 'Encoded source fixture hash differs from the frozen manifest.' }
        if ((Get-Sha256 $reference) -cne $fixture.referenceSha256) { throw 'Reference WAV hash differs from the frozen manifest.' }
        $referenceInfo = Read-WaveInfo $reference
        Assert-Mono16kPcm16 $referenceInfo ($fixture.id + ' reference')
        if ($referenceInfo.sampleCount -ne $fixture.expected.sampleCount) { throw 'Manifest sample count differs from its frozen reference WAV.' }
        Convert-ToMono16k $FfmpegPath $source $destination
        $actual = Read-WaveInfo $destination
        Assert-Mono16kPcm16 $actual $fixture.id
        $result.actual = $actual
        $result.output = [IO.Path]::GetRelativePath($FixtureDirectory, $destination).Replace('\', '/')
        $result.outputSha256 = Get-Sha256 $destination
        if ($actual.sampleCount -ne $fixture.expected.sampleCount) { throw "Decoded sample count changed: expected $($fixture.expected.sampleCount), got $($actual.sampleCount)." }
        $result.success = $true
    } catch { $result.error = $_.Exception.Message }
    try {
        $result.sourceSha256After = Get-Sha256 $source
        $result.sourceUnchanged = $result.sourceSha256After -ceq $fixture.sourceSha256
        if (-not $result.sourceUnchanged) { $result.success = $false; $result.error = 'Source hash changed or does not match its frozen manifest.' }
    } catch { $result.success = $false; $result.sourceUnchanged = $false; $result.error = $_.Exception.Message }
    $results += [pscustomobject]$result
}
$candidateUnchanged = (Get-Sha256 $FfmpegPath) -ceq $candidateHash
$isReferenceSelfCheck = $candidateHash -ceq $referenceSha256
$success = @($results | Where-Object { -not $_.success }).Count -eq 0 -and $candidateUnchanged
$report = [ordered]@{
    schemaVersion = 1; testedUtc = [DateTime]::UtcNow.ToString('o'); success = $success
    comparisonKind = $(if ($isReferenceSelfCheck) { 'reference-self-check-only' } else { 'candidate-against-frozen-reference' })
    scope = 'Local synthetic format conversion only. An old-reference self-check does not verify the new bundled binary; rerun with its explicit -FfmpegPath.'
    candidate = @{ path = $FfmpegPath; sha256 = $candidateHash; version = $candidateVersion; isReferenceSelfCheck = $isReferenceSelfCheck; unchanged = $candidateUnchanged }
    fixtureManifest = $manifestPath; fixtureManifestSha256 = Get-Sha256 $manifestPath
    fixtureCount = $results.Count; sourceAudio = 'script-generated sine wave only'; externalServicesInvoked = $false
    conversionArguments = @('-vn', '-ac', '1', '-ar', '16000', '-c:a', 'pcm_s16le')
    sampleCountBasis = $manifest.expectedSampleCountBasis; results = $results
}
Write-Json $ReportPath $report
Write-Output "Codec checks: $(@($results | Where-Object success).Count)/$($results.Count) passed. Report: $ReportPath"
if (-not $success) { throw 'Codec acceptance failed; see the report for each fixture and candidate identity.' }
