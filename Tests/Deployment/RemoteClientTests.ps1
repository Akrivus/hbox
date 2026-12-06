# Fake only the Scheduler transport. The real staged worker and completion script
# run in a separate Windows PowerShell process against the isolated fake player.
class FixtureAction {
    [string]$Path
    [string]$Arguments
    [string]$WorkingDirectory
}
class FixtureActions {
    [FixtureAction]$Action = [FixtureAction]::new()
    [object] Create([int]$type) { return $this.Action }
}
class FixtureTask {
    [object]$Definition
    [int]$LastTaskResult = 0
    [System.Diagnostics.Process]$Process
    [object] Run([object]$unused) {
        $action = $this.Definition.Actions.Action
        $info = [Diagnostics.ProcessStartInfo]::new($action.Path, $action.Arguments)
        $info.WorkingDirectory = $action.WorkingDirectory
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        # A real scheduled task starts with the user's Windows environment, not
        # PowerShell 7's module paths inherited by this .NET-based test launcher.
        $info.EnvironmentVariables.Remove('PSModulePath')
        $this.Process = [Diagnostics.Process]::Start($info)
        return $null
    }
}
class FixtureFolder {
    [object]$Definition
    [FixtureTask]$Task
    [bool]$Deleted = $false
    [object] RegisterTaskDefinition([string]$name, [object]$definition, [int]$flags, [string]$user, [object]$password, [int]$logonType, [object]$sddl) {
        if ($flags -ne 2 -or $logonType -ne 3 -or $null -ne $password) { throw 'Incorrect task registration flags or password storage.' }
        if ($definition.Principal.UserId -ne $user -or $definition.Principal.RunLevel -ne 0) { throw 'Wrong task identity or elevation.' }
        if ($definition.Settings.ExecutionTimeLimit -ne 'PT0S') { throw 'Scheduler could kill the broadcast child later.' }
        if ($definition.Actions.Action.Arguments -notmatch '-WindowStyle Hidden') { throw 'Helper must be hidden.' }
        $this.Definition = $definition
        $this.Task = [FixtureTask]::new()
        $this.Task.Definition = $definition
        return $this.Task
    }
    [void] DeleteTask([string]$name, [int]$flags) { $this.Deleted = $true }
}
class FixtureScheduler {
    [FixtureFolder]$Folder = [FixtureFolder]::new()
    [void] Connect([string]$computer) { }
    [void] Connect([string]$computer, [string]$user, [string]$domain, [string]$password) {
        if ($user -ne 'operator' -or $domain -ne 'FixtureHost' -or !$password) { throw 'Incorrect explicit or saved credentials.' }
    }
    [object] GetFolder([string]$path) { return $this.Folder }
    [object] NewTask([int]$unused) {
        return [pscustomobject]@{
            RegistrationInfo = [pscustomobject]@{ Description = '' }
            Principal = [pscustomobject]@{ UserId = ''; LogonType = 0; RunLevel = 0 }
            Settings = [pscustomobject]@{ Enabled = $false; AllowDemandStart = $false; DisallowStartIfOnBatteries = $true; StopIfGoingOnBatteries = $true; ExecutionTimeLimit = '' }
            Actions = [FixtureActions]::new()
        }
    }
}
function Test-RemoteClient([string]$root, [string]$source, [string]$fixture, [string]$live) {
    $fixtureScheduler = [FixtureScheduler]::new()
    function New-Object([string]$ComObject) {
        if ($ComObject -ne 'Schedule.Service') { throw 'Unexpected COM activation in test.' }
        $fixtureScheduler
    }
    $credentialPath = Join-Path $fixture 'test-credential.xml'
    $testCredential = [pscredential]::new('FixtureHost\operator', (ConvertTo-SecureString 'fixture-password' -AsPlainText -Force))
    $promptProbe = [pscustomobject]@{ Count = 0 }
    function Get-Credential([string]$UserName, [string]$Message) {
        $promptProbe.Count++
        if ($UserName -ne 'FixtureHost\broadcast') { throw 'Wrong suggested deployment identity.' }
        $testCredential
    }
    & (Join-Path $root 'Tools\Deployment\Deploy-Hbox.ps1') -BuildPath $source -RemoteDesktop $fixture -ProductionPath $live -ComputerName FixtureHost -RunAsUser 'FixtureHost\broadcast' -PromptCredential -SaveCredential -CredentialPath $credentialPath -InterPacketGapMs 0 -StartupTimeoutSeconds 5 -DrainTimeoutSeconds 10 -TaskStartTimeoutSeconds 15
    Assert ($promptProbe.Count -eq 1) 'interactive deployment prompts once and authenticates with the entered account'
    Assert ((Get-Content -LiteralPath $credentialPath -Raw) -notmatch 'fixture-password') 'saved Windows credential contains no plaintext password'
    Assert $fixtureScheduler.Folder.Deleted 'remote client cleans up task registration after success'
    Assert ((Production-Process).Count -eq 1) 'remote client returns with healthy production still running'
    Assert ((Get-Content -LiteralPath (Join-Path $live 'Vault\keep.txt')) -eq 'persistent') 'remote worker preserves production data'

    $fixtureScheduler = [FixtureScheduler]::new()
    $before = (Production-Process)[0].Id
    $prepared = & (Join-Path $root 'Tools\Deployment\Deploy-Hbox.ps1') -BuildPath $source -RemoteDesktop $fixture -ProductionPath $live -ComputerName FixtureHost -RunAsUser 'FixtureHost\broadcast' -CredentialPath $credentialPath -StageOnly -PassThru -InterPacketGapMs 0 -TaskStartTimeoutSeconds 15
    Assert ($prepared.Transfer.uploadedBytes -eq 0 -and $prepared.Transfer.reusedFiles -gt 0) 'unchanged build transfers zero build payload bytes'
    Assert ((Production-Process)[0].Id -eq $before) 'StageOnly verifies a complete release without restarting production'
    Assert (Test-Path -LiteralPath (Join-Path $prepared.PackagePath 'build\HBOX.exe')) 'StageOnly assembles the reused build on production'
    Assert $fixtureScheduler.Folder.Deleted 'StageOnly task registration is cleaned up'

    Set-Content -LiteralPath (Join-Path $source 'HBOX_Data\allow-test-generation') -Value 'enabled'
    Set-Content -LiteralPath (Join-Path $live 'HBOX_Data\allow-test-generation') -Value 'enabled'
    $fixtureScheduler = [FixtureScheduler]::new()
    $before = (Production-Process)[0].Id
    $activated = & (Join-Path $root 'Tools\Deployment\Deploy-Hbox.ps1') -BuildPath $source -RemoteDesktop $fixture -ProductionPath $live -ComputerName FixtureHost -RunAsUser 'FixtureHost\broadcast' -CredentialPath $credentialPath -TestGenerationDrain -PassThru -InterPacketGapMs 0 -StartupTimeoutSeconds 5 -DrainTimeoutSeconds 10 -TaskStartTimeoutSeconds 15
    $events = @(Get-Content -LiteralPath (Join-Path $activated.PackagePath 'deployment-events.jsonl') -Encoding UTF8 | ForEach-Object { $_ | ConvertFrom-Json })
    $busy = @($events | Where-Object { $_.event -eq 'drain-state' -and $_.details.active -gt 0 })[0]
    $ready = @($events | Where-Object { $_.event -eq 'drain-state' -and $_.details.ready -eq $true })[0]
    $quit = @($events | Where-Object event -eq 'quit-requested')[0]
    $exited = @($events | Where-Object event -eq 'process-exited')[0]
    $started = @($events | Where-Object event -eq 'process-started')[0]
    $healthy = @($events | Where-Object event -eq 'health-passed')[0]
    Assert ($busy -and $ready -and $ready.elapsedMs -gt $busy.elapsedMs) 'drain audit observes active generation before becoming ready'
    Assert ($quit.details.observedBusy -and $quit.elapsedMs -ge $ready.elapsedMs -and $exited.elapsedMs -ge $quit.elapsedMs) 'quit and process exit happen only after generation drain'
    Assert ($exited.details.processId -eq $before -and $exited.details.exitCode -eq 0 -and $started.details.processId -ne $before -and $healthy.details.processId -eq $started.details.processId) 'audited restart uses a new healthy process after clean exit'
    Remove-Item -LiteralPath (Join-Path $source 'HBOX_Data\allow-test-generation'),(Join-Path $live 'HBOX_Data\allow-test-generation')

    # An unhealthy replacement must propagate failure back through the result file.
    Set-Content -LiteralPath (Join-Path $source 'HBOX_Data\bad-health') -Value 'fail'
    $fixtureScheduler = [FixtureScheduler]::new()
    $rejected = $false
    try {
        & (Join-Path $root 'Tools\Deployment\Deploy-Hbox.ps1') -BuildPath $source -RemoteDesktop $fixture -ProductionPath $live -ComputerName FixtureHost -RunAsUser 'FixtureHost\broadcast' -CredentialPath $credentialPath -InterPacketGapMs 0 -StartupTimeoutSeconds 5 -DrainTimeoutSeconds 10 -TaskStartTimeoutSeconds 15
    } catch { $rejected = $_ -match 'Remote deployment failed' }
    Assert $rejected 'remote deployment failure reaches the initiating PC'
    Assert $fixtureScheduler.Folder.Deleted 'failed worker task registration is cleaned up after result'
    Assert (!(Test-Path -LiteralPath (Join-Path $live 'HBOX_Data\bad-health'))) 'remote worker rolls back unhealthy build'
    Assert ((Production-Process).Count -eq 1) 'remote rollback leaves previous application running'
    Remove-Item -LiteralPath (Join-Path $source 'HBOX_Data\bad-health')
}
