[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'package-common.ps1')
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$fixture = Assert-SafeArtifactPath (Join-Path $repo 'artifacts/packaging-fixture') $repo
Reset-ArtifactDirectory $fixture $repo
$payload = Join-Path $fixture 'payload'
$generated = Join-Path $fixture 'generated'
New-Item -ItemType Directory -Path (Join-Path $payload '子目录'), $generated -Force | Out-Null
Write-Utf8File (Join-Path $payload 'fixture.txt') 'installer fixture, no personal data'
Write-Utf8File (Join-Path $payload '子目录/中文文件.txt') '目录与中文文件提取测试'
$install = @()
$guard = @()
$unGuard = @()
$uninstall = @()
foreach ($file in @(Get-PackageFiles $payload)) {
    $relative = $file.path.Replace('/', '\')
    $parent = [IO.Path]::GetDirectoryName($relative)
    $destination = '$INSTDIR'
    if ($parent) { $destination += '\' + $parent }
    $install += ('SetOutPath "' + $destination + '"'), ('File "${PUBLISH_DIR}\' + $relative + '"')
    $guard += ('Push "$INSTDIR\' + $relative + '"'), 'Call GuardPath'
    $unGuard += ('Push "$INSTDIR\' + $relative + '"'), 'Call un.GuardPath'
    $uninstall += 'ClearErrors', ('Delete "$INSTDIR\' + $relative + '"'), 'IfErrors 0 +2', 'IntOp $FailedDeletes $FailedDeletes + 1'
}
$uninstall += 'RMDir "$INSTDIR\子目录"'
Write-Utf8File (Join-Path $generated 'payload-install.nsh') ($install -join "`n")
Write-Utf8File (Join-Path $generated 'payload-guard.nsh') ($guard -join "`n")
Write-Utf8File (Join-Path $generated 'payload-uninstall-guard.nsh') ($unGuard -join "`n")
Write-Utf8File (Join-Path $generated 'payload-uninstall.nsh') ($uninstall -join "`n")
$compiler = & (Join-Path $PSScriptRoot 'initialize-build-tools.ps1')
$installer = Join-Path $fixture 'fixture-Setup.exe'
$previousNsisDir = $env:NSISDIR
try {
    $env:NSISDIR = Split-Path $compiler -Parent
    & $compiler /NOCONFIG /INPUTCHARSET UTF8 /V2 /DRELEASE_VERSION=0.0.0 /DPRODUCT_VERSION=0.0.0.0 `
        "/DPUBLISH_DIR=$payload" "/DGENERATED_DIR=$generated" "/DOUTPUT_FILE=$installer" /DESTIMATED_KB=1 `
        (Join-Path $repo 'packaging/installer.nsi')
    if ($LASTEXITCODE -ne 0) { throw 'NSIS fixture compilation failed.' }
} finally { $env:NSISDIR = $previousNsisDir }
& (Join-Path $PSScriptRoot 'test-installer.ps1') -Version '0.0.0' -InstallerPath $installer -PayloadDirectory $payload
