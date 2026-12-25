param(
    [switch]$SelfContained = $true,
    [switch]$ReadyToRun = $true,
    [switch]$SingleFile = $true,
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
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:MSBUILDDISABLENODEREUSE = '1'

$repoRoot = Split-Path -Parent $PSScriptRoot
$appProj = Join-Path $repoRoot 'src\HaGemiSerial.App\HaGemiSerial.App.csproj'
$outDir = Join-Path $repoRoot "publish\$Runtime"

Write-Host "Publishing HaGemiSerial ($Configuration / $Runtime / SelfContained=$SelfContained / ReadyToRun=$ReadyToRun / SingleFile=$SingleFile)..." -ForegroundColor Cyan

$argsList = @(
    'publish', $appProj,
    '-c', $Configuration,
    '-r', $Runtime,
    '-o', $outDir,
    '-p:DebugType=none',
    '-p:DebugSymbols=false'
)

if ($SingleFile) {
    $argsList += '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:EnableCompressionInSingleFile=true'
} else {
    $argsList += '-p:PublishSingleFile=false'
}

if ($ReadyToRun) {
    $argsList += '-p:PublishReadyToRun=true'
} else {
    $argsList += '-p:PublishReadyToRun=false'
}

if ($SelfContained) {
    $argsList += '--self-contained', 'true'
} else {
    $argsList += '--self-contained', 'false'
}

& dotnet @argsList
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Remove native Skia/HarfBuzz PDB debug symbols from release output
Get-ChildItem $outDir -Filter '*.pdb' -ErrorAction SilentlyContinue | Remove-Item -Force

# Add a compatibility launcher for legacy GPUs / broken iGPU drivers (forces Software rendering)
$softwareLauncher = Join-Path $outDir 'HaGemiSerial-Software.cmd'
"@echo off`r`nstart `"`" `"%~dp0HaGemiSerial.App.exe`" --software %*`r`n" | Set-Content -Path $softwareLauncher -Encoding Ascii -NoNewline

Write-Host "Published successfully to: $outDir" -ForegroundColor Green
Get-ChildItem $outDir | Select-Object Name, @{N='MB';E={[math]::Round($_.Length/1MB,2)}}

$propsXml = [xml](Get-Content (Join-Path $repoRoot 'Directory.Build.props'))
$version = ($propsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
if ([string]::IsNullOrWhiteSpace($version)) { $version = '0.1.0' }

$zipPath = Join-Path $repoRoot "publish\HaGemiSerial-v$version-$Runtime.zip"
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path (Join-Path $outDir '*') -DestinationPath $zipPath -CompressionLevel Optimal
$zipMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 2)
Write-Host "Packaged zip: $zipPath ($zipMb MB)" -ForegroundColor Green
