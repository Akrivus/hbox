# Called only after activation passes health, while the deployment lock is held.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ProductionPath,
    [Parameter(Mandatory)][string]$KeepBackup
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseFiles.ps1')
$desktop = Split-Path ([IO.Path]::GetFullPath($ProductionPath).TrimEnd('\')) -Parent
$deployRoot = Get-HboxReleasePath $desktop 'HBOX_deploy'
$KeepBackup = [IO.Path]::GetFullPath($KeepBackup).TrimEnd('\')
if ((Split-Path $KeepBackup -Parent) -ne $deployRoot -or (Split-Path $KeepBackup -Leaf) -notmatch '^previous-\d{8}-\d{6}-[a-f0-9]{8}$') {
    throw 'Rollback build must be a direct child of HBOX_deploy.'
}
if (!(Test-Path -LiteralPath $KeepBackup -PathType Container)) { throw 'Current rollback build is missing; cleanup refused.' }
$removed = 0
foreach ($folder in @(Get-ChildItem -LiteralPath $deployRoot -Directory -Force)) {
    if ($folder.Name -notmatch '^previous-\d{8}-\d{6}-[a-f0-9]{8}$' -or $folder.FullName -eq $KeepBackup) { continue }
    try {
        $target = Get-HboxReleasePath $deployRoot $folder.Name
        # A leftover from an interrupted switch may contain runtime data. Only
        # delete trees containing exactly manifest-listed build files/directories.
        $manifestPath = Get-HboxReleasePath $target '.hbox-build-manifest.json'
        $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $files = Get-HboxReleaseFileMap $manifest $target
        $directories = @{}
        $declaredDirectories = @($manifest.directories | Where-Object { $null -ne $_ })
        foreach ($relative in @($files.Keys) + $declaredDirectories) {
            $null = Get-HboxReleasePath $target $relative
            $parent = if ($files.ContainsKey($relative)) { Split-Path $relative -Parent } else { $relative }
            while ($parent) {
                $directories[$parent.Replace('/', '\')] = $true
                $parent = Split-Path $parent -Parent
            }
        }
        $pending = [Collections.Generic.Stack[string]]::new()
        $pending.Push($target)
        while ($pending.Count) {
            foreach ($entry in @(Get-ChildItem -LiteralPath $pending.Pop() -Force)) {
                $relative = $entry.FullName.Substring($target.Length + 1)
                $null = Get-HboxReleasePath $target $relative
                if ($entry.PSIsContainer) {
                    if (!$directories.ContainsKey($relative)) { throw "Unlisted directory: $relative" }
                    $pending.Push($entry.FullName)
                } elseif ($relative -ne '.hbox-build-manifest.json' -and !$files.ContainsKey($relative)) {
                    throw "Unlisted file: $relative"
                }
            }
        }
        # Absolute target and all ancestors/descendants were checked above;
        # no links, incoming releases, or paths outside HBOX_deploy are allowed.
        Remove-Item -LiteralPath $target -Recurse -Force
        $removed++
        Write-Host "Removed obsolete rollback build: $target"
    } catch {
        Write-Warning "Retained previous build '$($folder.Name)': $($_.Exception.Message)"
    }
}
Write-Host "Deployment cleanup removed $removed obsolete builds; retained rollback build: $KeepBackup"
