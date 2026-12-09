param(
    [Parameter(Mandatory = $true)][string]$ClientSecretsPath,
    [string]$OutputPath = 'youtube-chat-oauth.json'
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $OutputPath) { throw 'Output already exists. Choose a new path or move the old credentials first.' }
try { $taskClient = (Get-Content -LiteralPath $ClientSecretsPath -Raw | ConvertFrom-Json).installed }
catch { throw 'Could not read the downloaded Google Desktop client JSON.' }
if (!$taskClient.client_id -or !$taskClient.client_secret) { throw 'Use a Google OAuth Desktop app client JSON.' }
function ConvertTo-Base64Url([byte[]]$Bytes) { [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') }
$taskRandom = [Security.Cryptography.RandomNumberGenerator]::Create()
try {
    $taskBytes = New-Object byte[] 32
    $taskRandom.GetBytes($taskBytes); $taskVerifier = ConvertTo-Base64Url $taskBytes
    $taskRandom.GetBytes($taskBytes); $taskState = ConvertTo-Base64Url $taskBytes
} finally { $taskRandom.Dispose() }
$taskHash = [Security.Cryptography.SHA256]::Create()
try { $taskChallenge = ConvertTo-Base64Url ($taskHash.ComputeHash([Text.Encoding]::ASCII.GetBytes($taskVerifier))) }
finally { $taskHash.Dispose() }
$taskListener = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0)
$taskListener.Start()
try {
    $taskRedirect = "http://127.0.0.1:$($taskListener.LocalEndpoint.Port)/"
    $taskParams = [ordered]@{ client_id = $taskClient.client_id; redirect_uri = $taskRedirect; response_type = 'code';
        scope = 'https://www.googleapis.com/auth/youtube.force-ssl'; access_type = 'offline'; prompt = 'consent';
        state = $taskState; code_challenge = $taskChallenge; code_challenge_method = 'S256' }
    $taskQuery = ($taskParams.GetEnumerator() | ForEach-Object { [Uri]::EscapeDataString($_.Key) + '=' + [Uri]::EscapeDataString($_.Value) }) -join '&'
    Write-Host 'Sign in and select the HBOX YouTube channel in the browser. Waiting up to five minutes.'
    Start-Process ("https://accounts.google.com/o/oauth2/v2/auth?" + $taskQuery)
    $taskAccept = $taskListener.AcceptTcpClientAsync()
    if (!$taskAccept.Wait(300000)) { throw 'Authorization timed out.' }
    $taskSocket = $taskAccept.Result
    try {
        $taskSocket.ReceiveTimeout = 10000
        $taskStream = $taskSocket.GetStream()
        $taskReader = New-Object IO.StreamReader($taskStream, [Text.Encoding]::ASCII, $false, 1024, $true)
        $taskRequest = $taskReader.ReadLine()
        while ($taskReader.ReadLine()) { }
        $taskTarget = ($taskRequest -split ' ')[1]
        $taskUri = New-Object Uri([Uri]$taskRedirect, $taskTarget)
        $taskCallback = @{}
        foreach ($taskPair in $taskUri.Query.TrimStart('?').Split('&')) {
            $taskParts = $taskPair.Split([char[]]'=', 2)
            if ($taskParts.Length -eq 2) { $taskCallback[[Uri]::UnescapeDataString($taskParts[0])] = [Uri]::UnescapeDataString($taskParts[1].Replace('+', ' ')) }
        }
        $taskBody = 'Authorization response received. You may close this tab and return to PowerShell.'
        $taskResponse = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Type: text/plain`r`nContent-Length: $($taskBody.Length)`r`nConnection: close`r`n`r`n$taskBody")
        $taskStream.Write($taskResponse, 0, $taskResponse.Length)
        $taskReader.Dispose()
    } finally { $taskSocket.Dispose() }
} finally { $taskListener.Stop() }
if ($taskCallback.state -cne $taskState -or !$taskCallback.code) { throw 'Authorization was denied or the callback state did not match. No credentials saved.' }
try {
    $taskGrant = Invoke-RestMethod -Method Post -Uri 'https://oauth2.googleapis.com/token' -Body @{
        grant_type = 'authorization_code'; client_id = $taskClient.client_id; client_secret = $taskClient.client_secret;
        code = $taskCallback.code; redirect_uri = $taskRedirect; code_verifier = $taskVerifier }
    if (!$taskGrant.refresh_token -or !$taskGrant.access_token) { throw 'Missing token' }
    $taskChannels = Invoke-RestMethod -Uri 'https://youtube.googleapis.com/youtube/v3/channels?part=id,snippet&mine=true' -Headers @{ Authorization = 'Bearer ' + $taskGrant.access_token }
    if (@($taskChannels.items).Count -ne 1) { throw 'Select one YouTube channel' }
} catch { throw 'Google authorization or channel verification failed. No credentials saved. Check the consent setup and selected YouTube channel.' }
$taskOutput = [IO.Path]::GetFullPath($OutputPath)
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($taskOutput)) | Out-Null
$taskCredentials = @{ type = 'authorized_user'; client_id = $taskClient.client_id; client_secret = $taskClient.client_secret; refresh_token = $taskGrant.refresh_token } | ConvertTo-Json
[IO.File]::WriteAllText($taskOutput, $taskCredentials, (New-Object Text.UTF8Encoding($false)))
Write-Host "Authorized channel: $($taskChannels.items[0].snippet.title)"
Write-Host "ChatReplyChannelId: $($taskChannels.items[0].id)"
Write-Host "Private credentials saved to $taskOutput. Keep this file private and copy it to the HBOX machine."
