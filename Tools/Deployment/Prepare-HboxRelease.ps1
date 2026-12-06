[CmdletBinding()]
param([string]$ProductionPath = 'C:\Users\polbot\Desktop\HBOX')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseFiles.ps1')
$ProductionPath = [IO.Path]::GetFullPath($ProductionPath).TrimEnd('\')
$deployRoot = Join-Path (Split-Path $ProductionPath -Parent) 'HBOX_deploy'
$package = [IO.Path]::GetFullPath($PSScriptRoot)
if ($ProductionPath.StartsWith('\\') -or !$package.StartsWith($deployRoot + '\incoming\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Prepare the release locally inside the production deployment tree.' }
$candidate = Join-Path $package 'build'
$manifest = Get-Content -LiteralPath (Join-Path $package 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$desired = Get-HboxReleaseFileMap $manifest $candidate
$reused = @{}
foreach ($path in $manifest.reusedFiles) {
    if (!$desired.ContainsKey($path) -or $reused.ContainsKey($path)) { throw "Invalid reused file: $path" }
    $reused[$path] = $true
}
if ($reused.Count) {
    $installed = Get-Content -LiteralPath (Join-Path $ProductionPath '.hbox-build-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $base = Get-HboxReleaseFileMap $installed $ProductionPath
    foreach ($path in $reused.Keys) {
        if (!$base.ContainsKey($path) -or $base[$path].sha256 -ne $desired[$path].sha256) { throw "Installed base changed: $path. Stage a new release or use -FullTransfer." }
        $source = Get-HboxReleasePath $ProductionPath $path
        $target = Get-HboxReleasePath $candidate $path
        New-Item -ItemType Directory -Path (Split-Path $target -Parent) -Force | Out-Null
        # Local copies keep releases independent; never hard-link live files.
        Copy-Item -LiteralPath $source -Destination $target -Force
    }
}
foreach ($directory in $manifest.directories) {
    $target = Get-HboxReleasePath $candidate $directory
    New-Item -ItemType Directory -Path $target -Force | Out-Null
}
$unexpected = @(Get-ChildItem -LiteralPath $candidate -File -Recurse -Force | Where-Object { !$desired.ContainsKey($_.FullName.Substring($candidate.Length + 1)) })
if ($unexpected.Count) { throw 'Staged build contains unexpected files. Start a fresh release.' }
foreach ($file in $manifest.files) {
    $path = Get-HboxReleasePath $candidate $file.path
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $file.sha256) { throw "Checksum mismatch: $($file.path). If an installed file changed, retry with -FullTransfer." }
}
if (!(Test-Path -LiteralPath (Join-Path $candidate 'HBOX.exe')) -or !(Test-Path -LiteralPath (Join-Path $candidate 'HBOX_Data') -PathType Container)) { throw 'Staged build is incomplete.' }
Write-Host "Release prepared and fully verified; $($reused.Count) files reused by local copy."
