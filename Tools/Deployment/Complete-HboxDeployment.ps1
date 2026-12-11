[CmdletBinding()]
param(
    [string]$ProductionPath = 'C:\Users\polbot\Desktop\HBOX',
    [switch]$Bootstrap,
    [switch]$LegacyBootstrap,
    [switch]$TestGenerationDrain,
    [ValidateRange(1, 86400)][int]$DrainTimeoutSeconds = 1800,
    [ValidateRange(1, 3600)][int]$StartupTimeoutSeconds = 180
)
$ErrorActionPreference = 'Stop'
if ($Bootstrap -and $LegacyBootstrap) { throw 'Select only one bootstrap mode.' }
if ($TestGenerationDrain -and ($Bootstrap -or $LegacyBootstrap)) { throw 'TestGenerationDrain requires a running drain-capable player.' }
$ProductionPath = [IO.Path]::GetFullPath($ProductionPath).TrimEnd('\')
$desktop = Split-Path $ProductionPath -Parent
$deployRoot = Join-Path $desktop 'HBOX_deploy'
$package = [IO.Path]::GetFullPath($PSScriptRoot)
# Folder moves must stay within the explicitly selected deployment tree.
if (!$package.StartsWith($deployRoot + '\incoming\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Run the staged script inside $deployRoot\incoming\<release>."
}
if ($ProductionPath.StartsWith('\\')) { throw 'Run this script locally on the production PC in the broadcast user session.' }
$candidate = Join-Path $package 'build'
$exe = Join-Path $ProductionPath 'HBOX.exe'
$deploymentClock = [Diagnostics.Stopwatch]::StartNew()
function Write-DeploymentEvent([string]$Event, $Details) {
    @{ utc = [DateTime]::UtcNow.ToString('O'); elapsedMs = $deploymentClock.ElapsedMilliseconds; event = $Event; details = $Details } |
        ConvertTo-Json -Depth 6 -Compress | Add-Content -LiteralPath (Join-Path $package 'deployment-events.jsonl') -Encoding UTF8
}
function Get-HboxProcess {
    @(Get-Process -Name HBOX -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
}
function Write-Request([bool]$quit) {
    @{ token = $token; quit = $quit } | ConvertTo-Json | Set-Content -LiteralPath $request -Encoding UTF8
}
function Clear-OwnHandshake([string]$Root) {
    foreach ($name in @('.hbox-deploy-request.json', '.hbox-deploy-status.json')) {
        $path = Join-Path $Root $name
        for ($attempt = 0; $attempt -lt 10; $attempt++) {
            if (!(Test-Path -LiteralPath $path)) { break }
            try {
                $marker = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($marker.token -ne $token) { break }
                Remove-Item -LiteralPath $path -Force -ErrorAction Stop
                break
            } catch {
                # Unity can briefly hold the file open while polling the request.
                Start-Sleep -Milliseconds 100
            }
        }
    }
}
function Start-Hbox {
    Start-Process -FilePath $exe -WorkingDirectory $ProductionPath -PassThru
}
function Stop-HboxSafely($process, [switch]$RequireBusy) {
    # Keep the process handle open so Windows retains its exit code after quit.
    $null = $process.Handle
    Write-DeploymentEvent 'drain-requested' @{ processId = $process.Id }
    Write-Request $false
    Write-Host 'Waiting for active generation to finish. No new generations will start.'
    $deadline = (Get-Date).AddSeconds($DrainTimeoutSeconds)
    $ready = $false
    $observedBusy = $false
    $lastState = ''
    while ((Get-Date) -lt $deadline) {
        $process.Refresh()
        if ($process.HasExited) {
            if ($RequireBusy) { throw 'HBOX exited before the busy drain test completed. No build switch was attempted.' }
            return
        }
        try {
            $state = Get-Content -LiteralPath $status -Raw | ConvertFrom-Json
            if ($state.token -eq $token) {
                if ($state.active -gt 0) { $observedBusy = $true }
                $stateKey = "$($state.active)/$($state.ready)"
                if ($stateKey -ne $lastState) {
                    Write-Host "Generation drain: $($state.active) active; ready=$($state.ready)."
                    Write-DeploymentEvent 'drain-state' @{ processId = $process.Id; active = $state.active; ready = $state.ready }
                    $lastState = $stateKey
                }
                if ($state.ready) { $ready = $true; break }
            }
        } catch { }
        Start-Sleep -Seconds 1
    }
    if (!$ready) { throw 'Drain timed out. No folders were switched; the running application was left alone.' }
    if ($RequireBusy -and !$observedBusy) { throw 'Generation finished before a busy drain could be observed. No quit was requested.' }
    if ($RequireBusy) {
        try {
            $eventPayload = Invoke-RestMethod -Uri "$(Get-ControlPanelUrl)/api/events?limit=100" -TimeoutSec 5
            $outcomes = @($eventPayload | Where-Object { $_.type -in @('generation_completed','generation_failed') -and ([DateTimeOffset]$_.timestamp).UtcDateTime -ge $script:generationTestStartedUtc.AddSeconds(-1) } | Select-Object type,timestamp,channelKey,episodeSlug)
            Write-DeploymentEvent 'generation-outcome' @{ events = $outcomes }
        } catch { Write-DeploymentEvent 'generation-outcome-unavailable' @{} }
    }
    Write-DeploymentEvent 'quit-requested' @{ processId = $process.Id; observedBusy = $observedBusy }
    Write-Request $true
    if (!$process.WaitForExit(60000)) { throw 'HBOX did not exit cleanly. No folders were switched.' }
    Write-DeploymentEvent 'process-exited' @{ processId = $process.Id; exitCode = $process.ExitCode }
}
function Get-ControlPanelUrl {
    $port = 6789
    $config = Join-Path $ProductionPath 'hbox.json'
    if (Test-Path -LiteralPath $config) {
        $configs = Get-Content -LiteralPath $config -Raw | ConvertFrom-Json
        $server = @($configs | Where-Object { $_.Type -eq 'server' })
        if ($server.Count -gt 0 -and $server[0].Port) { $port = [int]$server[0].Port }
    }
    "http://localhost:$port"
}
function Start-DrainTestGeneration {
    $script:generationTestStartedUtc = [DateTime]::UtcNow
    $baseUrl = Get-ControlPanelUrl
    $payload = Invoke-RestMethod -Uri "$baseUrl/api/channels" -TimeoutSec 10
    $channels = @($payload)
    if (@($channels | Where-Object { $_.isGenerating -eq $true }).Count -eq 0) {
        $target = @($channels | Where-Object { $_.active -eq $true -and $_.slug -match '^[a-zA-Z0-9_-]+$' } | Select-Object -First 1)
        if ($target.Count -ne 1) { throw 'No active generator is available for the requested real drain test.' }
        $prompt = 'A brief, lighthearted scene about waiting patiently for a computer to finish a job. Keep it to four short spoken lines.'
        $null = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/channels/$($target[0].slug)/ideas" -Body $prompt -ContentType 'text/plain; charset=utf-8' -TimeoutSec 10
        Write-Host "Queued one brief test generation on $($target[0].slug)."
        Write-DeploymentEvent 'test-generation-queued' @{ slug = $target[0].slug }
    }
    $deadline = (Get-Date).AddSeconds(60)
    do {
        $payload = Invoke-RestMethod -Uri "$baseUrl/api/channels" -TimeoutSec 10
        $busy = @($payload | Where-Object { $_.isGenerating -eq $true })
        if ($busy.Count) {
            Write-DeploymentEvent 'generation-observed' @{ slugs = @($busy | ForEach-Object slug) }
            return
        }
        Start-Sleep -Milliseconds 100
    } while ((Get-Date) -lt $deadline)
    throw 'The test generation did not become active. No shutdown was requested.'
}
function Stop-LegacyHbox($process) {
    # Older players have no generation gate. This is the existing manual idle-check
    # and window-close procedure, explicitly selected only for the first upgrade.
    Write-Warning 'Legacy bootstrap checks generation status before closing the window, but cannot block a new generation atomically. Pause external idea sources first.'
    $baseUrl = Get-ControlPanelUrl
    $deadline = (Get-Date).AddSeconds($DrainTimeoutSeconds)
    $idleSamples = 0
    while ((Get-Date) -lt $deadline) {
        $payload = Invoke-RestMethod -Uri "$baseUrl/api/channels" -TimeoutSec 5
        $channels = @($payload)
        if ($channels.Count -eq 0 -or @($channels | Where-Object { $_.isGenerating -isnot [bool] }).Count -gt 0) {
            throw 'Legacy bootstrap cannot verify generator status; no shutdown was requested.'
        }
        if (@($channels | Where-Object isGenerating).Count -eq 0) { $idleSamples++ } else { $idleSamples = 0 }
        if ($idleSamples -ge 2) {
            if (!$process.CloseMainWindow()) { throw 'HBOX has no responsive main window; no force-kill was attempted.' }
            if (!$process.WaitForExit(60000)) { throw 'Legacy HBOX did not exit cleanly; no folders were switched.' }
            return
        }
        Start-Sleep -Seconds 1
    }
    throw 'Legacy HBOX remained busy. No shutdown was requested.'
}
function Wait-Healthy($process) {
    $baseUrl = Get-ControlPanelUrl
    $deadline = (Get-Date).AddSeconds($StartupTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $process.Refresh()
        if ($process.HasExited) { throw 'HBOX exited during startup.' }
        try {
            $health = Invoke-RestMethod -Uri "$baseUrl/api/health" -TimeoutSec 3
            if ($health.status -eq 'ok' -and $health.listening) {
                Write-DeploymentEvent 'health-passed' @{ processId = $process.Id }
                return
            }
        } catch { }
        Start-Sleep -Seconds 2
    }
    throw 'HBOX did not become healthy before the startup timeout.'
}

$lockPath = Join-Path $deployRoot 'deployment.lock'
$lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
$request = Join-Path $ProductionPath '.hbox-deploy-request.json'
$status = Join-Path $ProductionPath '.hbox-deploy-status.json'
$token = [guid]::NewGuid().ToString('N')
$backup = Join-Path $deployRoot ('previous-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + $token.Substring(0, 8))
$moved = [Collections.Generic.List[string]]::new()
$oldMoved = $false
$newMoved = $false
$stopped = $false
$launched = $null
try {
    & (Join-Path $PSScriptRoot 'Prepare-HboxRelease.ps1') -ProductionPath $ProductionPath
    Write-DeploymentEvent 'release-verified' @{}
    $running = @(Get-HboxProcess)
    if ($Bootstrap) {
        if ($running.Count -gt 0) { throw 'Bootstrap requires HBOX to be stopped manually first.' }
    } elseif ($LegacyBootstrap) {
        if ($running.Count -gt 1) { throw 'Expected at most one production HBOX process.' }
        if ($running.Count -eq 1) { Stop-LegacyHbox $running[0] }
    } else {
        if ($running.Count -ne 1) { throw 'Expected exactly one running production HBOX process. For the first install, stop it manually and use -Bootstrap.' }
        if ($TestGenerationDrain) { Start-DrainTestGeneration }
        Stop-HboxSafely $running[0] -RequireBusy:$TestGenerationDrain
    }
    $stopped = $true
    if (@(Get-HboxProcess).Count -gt 0) { throw 'HBOX is still running.' }

    # Everything outside Unity build entries is runtime data. Move it locally only
    # after shutdown, preserving even large Vault/memory trees without copying them.
    $oldBuildNames = @('HBOX.exe', 'HBOX_Data', 'UnityPlayer.dll', 'UnityCrashHandler64.exe', 'MonoBleedingEdge', 'D3D12', 'WinPixEventRuntime.dll', 'baselib.dll', '.hbox-deploy-request.json', '.hbox-deploy-status.json')
    $oldManifest = Join-Path $ProductionPath '.hbox-build-manifest.json'
    if (Test-Path -LiteralPath $oldManifest) {
        $previous = Get-Content -LiteralPath $oldManifest -Raw -Encoding UTF8 | ConvertFrom-Json
        $oldBuildNames += @($previous.files | ForEach-Object { ($_.path -split '[\\/]')[0] })
        $oldBuildNames += @($previous.directories | ForEach-Object { ($_ -split '[\\/]')[0] })
    }
    $oldBuildNames += '.hbox-build-manifest.json'
    $persistent = @(Get-ChildItem -LiteralPath $ProductionPath -Force | Where-Object { $_.Name -notin $oldBuildNames })
    foreach ($entry in $persistent) {
        if (Test-Path -LiteralPath (Join-Path $candidate $entry.Name)) {
            throw "Build conflicts with persistent production data: $($entry.Name). Remove runtime data from the build package."
        }
    }
    Move-Item -LiteralPath $ProductionPath -Destination $backup
    $oldMoved = $true
    Move-Item -LiteralPath $candidate -Destination $ProductionPath
    $newMoved = $true
    foreach ($entry in $persistent) {
        Move-Item -LiteralPath (Join-Path $backup $entry.Name) -Destination (Join-Path $ProductionPath $entry.Name)
        $moved.Add($entry.Name)
    }
    # A retained rollback build must not carry a stale quit request into startup.
    Clear-OwnHandshake $backup
    Copy-Item -LiteralPath (Join-Path $package 'manifest.json') -Destination (Join-Path $ProductionPath '.hbox-build-manifest.json')
    $launched = Start-Hbox
    Write-DeploymentEvent 'process-started' @{ processId = $launched.Id }
    Wait-Healthy $launched
    Write-Host "Deployment healthy. Previous build: $backup"
    # Cleanup failure must never roll back an already healthy production player.
    # Keep this deployment's backup regardless of folder timestamps.
    try {
        & (Join-Path $PSScriptRoot 'Clear-HboxPreviousBuilds.ps1') -ProductionPath $ProductionPath -KeepBackup $backup
    } catch {
        Write-Warning "Deployment is healthy, but old-build cleanup failed: $($_.Exception.Message)"
    }
} catch {
    $failure = $_
    if ($newMoved) {
        if ($null -ne $launched) {
            $launched.Refresh()
            if (!$launched.HasExited) {
                # A replacement may already be generating despite failed HTTP health.
                try { Stop-HboxSafely $launched }
                catch { throw "Startup failed: $failure. Safe rollback could not stop the new build: $_. Folders were preserved. Previous build: $backup" }
            }
        }
        foreach ($name in $moved) {
            Move-Item -LiteralPath (Join-Path $ProductionPath $name) -Destination (Join-Path $backup $name)
        }
        Move-Item -LiteralPath $ProductionPath -Destination $candidate
    }
    if ($oldMoved) { Move-Item -LiteralPath $backup -Destination $ProductionPath }
    if ($stopped -and @(Get-HboxProcess).Count -eq 0) {
        # Remove the old handshake before restarting the previous build.
        Clear-OwnHandshake $ProductionPath
        $restored = Start-Hbox
        Wait-Healthy $restored
        Write-Host 'Previous HBOX build restored and healthy.'
    }
    throw $failure
} finally {
    Clear-OwnHandshake $ProductionPath
    $lock.Dispose()
}
