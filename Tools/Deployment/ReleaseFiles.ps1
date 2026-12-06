# Shared manifest/path checks for the client and production-side preparation.
function Get-HboxReleasePath([string]$Root, [string]$Relative) {
    if ([string]::IsNullOrWhiteSpace($Relative) -or [IO.Path]::IsPathRooted($Relative) -or $Relative.Contains(':')) { throw "Invalid release path: $Relative" }
    $parts = $Relative.Replace('/', '\').Split('\')
    foreach ($part in $parts) {
        if (!$part -or $part -in @('.', '..') -or $part.EndsWith('.') -or $part.EndsWith(' ')) { throw "Invalid release path: $Relative" }
    }
    $Root = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    $path = [IO.Path]::GetFullPath((Join-Path $Root $Relative))
    if (!$path.StartsWith($Root + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Invalid release path: $Relative" }
    $ancestor = $path
    while ($ancestor.Length -ge $Root.Length) {
        if (Test-Path -LiteralPath $ancestor) {
            $entry = Get-Item -LiteralPath $ancestor -Force
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Release paths cannot contain links: $Relative" }
        }
        if ($ancestor -eq $Root) { break }
        $ancestor = Split-Path $ancestor -Parent
    }
    $path
}
function Get-HboxReleaseFileMap($Manifest, [string]$Root) {
    if (!$Manifest -or $null -eq $Manifest.files -or @($Manifest.files).Count -eq 0) { throw 'Release manifest has no files.' }
    $map = @{}
    foreach ($file in $Manifest.files) {
        $null = Get-HboxReleasePath $Root $file.path
        if ($file.sha256 -notmatch '^[A-Fa-f0-9]{64}$' -or $map.ContainsKey($file.path)) { throw "Invalid or duplicate manifest entry: $($file.path)" }
        $map[$file.path] = $file
    }
    $map
}

function Get-HboxSourceFingerprint($Manifest) {
    [string[]]$records = @(
        foreach ($file in $Manifest.files) { 'F|' + $file.path.Replace('/', '\').ToLowerInvariant() + '|' + $file.sha256.ToUpperInvariant() + '|' + [string][long]$file.size }
        foreach ($directory in $Manifest.directories) { 'D|' + $directory.Replace('/', '\').ToLowerInvariant() }
    )
    [Array]::Sort($records, [StringComparer]::Ordinal)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes([string]::Join("`n", $records)))).Replace('-', '') }
    finally { $hash.Dispose() }
}
