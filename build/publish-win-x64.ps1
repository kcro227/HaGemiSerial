param(
    [switch]$SelfContained = $true,
    [string]$Runtime = 'win-x64',
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

# Prefer local .NET 11 SDK if installed in user profile
$localDotNet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'
if (Test-Path (Join-Path $localDotNet 'dotnet.exe')) {
    $env:DOTNET_ROOT = $localDotNet
    $env:PATH = "$localDotNet;$env:PATH"
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $repoRoot 'src\HaGemiSerial.App\HaGemiSerial.App.csproj'
$outDir = Join-Path $repoRoot "publish\$Runtime"

Write-Host "Publishing HaGemiSerial ($Configuration / $Runtime / SelfContained=$SelfContained)..." -ForegroundColor Cyan

$argsList = @(
    'publish', $appProj,
    '-c', $Configuration,
    '-r', $Runtime,
    '-o', $outDir,
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=none',
    '-p:DebugSymbols=false'
)

if ($SelfContained) {
    $argsList += '--self-contained', 'true'
} else {
    $argsList += '--self-contained', 'false'
}

& dotnet @argsList
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

Write-Host "Published successfully to: $outDir" -ForegroundColor Green
Get-ChildItem $outDir | Select-Object Name, @{N='MB';E={[math]::Round($_.Length/1MB,2)}}
