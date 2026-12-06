$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$deployScript = Join-Path $projectRoot 'Tools\Deployment\Deploy-Hbox.ps1'
$missingShare = Join-Path $projectRoot ('Temp\DeploymentTests\missing-' + [guid]::NewGuid().ToString('N'))
# Match Unity's real process entry point, not an in-process & invocation. Stop at
# a deliberately missing local share before any remote service or credentials are used.
foreach ($explicitPath in @($false, $true)) {
    $start = [Diagnostics.ProcessStartInfo]::new('powershell.exe')
    $start.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $deployScript + '" -RemoteDesktop "' + $missingShare + '"'
    if ($explicitPath) { $start.Arguments += ' -CredentialPath "' + (Join-Path $missingShare 'override.xml') + '"' }
    $start.WorkingDirectory = [IO.Path]::GetTempPath()
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.EnvironmentVariables.Remove('PSModulePath')
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    try {
        $null = $process.Start()
        $output = $process.StandardOutput.ReadToEnd() + $process.StandardError.ReadToEnd()
        $process.WaitForExit()
        $normalized = $output -replace '\s+', ' '
        if ($process.ExitCode -eq 0 -or !$normalized.Contains('Production share is unavailable: ' + $missingShare)) {
            throw "Windows PowerShell -File startup failed (explicit credential path: $explicitPath): $output"
        }
    } finally { $process.Dispose() }
}
Write-Host 'PASS: Windows PowerShell -File resolves default and explicit credential paths from a different working directory'
