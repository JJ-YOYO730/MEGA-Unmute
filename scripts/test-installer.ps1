[CmdletBinding()]
param([string]$Version = '0.19.0', [string]$InstallerPath, [string]$PayloadDirectory, [switch]$VersionedPublish)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'package-common.ps1')
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw 'Version must have three or four numeric parts.' }
if (-not $InstallerPath) {
    $filePrefix = Get-ReleaseFilePrefix $Version
    $InstallerPath = Join-Path $repo "artifacts/releases/$Version/$filePrefix-Setup.exe"
}
if (-not $PayloadDirectory) {
    $PayloadDirectory = Join-Path $repo $(if ($VersionedPublish) { "artifacts/publish/$Version/win-x64" } else { 'artifacts/publish/win-x64' })
}
$sandboxRelative = if ($VersionedPublish) { "artifacts/validation/$Version/installer-smoke" } else { 'artifacts/installer-smoke' }
$sandbox = Assert-SafeArtifactPath (Join-Path $repo $sandboxRelative) $repo
Reset-ArtifactDirectory $sandbox $repo
$target = Join-Path $sandbox 'MeetingAudioAgent'
$registry = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\MeetingAudioAgent'
function Get-RegistrySnapshot {
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey('CurrentUser', 'Registry64')
    try {
        $key = $root.OpenSubKey($registry)
        if ($null -eq $key) { return '<absent>' }
        try {
            $values = [ordered]@{}
            foreach ($name in ($key.GetValueNames() | Sort-Object)) {
                $values[$name] = @{
                    kind = [string]$key.GetValueKind($name)
                    value = $key.GetValue($name, $null, 'DoNotExpandEnvironmentNames')
                }
            }
            return ($values | ConvertTo-Json -Depth 4 -Compress)
        } finally { $key.Dispose() }
    } finally { $root.Dispose() }
}
$registryBefore = Get-RegistrySnapshot
function Get-ShortcutSnapshot {
    $desktop = [Environment]::GetFolderPath('Desktop')
    $programs = [Environment]::GetFolderPath('Programs')
    $paths = @(
        (Join-Path $desktop '录音助理.lnk'), (Join-Path $programs '录音助理/录音助理.lnk'),
        (Join-Path $programs '录音助理/卸载录音助理.lnk'),
        (Join-Path $desktop 'Unmute.lnk'), (Join-Path $programs 'Unmute/Unmute.lnk'),
        (Join-Path $programs 'Unmute/卸载 Unmute.lnk')
    )
    return (@($paths | ForEach-Object {
        if (Test-Path -LiteralPath $_ -PathType Leaf) { "$_ : $((Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash)" }
        else { "$_ : <absent>" }
    }) -join "`n")
}
$shortcutsBefore = Get-ShortcutSnapshot
function Invoke-InstallerProcess([string]$Executable, [string]$Arguments) {
    $process = Start-Process -FilePath $Executable -ArgumentList $Arguments -WindowStyle Hidden -PassThru -Wait
    return $process.ExitCode
}
$exitCode = Invoke-InstallerProcess $InstallerPath ('/S /EXTRACTONLY /D=' + $target)
if ($exitCode -ne 0) { throw "Installer extraction test failed with exit $exitCode" }
$files = @(Get-PackageFiles $PayloadDirectory)
foreach ($file in $files) {
    $destination = Join-Path $target $file.path
    if (-not (Test-Path -LiteralPath $destination -PathType Leaf) -or
        (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant() -ne $file.sha256) {
        throw "Installer extracted content mismatch: $($file.path)"
    }
}
if ((Get-RegistrySnapshot) -cne $registryBefore -or (Get-ShortcutSnapshot) -cne $shortcutsBefore) {
    throw 'Extraction mode changed user registry or shortcuts.'
}
$exitCode = Invoke-InstallerProcess $InstallerPath ('/S /EXTRACTONLY /D=' + $target)
if ($exitCode -ne 0) { throw "Same-mode reinstall failed with exit $exitCode" }
foreach ($file in $files) {
    if ((Get-FileHash -LiteralPath (Join-Path $target $file.path) -Algorithm SHA256).Hash.ToLowerInvariant() -ne $file.sha256) {
        throw "Reinstall changed payload integrity: $($file.path)"
    }
}
# The uninstaller removes only compiled payload members, preserving unrelated files.
$sentinel = Join-Path $target '用户自存文件-必须保留.txt'
Write-Utf8File $sentinel 'keep unrelated file'
$sentinelHash = (Get-FileHash -LiteralPath $sentinel -Algorithm SHA256).Hash
$uninstaller = Join-Path $target 'Uninstall.exe'
$exitCode = Invoke-InstallerProcess $uninstaller ('/S _?=' + $target)
if ($exitCode -ne 0) { throw "Uninstaller extraction test failed with exit $exitCode" }
foreach ($file in $files) {
    if (Test-Path -LiteralPath (Join-Path $target $file.path)) { throw "Uninstaller left payload member: $($file.path)" }
}
if (-not (Test-Path -LiteralPath $sentinel) -or (Get-FileHash -LiteralPath $sentinel -Algorithm SHA256).Hash -ne $sentinelHash) {
    throw 'Uninstaller removed or modified unrelated user file.'
}
if ((Get-RegistrySnapshot) -cne $registryBefore -or (Get-ShortcutSnapshot) -cne $shortcutsBefore) {
    throw 'Extraction uninstall changed user registry or shortcuts.'
}
# In-place extraction uninstaller intentionally leaves itself while running.
Remove-Item -LiteralPath $uninstaller -Force

# A directory without the product marker must not be overwritten.
$exitCode = Invoke-InstallerProcess $InstallerPath ('/S /EXTRACTONLY /D=' + $target)
if ($exitCode -eq 0) { throw 'Installer accepted a nonempty directory without its product marker.' }
if ((Get-FileHash -LiteralPath $sentinel -Algorithm SHA256).Hash -ne $sentinelHash) { throw 'Directory guard altered sentinel.' }

# Junction targets must also be rejected before any payload write.
$junctionRoot = Join-Path $sandbox 'junction-root'
$junctionTarget = Join-Path $junctionRoot 'MeetingAudioAgent'
New-Item -ItemType Directory -Path $junctionRoot -Force | Out-Null
New-Item -ItemType Junction -Path $junctionTarget -Target $target | Out-Null
try {
    $exitCode = Invoke-InstallerProcess $InstallerPath ('/S /EXTRACTONLY /D=' + $junctionTarget)
    if ($exitCode -eq 0) { throw 'Installer accepted a directory junction.' }
    if ((Get-FileHash -LiteralPath $sentinel -Algorithm SHA256).Hash -ne $sentinelHash) { throw 'Junction guard altered sentinel.' }
} finally { [IO.Directory]::Delete($junctionTarget) }
$result = [ordered]@{
    testedUtc = [DateTime]::UtcNow.ToString('o'); installer = [IO.Path]::GetFullPath($InstallerPath)
    payloadFilesVerified = $files.Count; extractIntegrity = $true; uninstallPayloadOnly = $true
    sameModeReinstall = $true
    unrelatedFilePreserved = $true; nonemptyDirectoryRejected = $true; junctionRejected = $true
    userRegistryUnchanged = $true; userShortcutsUnchanged = $true; realProgramsInstallPerformed = $false
}
Write-Utf8File (Join-Path $sandbox 'result.json') ($result | ConvertTo-Json -Depth 5)
Write-Output ($result | ConvertTo-Json -Depth 5)
