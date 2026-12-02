param([switch]$RecapOnly)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Push-Location $projectRoot
try {
    $jsonDll = Get-ChildItem 'Library/PackageCache/com.unity.nuget.newtonsoft-json*/Runtime/Newtonsoft.Json.dll' | Select-Object -First 1
    if (!$jsonDll) { throw 'Open the Unity project once to resolve its Newtonsoft.Json package.' }
    $buildOptions = @()
    if ($RecapOnly) { $buildOptions += '-p:StartupObject=RecapTests' }
    else { $buildOptions += '-p:StartupObject=Tests' }
    dotnet build Tests/Discord/DiscordTests.csproj --no-incremental "-p:NewtonsoftPath=$($jsonDll.FullName)" @buildOptions -v:quiet
    if ($LASTEXITCODE -ne 0) { throw 'Discord regression test build failed.' }
    dotnet run --project Tests/Discord/DiscordTests.csproj --no-build
    if ($LASTEXITCODE -ne 0) { throw 'Discord regression tests failed.' }
} finally { Pop-Location }
