# Runs on the production PC inside the broadcast user's interactive session.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$RequestId,
    [string]$ProductionPath = 'C:\Users\polbot\Desktop\HBOX',
    [switch]$Bootstrap,
    [switch]$LegacyBootstrap,
    [switch]$StageOnly,
    [switch]$TestGenerationDrain,
    [ValidateRange(1, 86400)][int]$DrainTimeoutSeconds = 1800,
    [ValidateRange(1, 3600)][int]$StartupTimeoutSeconds = 180
)
$ErrorActionPreference = 'Stop'
$resultPath = Join-Path $PSScriptRoot 'deployment-result.json'
function Write-Result([string]$state, [string]$message) {
    $temp = $resultPath + '.tmp'
    @{ requestId = $RequestId; state = $state; message = $message; updatedUtc = [DateTime]::UtcNow.ToString('O') } |
        ConvertTo-Json | Set-Content -LiteralPath $temp -Encoding UTF8
    Move-Item -LiteralPath $temp -Destination $resultPath -Force
}
$transcribing = $false
try {
    Start-Transcript -Path (Join-Path $PSScriptRoot 'deployment.log') -Append | Out-Null
    $transcribing = $true
    if ($StageOnly) {
        Write-Result 'running' 'Assembling and verifying the staged release; HBOX will keep running.'
        $lockPath = Join-Path (Join-Path (Split-Path $ProductionPath -Parent) 'HBOX_deploy') 'deployment.lock'
        $lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
        try { & (Join-Path $PSScriptRoot 'Prepare-HboxRelease.ps1') -ProductionPath $ProductionPath }
        finally { $lock.Dispose() }
        Write-Result 'succeeded' 'Release staged and fully verified. Production was not restarted.'
    } else {
        Write-Result 'running' 'Assembling and verifying release, then draining and activating HBOX.'
        & (Join-Path $PSScriptRoot 'Complete-HboxDeployment.ps1') -ProductionPath $ProductionPath -Bootstrap:$Bootstrap -LegacyBootstrap:$LegacyBootstrap -TestGenerationDrain:$TestGenerationDrain -DrainTimeoutSeconds $DrainTimeoutSeconds -StartupTimeoutSeconds $StartupTimeoutSeconds
        Write-Result 'succeeded' 'HBOX restarted and passed its health check.'
    }
} catch {
    Write-Result 'failed' $_.Exception.Message
    Write-Host $_
    exit 1
} finally {
    if ($transcribing) { Stop-Transcript | Out-Null }
}
