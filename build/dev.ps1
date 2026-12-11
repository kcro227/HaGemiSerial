param(
    [ValidateSet('Build', 'Test', 'Run')]
    [string]$Action = 'Build',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $repoRoot 'HaGemiSerial.sln'
$appProject = Join-Path $repoRoot 'src\HaGemiSerial.App\HaGemiSerial.App.csproj'
$dotnetCandidates = @(
    if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe' }
    (Get-Command dotnet.exe -CommandType Application -All -ErrorAction SilentlyContinue).Source
)

Push-Location -LiteralPath $repoRoot
try {
    $dotnet = $null
    foreach ($candidate in ($dotnetCandidates | Select-Object -Unique)) {
        if (!$candidate -or !(Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
        $sdk = & $candidate --version 2>$null
        if ($LASTEXITCODE -eq 0 -and $sdk -match '^11\.') {
            $dotnet = $candidate
            break
        }
    }
    if (!$dotnet) {
        throw 'No active .NET 11 SDK was found. Install .NET SDK 11 in %LOCALAPPDATA%\Microsoft\dotnet or on PATH.'
    }
    $dotnetRoot = Split-Path -Parent $dotnet
    $env:DOTNET_ROOT = $dotnetRoot
    $env:PATH = "$dotnetRoot;$env:PATH"
    # This sandbox cannot host the MSBuild node-reuse server (it fails to start and
    # reports "MSBuild server unavailable"), so force in-process builds for Build/Test.
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
    $env:MSBUILDDISABLENODEREUSE = '1'
    Write-Host "Using .NET SDK $sdk ($dotnet)"
    switch ($Action) {
        Build { & $dotnet build $solution --configuration $Configuration }
        Test  { & $dotnet test $solution --configuration $Configuration }
        Run   { & $dotnet run --project $appProject --configuration $Configuration }
    }
    $result = $LASTEXITCODE
}
finally {
    Pop-Location
}
exit $result
