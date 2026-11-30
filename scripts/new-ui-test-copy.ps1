param([Parameter(Mandatory=$true)][string]$Destination)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = Join-Path $root 'artifacts/migration-build/claude-mra/data3'
$target = [IO.Path]::GetFullPath($Destination)
$allowed = [IO.Path]::GetFullPath((Join-Path $root 'artifacts')) + [IO.Path]::DirectorySeparatorChar
if (!$target.StartsWith($allowed, [StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $target)) { throw 'Use a new directory under artifacts.' }
New-Item -ItemType Directory -Path $target | Out-Null
Copy-Item -Path (Join-Path $source '*') -Destination $target -Recurse
Get-ChildItem -LiteralPath $target -Recurse -File | ForEach-Object { $_.IsReadOnly = $false }
$settings = Join-Path $target 'capture-settings.json'
$value = Get-Content -LiteralPath $settings -Raw -Encoding UTF8 | ConvertFrom-Json
$value | Add-Member -NotePropertyName AutoRecordMeetings -NotePropertyValue $false -Force
$value | ConvertTo-Json -Depth 50 | Set-Content -LiteralPath $settings -Encoding UTF8
$settings = Join-Path $target 'settings.json'
$value = Get-Content -LiteralPath $settings -Raw -Encoding UTF8 | ConvertFrom-Json
foreach ($name in @('AutoGenerateMinutes', 'AutoProcessNewRecordings')) { $value | Add-Member -NotePropertyName $name -NotePropertyValue $false -Force }
foreach ($name in @('ApiBaseUrl', 'TextApiBaseUrl')) { $value | Add-Member -NotePropertyName $name -NotePropertyValue '' -Force }
$value | ConvertTo-Json -Depth 50 | Set-Content -LiteralPath $settings -Encoding UTF8
New-Item -ItemType Directory -Path (Join-Path $target 'fixture-media') | Out-Null
$audio = Join-Path $root 'artifacts/verification/0.19.0/work/ui-actions-delivery/fixture-media/synthetic-silence.wav'
Copy-Item -LiteralPath $audio -Destination (Join-Path $target 'fixture-media/synthetic-silence.wav')
Set-Content -LiteralPath (Join-Path $target '.unmute-test-copy') -Value 'isolated data3 copy' -Encoding UTF8
python (Join-Path $PSScriptRoot 'prepare-ui-test-copy.py') $target
if ($LASTEXITCODE -ne 0) { throw 'Offline fixture preparation failed.' }
