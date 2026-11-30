[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'package-common.ps1')
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifacts = Assert-SafeArtifactPath (Join-Path $repo 'artifacts/build-tools-guard') $repo
Reset-ArtifactDirectory $artifacts $repo
$external = Join-Path $artifacts 'external-target'
New-Item -ItemType Directory -Path $external -Force | Out-Null
Write-Utf8File (Join-Path $external 'sentinel.txt') 'guard fixture must preserve this file'
$before = @(Get-PackageFiles $external) | ConvertTo-Json -Depth 5 -Compress
$buildTools = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'MeetingAudioAgent.BuildTools'))
$fixturePrefix = [IO.Path]::GetFullPath((Join-Path $buildTools 'guard-fixtures')).TrimEnd('\') + '\'
$fixture = [IO.Path]::GetFullPath((Join-Path $fixturePrefix ([Guid]::NewGuid().ToString('N'))))
if (-not $fixture.StartsWith($fixturePrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe temporary fixture path.' }
$ancestors = New-Object 'System.Collections.Generic.Stack[string]'
$cursor = $fixture
while ($cursor) {
    $ancestors.Push($cursor)
    $cursor = [IO.Path]::GetDirectoryName($cursor)
}
while ($ancestors.Count -gt 0) {
    $cursor = $ancestors.Pop()
    $item = $null
    try { $item = Get-Item -LiteralPath $cursor -Force -ErrorAction Stop }
    catch [System.Management.Automation.ItemNotFoundException] { }
    if ($null -ne $item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Temporary fixture path contains a link: $cursor"
    }
}
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
$pin = (Get-Content -LiteralPath (Join-Path $repo 'packaging/build-tools.lock.json') -Raw -Encoding UTF8 | ConvertFrom-Json).nsis
$cases = @(
    @{ name = 'archive'; relative = "nsis-bundle-$($pin.compilerVersion).tar.gz" },
    @{ name = 'destination'; relative = "nsis-$($pin.bundleVersion)" },
    @{ name = 'bundle-child'; relative = "nsis-$($pin.bundleVersion)/nsis-bundle" },
    @{ name = 'compiler'; relative = "nsis-$($pin.bundleVersion)/$($pin.compilerRelativePath)" },
    @{ name = 'license'; relative = "nsis-$($pin.bundleVersion)/$($pin.licenseRelativePath)" },
    @{ name = 'unrelated-deep-child'; relative = "nsis-$($pin.bundleVersion)/nsis-bundle/windows/Plugins/guard-junction" }
)
$results = New-Object 'System.Collections.Generic.List[object]'
# A missing early guard must fail the test without performing any network I/O.
function Invoke-WebRequest { throw 'Unexpected download in reparse-guard fixture.' }
try {
    foreach ($case in $cases) {
        $toolsRoot = Join-Path $fixture $case.name
        $junction = [IO.Path]::GetFullPath((Join-Path $toolsRoot $case.relative))
        New-Item -ItemType Directory -Path (Split-Path $junction -Parent) -Force | Out-Null
        New-Item -ItemType Junction -Path $junction -Target $external | Out-Null
        try {
            $rejection = $null
            try { & (Join-Path $PSScriptRoot 'initialize-build-tools.ps1') -ToolsRoot $toolsRoot | Out-Null }
            catch { $rejection = $_.Exception.Message }
            if (-not $rejection -or $rejection -notlike 'Portable tool path contains a link:*') {
                throw "Guard did not reject $($case.name) before download: $rejection"
            }
            $after = @(Get-PackageFiles $external) | ConvertTo-Json -Depth 5 -Compress
            if ($after -cne $before) { throw "External junction target changed for $($case.name)." }
            $results.Add([pscustomobject]@{ scenario = $case.name; rejected = $true; externalTargetUnchanged = $true })
        } finally {
            # Delete only the junction itself, never its external target.
            [IO.Directory]::Delete($junction)
        }
    }
} finally {
    # Resolve and verify the exact temporary path before recursive cleanup.
    $cleanup = [IO.Path]::GetFullPath($fixture)
    if (-not $cleanup.StartsWith($fixturePrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe fixture cleanup path.' }
    $pending = New-Object 'System.Collections.Generic.Stack[string]'
    $pending.Push($cleanup)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        foreach ($item in @(Get-ChildItem -LiteralPath $directory -Force)) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Refusing cleanup with a remaining link: $($item.FullName)" }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
        }
    }
    Remove-Item -LiteralPath $cleanup -Recurse -Force
}
$result = [ordered]@{
    testedUtc = [DateTime]::UtcNow.ToString('o'); scenarios = $results.ToArray()
    unexpectedDownloadAttempted = $false; externalTargetUnchanged = $true; realToolTreeModified = $false
}
Write-Utf8File (Join-Path $artifacts 'result.json') ($result | ConvertTo-Json -Depth 6)
Write-Output ($result | ConvertTo-Json -Depth 6)
