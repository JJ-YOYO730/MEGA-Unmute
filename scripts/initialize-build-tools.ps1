[CmdletBinding()]
param([string]$ToolsRoot = (Join-Path $env:LOCALAPPDATA 'MeetingAudioAgent.BuildTools'))
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$toolLock = Get-Content -LiteralPath (Join-Path $repo 'packaging/build-tools.lock.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$pin = $toolLock.nsis
$ToolsRoot = [IO.Path]::GetFullPath($ToolsRoot)
$allowedRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'MeetingAudioAgent.BuildTools')).TrimEnd('\')
if ($ToolsRoot -ne $allowedRoot -and -not $ToolsRoot.StartsWith($allowedRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Portable build tools must stay in LocalAppData/MeetingAudioAgent.BuildTools.'
}
function Assert-PortableToolPath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ($full -ne $allowedRoot -and -not $full.StartsWith($allowedRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Portable tool path escapes the build-tools directory: $full"
    }
    # Inspect ancestors from the volume root down, so inspection never enters
    # an existing junction before rejecting that junction itself.
    $ancestors = New-Object 'System.Collections.Generic.Stack[string]'
    $cursor = $full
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
            throw "Portable tool path contains a link: $cursor"
        }
    }
}

function Assert-PortableToolTree([string]$Path) {
    Assert-PortableToolPath $Path
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { return }
    $pending = New-Object 'System.Collections.Generic.Stack[string]'
    $pending.Push($Path)
    while ($pending.Count -gt 0) {
        # Deliberately enumerate one directory at a time. Never use -Recurse:
        # every child is checked before a directory is added to the queue.
        foreach ($item in @(Get-ChildItem -LiteralPath $pending.Pop() -Force -ErrorAction Stop)) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Portable tool path contains a link: $($item.FullName)"
            }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
        }
    }
}

$archive = [IO.Path]::GetFullPath((Join-Path $ToolsRoot "nsis-bundle-$($pin.compilerVersion).tar.gz"))
$destination = [IO.Path]::GetFullPath((Join-Path $ToolsRoot "nsis-$($pin.bundleVersion)"))
$compiler = [IO.Path]::GetFullPath((Join-Path $destination $pin.compilerRelativePath))
$license = [IO.Path]::GetFullPath((Join-Path $destination $pin.licenseRelativePath))
foreach ($path in @($ToolsRoot, $archive, $destination, $compiler, $license)) { Assert-PortableToolPath $path }
Assert-PortableToolTree $destination
New-Item -ItemType Directory -Path $ToolsRoot -Force | Out-Null

# Only fetch the pinned, portable compiler bundle. Never run a tool installer.
if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) {
    Invoke-WebRequest -Uri $pin.url -OutFile $archive
}
$actual = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $pin.sha256) { throw "NSIS portable archive SHA-256 mismatch: $actual" }
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    $entries = @(& tar.exe -tf $archive)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot list NSIS portable archive.' }
    foreach ($entry in $entries) {
        if ($entry -notmatch '^nsis-bundle/' -or $entry -match '(^|[/\\])\.\.([/\\]|$)' -or $entry -match '^[A-Za-z]:') {
            throw "Unsafe compiler archive path: $entry"
        }
    }
    # Tar can contain symbolic links; reject those before extraction as well.
    $listing = @(& tar.exe -tvf $archive)
    if ($LASTEXITCODE -ne 0 -or @($listing | Where-Object { $_ -match '^[lh]' }).Count -gt 0) {
        throw 'Compiler archive listing failed or contains links.'
    }
    # The archive's link checks cannot protect an existing extraction target.
    # Reject any pre-existing reparse point immediately before invoking tar.
    foreach ($path in @($archive, $destination, $compiler, $license)) { Assert-PortableToolPath $path }
    Assert-PortableToolTree $destination
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    & tar.exe -xf $archive -C $destination
    if ($LASTEXITCODE -ne 0) { throw 'Cannot extract NSIS portable archive.' }
}
foreach ($path in @($archive, $destination, $compiler, $license)) { Assert-PortableToolPath $path }
Assert-PortableToolTree $destination
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) { throw 'Portable compiler is absent.' }
if (-not (Test-Path -LiteralPath $license -PathType Leaf)) { throw 'Portable compiler license is absent.' }
if ((Get-FileHash -LiteralPath $compiler -Algorithm SHA256).Hash.ToLowerInvariant() -ne $pin.compilerSha256) {
    throw 'Portable compiler SHA-256 mismatch.'
}
Write-Output ([IO.Path]::GetFullPath($compiler))
