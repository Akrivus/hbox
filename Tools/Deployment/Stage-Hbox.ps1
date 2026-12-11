[CmdletBinding()]
param(
    [string]$BuildPath = 'C:\Users\akriv\Desktop\HBOx_build',
    [string]$RemoteDesktop = '\\DESKTOP-RB232N0\Users\polbot\Desktop',
    [string]$InstalledBuildPath,
    [ValidateRange(0, 10000)][int]$InterPacketGapMs = 10,
    [switch]$PassThru,
    [switch]$FullTransfer,
    [ValidatePattern('^\d{8}-\d{6}-[a-f0-9]{8}$')][string]$ResumeRelease
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseFiles.ps1')
$BuildPath = (Resolve-Path -LiteralPath $BuildPath).Path.TrimEnd('\')
if (!$InstalledBuildPath) { $InstalledBuildPath = Join-Path $RemoteDesktop 'HBOX' }
if (!(Test-Path -LiteralPath (Join-Path $BuildPath 'HBOX.exe')) -or !(Test-Path -LiteralPath (Join-Path $BuildPath 'HBOX_Data'))) { throw 'Build must contain HBOX.exe and HBOX_Data.' }
$entries = @(Get-ChildItem -LiteralPath $BuildPath -Recurse -Force)
if (@($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'Build source must not contain links.' }
Write-Host 'Hashing local build to identify changed files...'
$files = @($entries | Where-Object { !$_.PSIsContainer } | Sort-Object FullName | ForEach-Object {
    [pscustomobject]@{ path = $_.FullName.Substring($BuildPath.Length + 1); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash; size = $_.Length }
})
$directories = @($entries | Where-Object PSIsContainer | Sort-Object FullName | ForEach-Object { $_.FullName.Substring($BuildPath.Length + 1) })
$sourceManifest = [ordered]@{ files = $files; directories = $directories }
$null = Get-HboxReleaseFileMap $sourceManifest $BuildPath
$sourceText = $sourceManifest | ConvertTo-Json -Depth 6
$release = if ($ResumeRelease) { $ResumeRelease } else { (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8) }
$package = Join-Path $RemoteDesktop "HBOX_deploy\incoming\$release"
$destination = Join-Path $package 'build'
$sourceRecord = Join-Path $package 'source-manifest.json'
if ($ResumeRelease) {
    if (!(Test-Path -LiteralPath $destination -PathType Container) -or (Test-Path -LiteralPath (Join-Path $package 'manifest.json')) -or !(Test-Path -LiteralPath $sourceRecord)) { throw 'ResumeRelease requires an incomplete staging folder with its source manifest.' }
    $originalSource = Get-Content -LiteralPath $sourceRecord -Raw -Encoding UTF8 | ConvertFrom-Json
    $null = Get-HboxReleaseFileMap $originalSource $BuildPath
    if ((Get-HboxSourceFingerprint $originalSource) -ne (Get-HboxSourceFingerprint $sourceManifest)) { throw 'Build source changed since staging started. Start a new release.' }
} else {
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    $sourceText | Set-Content -LiteralPath $sourceRecord -Encoding UTF8
}
$baseManifest = $null
$base = @{}
$installedManifest = Join-Path $InstalledBuildPath '.hbox-build-manifest.json'
if (!$FullTransfer -and (Test-Path -LiteralPath $installedManifest)) {
    $baseManifest = Get-Content -LiteralPath $installedManifest -Raw -Encoding UTF8 | ConvertFrom-Json
    # Only read the small installed manifest across SMB, never the asset contents.
    $base = Get-HboxReleaseFileMap $baseManifest $BuildPath
}
$reuse = @($files | Where-Object { $base.ContainsKey($_.path) -and $base[$_.path].sha256 -eq $_.sha256 })
$upload = @($files | Where-Object { !$base.ContainsKey($_.path) -or $base[$_.path].sha256 -ne $_.sha256 })
$summary = [ordered]@{
    mode = $(if ($base.Count -and !$FullTransfer) { 'incremental' } else { 'full' })
    uploadedFiles = $upload.Count
    uploadedBytes = [long](($upload | Measure-Object size -Sum).Sum)
    reusedFiles = $reuse.Count
    reusedBytes = [long](($reuse | Measure-Object size -Sum).Sum)
    totalFiles = $files.Count
    totalBytes = [long](($files | Measure-Object size -Sum).Sum)
    baseRelease = $baseManifest.release
}
Write-Host ("Build payload: upload {0} files ({1:N2} MiB); reuse {2} files ({3:N2} MiB) on production." -f $upload.Count, ($summary.uploadedBytes / 1MB), $reuse.Count, ($summary.reusedBytes / 1MB))
foreach ($group in ($upload | Group-Object { Split-Path $_.path -Parent })) {
    $sourceDir = if ($group.Name) { Join-Path $BuildPath $group.Name } else { $BuildPath }
    $targetDir = if ($group.Name) { Get-HboxReleasePath $destination $group.Name } else { $destination }
    New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    $names = @($group.Group | ForEach-Object { Split-Path $_.path -Leaf })
    # Force hash-changed files across even if size and timestamp are unchanged.
    & robocopy $sourceDir $targetDir @names /Z /R:2 /W:3 /XJ /NP /IS /IT "/IPG:$InterPacketGapMs" | Out-Host
    if ($LASTEXITCODE -lt 0 -or $LASTEXITCODE -ge 8) { throw "Transfer failed (robocopy $LASTEXITCODE). Production was not changed." }
}
foreach ($script in @('Complete-HboxDeployment.ps1','Deploy.cmd','Invoke-HboxDeployment.ps1','Prepare-HboxRelease.ps1','ReleaseFiles.ps1','Clear-HboxPreviousBuilds.ps1')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $script) -Destination $package
}
$summary | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $package 'transfer-summary.json') -Encoding UTF8
# Commit marker for a completed upload, written last.
@{ release = $release; files = $files; directories = $directories; reusedFiles = @($reuse | ForEach-Object path) } | ConvertTo-Json -Depth 6 |
    Set-Content -LiteralPath (Join-Path $package 'manifest.json') -Encoding UTF8
Write-Host "Staged release: $release. The production helper will assemble and verify the full build locally."
if ($PassThru) {
    [pscustomobject]@{ Release = $release; PackagePath = $package; Transfer = [pscustomobject]$summary }
} else {
    Write-Host "Run Deploy.cmd in $package on production, or use Deploy-Hbox.ps1 -StageOnly to prepare remotely without restarting."
}
