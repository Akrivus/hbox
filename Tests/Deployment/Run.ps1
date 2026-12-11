$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Push-Location $root
$fixture = Join-Path $root ('Temp\DeploymentTests\Integration-' + [guid]::NewGuid().ToString('N'))
$live = Join-Path $fixture 'HBOX'
$source = Join-Path $fixture 'source'
function Assert($condition, [string]$message) { if (!$condition) { throw $message }; Write-Host "PASS: $message" }
function Save-Manifest([string]$folder) {
    $files = @(Get-ChildItem -LiteralPath $folder -File -Recurse | ForEach-Object {
        @{ path = $_.FullName.Substring($folder.Length + 1); sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
    })
    @{ files = $files } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $folder '.hbox-build-manifest.json') -Encoding UTF8
}
function Stage([switch]$FullTransfer) {
    $release = & (Join-Path $root 'Tools\Deployment\Stage-Hbox.ps1') -BuildPath $source -RemoteDesktop $fixture -InterPacketGapMs 0 -PassThru -FullTransfer:$FullTransfer
    $release.PackagePath
}
function Complete([string]$package, [bool]$bootstrap = $false, [int]$drainSeconds = 10, [bool]$legacy = $false) {
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $package 'Complete-HboxDeployment.ps1'), '-ProductionPath', $live, '-StartupTimeoutSeconds', '5', '-DrainTimeoutSeconds', $drainSeconds)
    if ($bootstrap) { $arguments += '-Bootstrap' }
    if ($legacy) { $arguments += '-LegacyBootstrap' }
    $output = & powershell.exe @arguments 2>&1
    $exitCode = $LASTEXITCODE
    $output | Out-Host
    if ($exitCode -ne 0) { throw ($output -join "`n") }
}
function Production-Process { @(Get-Process -Name HBOX -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $live 'HBOX.exe') }) }
try {
    & (Join-Path $PSScriptRoot 'StartupTests.ps1')
    & (Join-Path $PSScriptRoot 'CleanupTests.ps1')
    dotnet run --project Tests/Deployment/DeploymentTests.csproj
    if ($LASTEXITCODE -ne 0) { throw 'Drain tests failed.' }
    dotnet build Tests/Deployment/FakeHbox.csproj --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Fake application build failed.' }
    New-Item -ItemType Directory -Path $live,$source -Force | Out-Null
    Copy-Item -Path (Join-Path $root 'Temp\DeploymentTests\Fake\net10.0\*') -Destination $source -Recurse
    New-Item -ItemType Directory -Path (Join-Path $source 'HBOX_Data') | Out-Null
    Set-Content -LiteralPath (Join-Path $source 'HBOX_Data\version') -Value 'v1'
    Copy-Item -Path (Join-Path $source '*') -Destination $live -Recurse
    Save-Manifest $live
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    $listener.Stop()
    @(@{ Type = 'server'; Port = $port }, @{ Type = 'channels'; Enabled = @('test') }) | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $live 'hbox.json')
    New-Item -ItemType Directory -Path (Join-Path $live 'Vault') | Out-Null
    Set-Content -LiteralPath (Join-Path $live 'Vault\keep.txt') -Value 'persistent'

    $package = Stage
    Complete $package $true
    Assert ((Production-Process).Count -eq 1) 'bootstrap launches production'
    Assert ((Get-Content -LiteralPath (Join-Path $live 'Vault\keep.txt')) -eq 'persistent') 'bootstrap preserves Vault and config'
    New-Item -ItemType Directory -Path (Join-Path $source 'empty-root') | Out-Null

    $package = Stage
    $before = (Production-Process)[0].Id
    $rejected = $false
    try { Complete $package $false 3 $true } catch { $rejected = $_ -match 'cannot verify generator status' }
    Assert $rejected 'legacy bootstrap refuses shutdown without verifiable generator status'
    Assert ((Production-Process)[0].Id -eq $before) 'rejected legacy bootstrap leaves production running'
    Set-Content -LiteralPath (Join-Path $live 'HBOX_Data\legacy-status') -Value 'valid'
    $rejected = $false
    try { Complete $package $false 5 $true } catch { $rejected = $_ -match 'no responsive main window' }
    Assert $rejected 'legacy bootstrap reads a multi-generator array and refuses to force-kill a windowless process'
    Assert ((Production-Process)[0].Id -eq $before) 'windowless legacy process is left running'
    Remove-Item -LiteralPath (Join-Path $live 'HBOX_Data\legacy-status')

    $package = Stage
    Set-Content -LiteralPath (Join-Path $live 'HBOX_Data\never-ready') -Value 'busy'
    Set-Content -LiteralPath (Join-Path $live '.hbox-deploy-status.json') -Value '{"token":"stale","ready":true}'
    $before = (Production-Process)[0].Id
    $rejected = $false
    try { Complete $package $false 2 } catch { $rejected = $_ -match 'Drain timed out' }
    Assert $rejected 'drain timeout rejects deployment despite stale ready status'
    Assert ((Production-Process)[0].Id -eq $before) 'drain timeout leaves production running'
    Assert (!(Test-Path -LiteralPath (Join-Path $live '.hbox-deploy-request.json'))) 'drain timeout removes request so generation can resume'
    Remove-Item -LiteralPath (Join-Path $live 'HBOX_Data\never-ready')

    Set-Content -LiteralPath (Join-Path $source 'HBOX_Data\version') -Value 'v2'
    $package = Stage
    Complete $package
    Assert ((Get-Content -LiteralPath (Join-Path $live 'HBOX_Data\version')) -eq 'v2') 'normal deployment drains and replaces build'
    Assert ((Get-Content -LiteralPath (Join-Path $live 'Vault\keep.txt')) -eq 'persistent') 'normal deployment preserves persistent data'
    Assert (Test-Path -LiteralPath (Join-Path $live 'empty-root') -PathType Container) 'new empty build directories survive activation'
    $staleQuit = @(Get-ChildItem -LiteralPath (Join-Path $fixture 'HBOX_deploy') -Directory -Filter 'previous-*' | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName '.hbox-deploy-request.json') })
    Assert ($staleQuit.Count -eq 0) 'retained rollback builds contain no stale quit requests'
    $backups = @(Get-ChildItem -LiteralPath (Join-Path $fixture 'HBOX_deploy') -Directory -Filter 'previous-*')
    Assert ($backups.Count -eq 1) 'successful deployment retains exactly one rollback build'
    Assert (!(Test-Path -LiteralPath (Join-Path $package 'build'))) 'successful activation leaves no incoming build payload'

    . (Join-Path $PSScriptRoot 'RemoteClientTests.ps1')
    Test-RemoteClient $root $source $fixture $live

    $package = Stage -FullTransfer
    Set-Content -LiteralPath (Join-Path $package 'build\HBOX_Data\version') -Value 'corrupted'
    $before = (Production-Process)[0].Id
    @{ token = 'another-operator'; quit = $false } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $live '.hbox-deploy-request.json') -Encoding UTF8
    $rejected = $false
    try { Complete $package } catch { $rejected = $_ -match 'Checksum mismatch' }
    Assert $rejected 'checksum corruption is rejected'
    Assert ((Production-Process)[0].Id -eq $before) 'checksum failure leaves running production untouched'
    Assert ((Get-Content -LiteralPath (Join-Path $live '.hbox-deploy-request.json') -Raw | ConvertFrom-Json).token -eq 'another-operator') 'failed preparation preserves another operator drain request'
    Remove-Item -LiteralPath (Join-Path $live '.hbox-deploy-request.json')

    New-Item -ItemType Directory -Path (Join-Path $source 'Vault') | Out-Null
    Set-Content -LiteralPath (Join-Path $source 'Vault\unexpected') -Value 'collision'
    $package = Stage
    $rejected = $false
    try { Complete $package } catch { $rejected = $_ -match 'conflicts with persistent' }
    Assert $rejected 'persistent data collision is rejected and previous process restarted'
    Assert ((Production-Process).Count -eq 1) 'production is running after rejected collision'
    # Remove only the fixture entry created above; no recursive deletion.
    Remove-Item -LiteralPath (Join-Path $source 'Vault\unexpected')
    Remove-Item -LiteralPath (Join-Path $source 'Vault')

    Set-Content -LiteralPath (Join-Path $source 'HBOX_Data\bad-health') -Value 'fail'
    $backupsBeforeFailure = @(Get-ChildItem -LiteralPath (Join-Path $fixture 'HBOX_deploy') -Directory -Filter 'previous-*' | ForEach-Object FullName)
    $package = Stage
    $rejected = $false
    try { Complete $package } catch { $rejected = $_ -match 'did not become healthy' }
    Assert $rejected 'unhealthy startup reports failure after automatic rollback'
    Assert (!(Test-Path -LiteralPath (Join-Path $live 'HBOX_Data\bad-health'))) 'rollback restores previous build'
    Assert ((Get-Content -LiteralPath (Join-Path $live 'Vault\keep.txt')) -eq 'persistent') 'rollback restores persistent data'
    Assert ((Production-Process).Count -eq 1) 'rollback restarts healthy production'
    Assert (@($backupsBeforeFailure | Where-Object { !(Test-Path -LiteralPath $_) }).Count -eq 0) 'failed activation preserves existing rollback builds'
    Assert (Test-Path -LiteralPath (Join-Path $package 'build\HBOX_Data\bad-health')) 'failed activation preserves incoming payload for inspection'
    Write-Host 'All deployment integration checks passed. Fixture retained for inspection:' $fixture
} finally {
    # Only fixture processes, never the real production path.
    Get-Process -Name HBOX -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($fixture + '\', [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force
    Pop-Location
}
