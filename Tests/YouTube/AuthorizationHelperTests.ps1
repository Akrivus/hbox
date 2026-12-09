$ErrorActionPreference = 'Stop'
$fixtureRoot = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) ('Temp/YouTubeTests/oauth-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($fixtureRoot) | Out-Null
$fixtureClientPath = Join-Path $fixtureRoot 'client.json'
$fixtureOutputPath = Join-Path $fixtureRoot 'authorized.json'
$fixtureClient = @{ installed = @{ client_id = 'fixture-client'; client_secret = 'fixture-secret' } } | ConvertTo-Json
[IO.File]::WriteAllText($fixtureClientPath, $fixtureClient)
$fixtureState = @{ GrantCalls = 0; MineCalls = 0; Socket = $null }
function Start-Process {
    param([string]$FilePath)
    if (!$FilePath.StartsWith('https://accounts.google.com/o/oauth2/v2/auth?')) { throw 'Unexpected auth URL' }
    $fixtureQuery = @{}
    foreach ($fixturePair in ([Uri]$FilePath).Query.TrimStart('?').Split('&')) {
        $fixtureParts = $fixturePair.Split([char[]]'=', 2)
        $fixtureQuery[$fixtureParts[0]] = [Uri]::UnescapeDataString($fixtureParts[1])
    }
    if ($fixtureQuery.code_challenge_method -ne 'S256' -or $fixtureQuery.code_challenge.Length -ne 43 -or
        $fixtureQuery.scope -ne 'https://www.googleapis.com/auth/youtube.force-ssl' -or $fixtureQuery.access_type -ne 'offline') { throw 'OAuth parameters incorrect' }
    $fixtureState.Redirect = [Uri]$fixtureQuery.redirect_uri
    if ($fixtureState.Redirect.Host -ne '127.0.0.1') { throw 'Not loopback' }
    $fixtureState.Challenge = $fixtureQuery.code_challenge
    $fixtureState.Socket = [Net.Sockets.TcpClient]::new()
    $fixtureState.Socket.Connect('127.0.0.1', $fixtureState.Redirect.Port)
    $fixtureCallbackState = if ($fixtureState.BadState) { 'wrong-state' } else { $fixtureQuery.state }
    $fixtureRequest = [Text.Encoding]::ASCII.GetBytes("GET /?state=$fixtureCallbackState&code=fixture-code HTTP/1.1`r`nHost: localhost`r`n`r`n")
    $fixtureState.Socket.GetStream().Write($fixtureRequest, 0, $fixtureRequest.Length)
}
function Invoke-RestMethod {
    param([string]$Method, [string]$Uri, $Body, $Headers)
    if ($Uri -eq 'https://oauth2.googleapis.com/token') {
        $fixtureState.GrantCalls++
        if ($Body.grant_type -ne 'authorization_code' -or $Body.code -ne 'fixture-code' -or
            $Body.client_id -ne 'fixture-client' -or $Body.client_secret -ne 'fixture-secret' -or
            $Body.redirect_uri -ne $fixtureState.Redirect.AbsoluteUri) { throw 'Code exchange incorrect' }
        $fixtureHash = [Security.Cryptography.SHA256]::Create()
        try { $fixtureActual = [Convert]::ToBase64String($fixtureHash.ComputeHash([Text.Encoding]::ASCII.GetBytes($Body.code_verifier))).TrimEnd('=').Replace('+','-').Replace('/','_') }
        finally { $fixtureHash.Dispose() }
        if ($fixtureActual -ne $fixtureState.Challenge) { throw 'PKCE mismatch' }
        return @{ access_token = 'fixture-access'; refresh_token = 'fixture-refresh' }
    }
    if ($Uri -ne 'https://youtube.googleapis.com/youtube/v3/channels?part=id,snippet&mine=true' -or $Headers.Authorization -ne 'Bearer fixture-access') { throw 'Unexpected network request' }
    $fixtureState.MineCalls++
    return @{ items = @(@{ id = 'UCaaaaaaaaaaaaaaaaaaaaaa'; snippet = @{ title = 'Fixture HBOX' } }) }
}
try {
    & (Join-Path $PSScriptRoot '../../Tools/AuthorizeYouTubeChat.ps1') -ClientSecretsPath $fixtureClientPath -OutputPath $fixtureOutputPath
    $fixtureSaved = Get-Content -LiteralPath $fixtureOutputPath -Raw | ConvertFrom-Json
    if ($fixtureSaved.type -ne 'authorized_user' -or $fixtureSaved.refresh_token -ne 'fixture-refresh' -or
        $fixtureSaved.access_token -or $fixtureState.GrantCalls -ne 1 -or $fixtureState.MineCalls -ne 1) { throw 'Wrong saved credentials or request count' }
    $fixtureRefused = $false
    try { & (Join-Path $PSScriptRoot '../../Tools/AuthorizeYouTubeChat.ps1') -ClientSecretsPath $fixtureClientPath -OutputPath $fixtureOutputPath }
    catch { $fixtureRefused = $_.Exception.Message.Contains('already exists') }
    if (!$fixtureRefused) { throw 'Existing credentials were not protected' }
    $fixtureState.Socket.Dispose(); $fixtureState.BadState = $true
    $fixtureRejectedOutput = Join-Path $fixtureRoot 'rejected.json'
    $fixtureRejected = $false
    try { & (Join-Path $PSScriptRoot '../../Tools/AuthorizeYouTubeChat.ps1') -ClientSecretsPath $fixtureClientPath -OutputPath $fixtureRejectedOutput }
    catch { $fixtureRejected = $_.Exception.Message.Contains('state did not match') }
    if (!$fixtureRejected -or (Test-Path -LiteralPath $fixtureRejectedOutput) -or $fixtureState.GrantCalls -ne 1) { throw 'Invalid callback state was not rejected before code exchange' }
    Write-Host 'PASS: OAuth helper loopback callback, state, PKCE, offline exchange, channel verification, private file shape and overwrite protection. No Google requests or browser launched.'
} finally { if ($fixtureState.Socket) { $fixtureState.Socket.Dispose() } }
