# Run on an interactive Windows desktop. Use a synthetic WAV (mono PCM16 16kHz,
# 60 seconds) and the corresponding MP3. Requires a Release build with UiTests=true
# and the offline voice model. Each pass must start with a new isolated data root.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$App,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$exe = Get-Item -LiteralPath $App
$build = $exe.VersionInfo.ProductVersion
$props = [xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\Directory.Build.props') -Raw)
$version = [string]$props.Project.PropertyGroup.Version
if ($build.Split('+')[0] -ne $version) { throw "Expected $version, got $build" }
$fixtures = @('fixture.wav','fixture.mp3') | ForEach-Object { Get-Item -LiteralPath (Join-Path $FixtureDirectory $_) }
$required = @(
    'library-a-audio', 'a-to-b-suspended', 'a-to-b-interactive', 'a-to-b-document', 'a-to-b-audio',
    'b-timestamp-audio', 'b-correct-offset', 'ignore-delayed-a-document', 'b-isolated-controls',
    'reject-stale-a-edit', 'b-edits-only-b', 'b-to-a-document', 'a-position-draft-restored',
    'reenter-a-fresh-revision', 'reenter-reject-late-reply', 'reject-old-revision-of-same-meeting',
    'reenter-a-audio', 'same-name-c-document', 'same-name-c-audio', 'rapid-return-a-audio',
    'receipt-timeout-shows-target', 'timeout-c-audio', 'after-timeout-a-document',
    'drag-effective-3x', 'drag-effective-2.5x', 'speaker-dropdown-23', 'speaker-search',
    'speaker-single-view-listen', 'speaker-multi-draft', 'speaker-multi-apply', 'search-respects-listen-filter',
    'speaker-report-partition', 'speaker-report-filter', 'speaker-match-opt-in', 'speaker-match-single-no-learning',
    'speaker-report-clear', 'speaker-preview-no-write', 'speaker-match-leaves-filter',
    'speaker-match-confirmed-only', 'speaker-match-undo-restores-filter', 'same-meeting-refresh-keeps-more',
    'batch-one-page', 'batch-all-pages', 'mark-speaker-visible', 'new-anchor-resets-batch', 'sentence-effective-2x',
    'drag-resumes', 'speed-2x', 'continues-into-next-speaker', 'only-listen-skips-other-speaker',
    'assignment-survives-refresh', 'batch-selected-only', 'voice-learning', 'loop-return'
)
for ($pass = 1; $pass -le 2; $pass++) {
    $folder = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory "pass-$pass")).FullName
    foreach ($file in $fixtures) { Copy-Item -LiteralPath $file.FullName -Destination $folder }
    $profile = Join-Path $folder 'profile'
    $process = Start-Process -FilePath $exe.FullName -WorkingDirectory $exe.DirectoryName -WindowStyle Hidden -PassThru -ArgumentList @(
        '--ui-actions', ('"{0}"' -f $folder), '--transcript-review-only', '--data-dir', ('"{0}"' -f $profile), '--no-tray'
    )
    if (!$process.WaitForExit(240000)) { throw "Transcript test timed out. See $folder" }
    if ($process.ExitCode -ne 0) { throw "UI test failed with exit code $($process.ExitCode). See $folder" }
    $report = Get-Content -LiteralPath (Join-Path $folder 'ui-actions-transcript-review.json') -Encoding UTF8 -Raw | ConvertFrom-Json
    if ($report.version -ne $version -or $report.success -ne $true -or @($report.skipped).Count -or
        @($report.results | Where-Object { $_.pass -ne $true }).Count) { throw "Failed or skipped checks. See $folder" }
    foreach ($name in $required) {
        if ($name -notin $report.results.name) { throw "Missing UI check $name" }
    }
    foreach ($check in ($report.results | Where-Object { $_.name -like '*-audio' })) {
        $track = $check.detail
        if ($track.actual.Count -ne 1 -or $track.actual[0] -ne $track.expected -or $track.lastMs -le $track.firstMs -or
            ($check.name -in @('a-to-b-audio','b-timestamp-audio') -and $track.expected -notlike '*.mp3')) {
            throw "Playback proof failed for $($check.name)"
        }
    }
    "PASS $pass | $build | $($report.results.Count) checks, no skips | $folder"
}
