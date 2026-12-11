$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$fixture = Join-Path $root ('Temp\DeploymentTests\Cleanup-' + [guid]::NewGuid().ToString('N'))
$deployRoot = Join-Path $fixture 'HBOX_deploy'
$cleanup = Join-Path $root 'Tools\Deployment\Clear-HboxPreviousBuilds.ps1'
$live = Join-Path $fixture 'HBOX'
function Assert($condition, [string]$message) { if (!$condition) { throw $message }; Write-Host "PASS: $message" }
function New-Backup([string]$name) {
    $path = Join-Path $deployRoot $name
    New-Item -ItemType Directory -Path (Join-Path $path 'HBOX_Data\empty') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $path 'HBOX.exe') -Value 'fixture'
    Set-Content -LiteralPath (Join-Path $path 'HBOX_Data\asset') -Value 'asset'
    $files = @(Get-ChildItem -LiteralPath $path -File -Recurse | ForEach-Object {
        @{ path = $_.FullName.Substring($path.Length + 1); sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
    })
    @{ files = $files; directories = @('HBOX_Data', 'HBOX_Data\empty') } | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath (Join-Path $path '.hbox-build-manifest.json') -Encoding UTF8
    $path
}
New-Item -ItemType Directory -Path $live -Force | Out-Null
$keep = New-Backup 'previous-20261210-100000-aaaaaaaa'
$old = New-Backup 'previous-20261209-100000-bbbbbbbb'
# Even a folder dated later than the current deployment must not displace its backup.
$future = New-Backup 'previous-20271210-100000-cccccccc'
$recovery = New-Backup 'previous-20261208-100000-dddddddd'
New-Item -ItemType Directory -Path (Join-Path $recovery 'Vault') | Out-Null
Set-Content -LiteralPath (Join-Path $recovery 'Vault\recording.mp4') -Value 'preserve'
$extraFile = New-Backup 'previous-20261207-100000-eeeeeeee'
Set-Content -LiteralPath (Join-Path $extraFile 'hbox.json') -Value 'preserve'
$noManifest = Join-Path $deployRoot 'previous-20261206-100000-ffffffff'
New-Item -ItemType Directory -Path $noManifest | Out-Null
$invalidManifest = New-Backup 'previous-20261205-100000-11111111'
Set-Content -LiteralPath (Join-Path $invalidManifest '.hbox-build-manifest.json') -Value '{"files":[{"path":"..\\escape","sha256":"bad"}]}'
$incoming = Join-Path $deployRoot 'incoming\20261209-100000-22222222\build'
New-Item -ItemType Directory -Path $incoming -Force | Out-Null
Set-Content -LiteralPath (Join-Path $incoming 'pending') -Value 'preserve'
$linked = New-Backup 'previous-20261204-100000-33333333'
New-Item -ItemType Junction -Path (Join-Path $linked 'link') -Target $live | Out-Null
Set-Content -LiteralPath (Join-Path $live 'recording.mp4') -Value 'preserve'
& $cleanup -ProductionPath $live -KeepBackup $keep
Assert (Test-Path -LiteralPath $keep) 'cleanup retains the explicitly selected immediate rollback build'
Assert (!(Test-Path -LiteralPath $old) -and !(Test-Path -LiteralPath $future)) 'cleanup removes older eligible builds, independent of timestamps'
Assert ((Get-Content -LiteralPath (Join-Path $recovery 'Vault\recording.mp4')) -eq 'preserve') 'cleanup preserves unlisted recovery directories and recordings'
Assert (Test-Path -LiteralPath (Join-Path $extraFile 'hbox.json')) 'cleanup preserves unlisted runtime files'
Assert ((Test-Path -LiteralPath $noManifest) -and (Test-Path -LiteralPath $invalidManifest)) 'cleanup preserves missing or invalid manifests'
Assert ((Test-Path -LiteralPath $linked) -and (Test-Path -LiteralPath (Join-Path $live 'recording.mp4'))) 'cleanup refuses junctions and leaves their target untouched'
Assert (Test-Path -LiteralPath (Join-Path $incoming 'pending')) 'cleanup leaves incoming builds untouched'
$rejected = $false
try { & $cleanup -ProductionPath $live -KeepBackup (Join-Path $fixture 'outside') } catch { $rejected = $true }
Assert $rejected 'cleanup refuses a rollback path outside the deployment root'
$rejected = $false
try { & $cleanup -ProductionPath $live -KeepBackup (Join-Path $deployRoot 'previous-20261210-100000-44444444') } catch { $rejected = $true }
Assert $rejected 'cleanup refuses to delete anything without an existing rollback build'
Write-Host 'Cleanup safety fixtures retained:' $fixture
