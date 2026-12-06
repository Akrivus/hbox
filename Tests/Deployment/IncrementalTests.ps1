$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$fixture = Join-Path $root ('Temp\DeploymentTests\Incremental-' + [guid]::NewGuid().ToString('N'))
$source = Join-Path $fixture 'source'
$live = Join-Path $fixture 'HBOX'
function Assert($condition, [string]$message) { if (!$condition) { throw $message }; Write-Host "PASS: $message" }
function Stage([switch]$FullTransfer, [string]$ResumeRelease) {
    $options = @{ BuildPath = $source; RemoteDesktop = $fixture; InterPacketGapMs = 0; PassThru = $true; FullTransfer = $FullTransfer }
    if ($ResumeRelease) { $options.ResumeRelease = $ResumeRelease }
    & (Join-Path $root 'Tools\Deployment\Stage-Hbox.ps1') @options
}
function Prepare($release) {
    $output = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $release.PackagePath 'Prepare-HboxRelease.ps1') -ProductionPath $live 2>&1
    $code = $LASTEXITCODE
    $output | Out-Host
    if ($code -ne 0) { throw ($output -join "`n") }
}
New-Item -ItemType Directory -Path (Join-Path $source 'HBOX_Data'),(Join-Path $source 'empty') -Force | Out-Null
[IO.File]::WriteAllBytes((Join-Path $source 'HBOX.exe'), [Text.Encoding]::UTF8.GetBytes('exe'))
[IO.File]::WriteAllBytes((Join-Path $source 'HBOX_Data\code.dll'), [Text.Encoding]::UTF8.GetBytes('code-A'))
[IO.File]::WriteAllBytes((Join-Path $source 'HBOX_Data\asset.bin'), [byte[]]::new(8MB))
Set-Content -LiteralPath (Join-Path $source 'HBOX_Data\obsolete.bin') -Value 'old'

# First install has no base manifest: full payload, then normal preparation.
$first = Stage
Assert ($first.Transfer.mode -eq 'full' -and $first.Transfer.uploadedFiles -eq 4) 'first release falls back to a full transfer'
Prepare $first
Copy-Item -LiteralPath (Join-Path $first.PackagePath 'build') -Destination $live -Recurse
Copy-Item -LiteralPath (Join-Path $first.PackagePath 'manifest.json') -Destination (Join-Path $live '.hbox-build-manifest.json')
New-Item -ItemType Directory -Path (Join-Path $live 'Vault') | Out-Null
Set-Content -LiteralPath (Join-Path $live 'Vault\keep.txt') -Value 'persistent'

$unchanged = Stage
Assert ($unchanged.Transfer.uploadedFiles -eq 0 -and $unchanged.Transfer.uploadedBytes -eq 0) 'unchanged release uploads no build files'
Prepare $unchanged

