$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Push-Location $projectRoot
try {
    $jsonDll = Get-ChildItem 'Library/PackageCache/com.unity.nuget.newtonsoft-json*/Runtime/Newtonsoft.Json.dll' | Select-Object -First 1
    if (!$jsonDll) { throw 'Open the Unity project once to resolve its Newtonsoft.Json package.' }
    dotnet run --project Tests/Beats/BeatsTests.csproj "-p:NewtonsoftPath=$($jsonDll.FullName)" @args
    if ($LASTEXITCODE -ne 0) { throw 'Beat exporter regression tests failed.' }
    node --test Tests/Beats/ImageTests.cjs
    if ($LASTEXITCODE -ne 0) { throw 'Beat image layout tests failed.' }
} finally { Pop-Location }
