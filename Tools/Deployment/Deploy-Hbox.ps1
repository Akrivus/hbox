[CmdletBinding()]
param(
    [string]$BuildPath = 'C:\Users\akriv\Desktop\HBOx_build',
    [ValidatePattern('^[a-zA-Z0-9_.-]+$')][string]$ComputerName = 'DESKTOP-RB232N0',
    [string]$RemoteDesktop = '\\DESKTOP-RB232N0\Users\polbot\Desktop',
    [ValidatePattern('^[A-Za-z]:\\[^"\r\n]+$')][string]$ProductionPath = 'C:\Users\polbot\Desktop\HBOX',
    [string]$RunAsUser = 'DESKTOP-RB232N0\polbot',
    [pscredential]$Credential,
    [switch]$PromptCredential,
    [string]$CredentialPath,
    [switch]$SaveCredential,
    [switch]$Bootstrap,
    [switch]$LegacyBootstrap,
    [switch]$FullTransfer,
    [switch]$StageOnly,
    [switch]$TestGenerationDrain,
    [switch]$PassThru,
    [ValidatePattern('^\d{8}-\d{6}-[a-f0-9]{8}$')][string]$ResumeRelease,
    [ValidateRange(0, 10000)][int]$InterPacketGapMs = 10,
    [ValidateRange(1, 86400)][int]$DrainTimeoutSeconds = 1800,
    [ValidateRange(1, 3600)][int]$StartupTimeoutSeconds = 180,
    [ValidateRange(1, 3600)][int]$TaskStartTimeoutSeconds = 60
)
$ErrorActionPreference = 'Stop'
# Windows PowerShell's -File entry point can bind parameter defaults before
# $PSScriptRoot is populated. Resolve script-relative defaults in the body instead.
if ([string]::IsNullOrWhiteSpace($CredentialPath)) {
    $projectRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
    $CredentialPath = Join-Path $projectRoot 'UserSettings\HboxDeployment.credential.xml'
}
if ($Bootstrap -and $LegacyBootstrap) { throw 'Select only one bootstrap mode.' }
if ($StageOnly -and ($Bootstrap -or $LegacyBootstrap)) { throw 'StageOnly cannot be combined with bootstrap modes.' }
if ($TestGenerationDrain -and ($StageOnly -or $Bootstrap -or $LegacyBootstrap)) { throw 'TestGenerationDrain requires normal activation of a running player.' }
if ($PromptCredential -and $Credential) { throw 'Use either -PromptCredential or -Credential, not both.' }
if ($PromptCredential) {
    $Credential = Get-Credential -UserName $RunAsUser -Message "Windows account authorized to deploy to $ComputerName"
    if (!$Credential) { throw 'Deployment credential prompt was cancelled. Production was not changed.' }
}
if ($SaveCredential -and !$Credential) { throw '-SaveCredential requires -Credential or -PromptCredential.' }
$ProductionPath = [IO.Path]::GetFullPath($ProductionPath).TrimEnd('\')
if (!(Test-Path -LiteralPath $RemoteDesktop -PathType Container)) {
    throw "Production share is unavailable: $RemoteDesktop. Connect to the LAN/share before deploying. Production was not changed."
}
if (!$Credential -and (Test-Path -LiteralPath $CredentialPath)) {
    $Credential = Import-Clixml -LiteralPath $CredentialPath
    if ($Credential -isnot [pscredential]) { throw 'Saved credential is invalid. Supply -Credential to replace it.' }
}

# Task Scheduler uses the existing interactive token so HBOX appears in OBS's desktop.
# WinRM/SSH alone would launch it in a noninteractive session.
$scheduler = New-Object -ComObject 'Schedule.Service'
try {
    if ($Credential) {
        $network = $Credential.GetNetworkCredential()
        $domain = $network.Domain
        if (!$domain) { $domain = $ComputerName }
        $scheduler.Connect($ComputerName, $network.UserName, $domain, $network.Password)
        $network = $null
    } else { $scheduler.Connect($ComputerName) }
    $folder = $scheduler.GetFolder('\')
} catch {
    throw "Cannot access Task Scheduler on $ComputerName. Retry interactively with -PromptCredential using an authorized Windows account. A network-path error also requires checking hostname resolution/firewall access; a password alone may not fix that. $($_.Exception.Message)"
}
if ($SaveCredential) {
    # Windows DPAPI binds this credential to this user on this development PC.
    New-Item -ItemType Directory -Path (Split-Path $CredentialPath -Parent) -Force | Out-Null
    $Credential | Export-Clixml -LiteralPath $CredentialPath
    Write-Host "Windows-encrypted Task Scheduler credential saved: $CredentialPath"
}

$stageOptions = @{ BuildPath = $BuildPath; RemoteDesktop = $RemoteDesktop; InstalledBuildPath = (Join-Path $RemoteDesktop (Split-Path $ProductionPath -Leaf)); InterPacketGapMs = $InterPacketGapMs; PassThru = $true; FullTransfer = $FullTransfer }
if ($ResumeRelease) { $stageOptions.ResumeRelease = $ResumeRelease }
$release = & (Join-Path $PSScriptRoot 'Stage-Hbox.ps1') @stageOptions
$localPackage = Join-Path (Split-Path $ProductionPath -Parent) ("HBOX_deploy\incoming\" + $release.Release)
$worker = Join-Path $localPackage 'Invoke-HboxDeployment.ps1'
$requestId = [guid]::NewGuid().ToString('N')
$taskName = 'HBOX-Deploy-' + $requestId
$definition = $scheduler.NewTask(0)
$definition.RegistrationInfo.Description = 'Activate a staged HBOX release in the broadcast desktop session.'
$definition.Principal.UserId = $RunAsUser
$definition.Principal.LogonType = 3 # TASK_LOGON_INTERACTIVE_TOKEN: no stored password
$definition.Principal.RunLevel = 0 # Run with the user's ordinary privileges
$definition.Settings.Enabled = $true
$definition.Settings.AllowDemandStart = $true
$definition.Settings.DisallowStartIfOnBatteries = $false
$definition.Settings.StopIfGoingOnBatteries = $false
# Do not let Scheduler's default time limit kill the HBOX child after deployment.
$definition.Settings.ExecutionTimeLimit = 'PT0S'
$action = $definition.Actions.Create(0)
$action.Path = 'powershell.exe'
$action.WorkingDirectory = $localPackage
$action.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + $worker + '" -RequestId ' + $requestId + ' -ProductionPath "' + $ProductionPath + '" -DrainTimeoutSeconds ' + $DrainTimeoutSeconds + ' -StartupTimeoutSeconds ' + $StartupTimeoutSeconds
if ($Bootstrap) { $action.Arguments += ' -Bootstrap' }
if ($LegacyBootstrap) { $action.Arguments += ' -LegacyBootstrap' }
if ($StageOnly) { $action.Arguments += ' -StageOnly' }
if ($TestGenerationDrain) { $action.Arguments += ' -TestGenerationDrain' }
$finished = $false
$task = $null
$lastState = ''
try {
    # TASK_CREATE with a unique name never overwrites an existing task.
    $task = $folder.RegisterTaskDefinition($taskName, $definition, 2, $RunAsUser, $null, 3, $null)
    $null = $task.Run($null)
    Write-Host "Remote deployment started as $RunAsUser. Log: $($release.PackagePath)\deployment.log"
    $started = Get-Date
    $hasStarted = $false
    $deadline = $started.AddSeconds($TaskStartTimeoutSeconds + 2 * $DrainTimeoutSeconds + 2 * $StartupTimeoutSeconds + 180)
    while ((Get-Date) -lt $deadline) {
        $result = $null
        try { $result = Get-Content -LiteralPath (Join-Path $release.PackagePath 'deployment-result.json') -Raw | ConvertFrom-Json } catch { }
        if ($result -and $result.requestId -eq $requestId) {
            $hasStarted = $true
            if ($result.state -ne $lastState) { Write-Host $result.message; $lastState = $result.state }
            if ($result.state -in @('succeeded', 'failed')) {
                $finished = $true
                if ($result.state -eq 'failed') { throw "Remote deployment failed: $($result.message). See $($release.PackagePath)\deployment.log" }
                if ($PassThru) { $release }
                return
            }
        }
        if (!$hasStarted -and ((Get-Date) - $started).TotalSeconds -ge $TaskStartTimeoutSeconds) {
            throw "Remote worker did not start. Ensure $RunAsUser is logged in to the broadcast desktop. Task result: $($task.LastTaskResult). Task retained: $taskName"
        }
        Start-Sleep -Seconds 2
    }
    throw "Timed out waiting for the remote result. The deployment may still be running; do not start another. Inspect $($release.PackagePath)\deployment.log and task $taskName."
} finally {
    # Deleting a completed task registration does not stop its running HBOX child.
    # On disconnect/timeout leave the registration and worker alone for recovery.
    if ($finished -and $task) {
        try { $folder.DeleteTask($taskName, 0) } catch { Write-Warning "Deployment finished; task cleanup failed: $taskName" }
    }
}