$code = Join-Path $source 'HBOX_Data\code.dll'
$timestamp = (Get-Item -LiteralPath $code).LastWriteTimeUtc
[IO.File]::WriteAllBytes($code, [Text.Encoding]::UTF8.GetBytes('code-B'))
(Get-Item -LiteralPath $code).LastWriteTimeUtc = $timestamp
(Get-Item -LiteralPath (Join-Path $source 'HBOX_Data\asset.bin')).LastWriteTimeUtc = [DateTime]::UtcNow
Remove-Item -LiteralPath (Join-Path $source 'HBOX_Data\obsolete.bin')
$unicodeName = ([string][char]0x65B0) + '.txt'
[IO.File]::WriteAllText((Join-Path $source "HBOX_Data\$unicodeName"), 'new')
$delta = Stage
Assert ($delta.Transfer.mode -eq 'incremental' -and $delta.Transfer.uploadedFiles -eq 2 -and $delta.Transfer.uploadedBytes -eq 9) 'same-size same-time code change and new Unicode file are the only uploaded bytes'
Assert ($delta.Transfer.reusedFiles -eq 2 -and $delta.Transfer.reusedBytes -ge 8MB) 'timestamp-only asset change is reused by content hash'
Assert (!(Test-Path -LiteralPath (Join-Path $delta.PackagePath 'build\HBOX_Data\asset.bin'))) 'unchanged asset is not transferred through the share'
Prepare $delta
Assert ((Get-FileHash -LiteralPath (Join-Path $delta.PackagePath 'build\HBOX_Data\code.dll')).Hash -eq (Get-FileHash -LiteralPath $code).Hash) 'prepared code matches the new content'
Assert ((Get-FileHash -LiteralPath (Join-Path $delta.PackagePath 'build\HBOX_Data\asset.bin')).Hash -eq (Get-FileHash -LiteralPath (Join-Path $source 'HBOX_Data\asset.bin')).Hash) 'unchanged asset is copied and verified locally'
Assert (!(Test-Path -LiteralPath (Join-Path $delta.PackagePath 'build\HBOX_Data\obsolete.bin'))) 'deleted build files do not carry forward'
Assert (Test-Path -LiteralPath (Join-Path $delta.PackagePath 'build\empty') -PathType Container) 'empty build directories are preserved'
Assert (!(Test-Path -LiteralPath (Join-Path $delta.PackagePath 'build\Vault'))) 'runtime data is not used as build content'

# Reused files are independent copies, so writes to a candidate cannot mutate live files.
[IO.File]::WriteAllText((Join-Path $delta.PackagePath 'build\HBOX_Data\asset.bin'), 'candidate write')
Assert ((Get-Item -LiteralPath (Join-Path $live 'HBOX_Data\asset.bin')).Length -eq 8MB) 'staged copies do not share mutable file contents with production'

$full = Stage -FullTransfer
Assert ($full.Transfer.reusedFiles -eq 0 -and $full.Transfer.uploadedFiles -eq 4) 'FullTransfer bypasses reuse for recovery'
Prepare $full

# Corrupt base content is caught by full candidate verification, before any stop/switch.
$corrupt = Stage
[IO.File]::WriteAllText((Join-Path $live 'HBOX_Data\asset.bin'), 'corrupt base')
$rejected = $false
try { Prepare $corrupt } catch { $rejected = $_ -match 'Checksum mismatch' }
Assert $rejected 'modified installed content is rejected before activation'
Assert ((Get-Content -LiteralPath (Join-Path $live 'Vault\keep.txt')) -eq 'persistent') 'failed preparation leaves runtime data untouched'

# Candidate traversal and stale extra files are rejected before activation.
$traversal = Stage -FullTransfer
$manifestPath = Join-Path $traversal.PackagePath 'manifest.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$manifest.files[0].path = '..\escape.txt'
$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
$rejected = $false
try { Prepare $traversal } catch { $rejected = $_ -match 'Invalid release path' }
Assert $rejected 'manifest traversal is rejected'

$resume = Stage -FullTransfer
Remove-Item -LiteralPath (Join-Path $resume.PackagePath 'manifest.json')
# JSON formatting differences between PowerShell 5 and 7 do not change the source.
$record = Join-Path $resume.PackagePath 'source-manifest.json'
$json = Get-Content -LiteralPath $record -Raw -Encoding UTF8 | ConvertFrom-Json
$json | ConvertTo-Json -Depth 6 -Compress | Set-Content -LiteralPath $record -Encoding UTF8
$resumed = Stage -FullTransfer -ResumeRelease $resume.Release
Assert ($resumed.Release -eq $resume.Release) 'interrupted staging resumes the same unchanged source'
Remove-Item -LiteralPath (Join-Path $resume.PackagePath 'manifest.json')
[IO.File]::WriteAllText($code, 'changed-again')
$rejected = $false
try { Stage -ResumeRelease $resume.Release } catch { $rejected = $_ -match 'source changed' }
Assert $rejected 'resume rejects a different source build'
Write-Host 'All incremental staging checks passed. Fixture retained:' $fixture
