<#
.SYNOPSIS
  Launches the C# app in its isolated visual-verification mode and compares the three fixed scenes.

.EXAMPLE
  pwsh tools/capture-candidate.ps1 -AppDll src/HaGemiSerial.App/bin/Release/net11.0-windows/HaGemiSerial.App.dll
#>
param(
    [Parameter(Mandatory)] [string] $AppDll,
    [string] $OutputDirectory = '.shots/csharp-candidate'
)

$ErrorActionPreference = 'Stop'
$workspaceRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$resolvedAppDll = [IO.Path]::GetFullPath((Join-Path $workspaceRoot $AppDll))
$resolvedOutputDirectory = [IO.Path]::GetFullPath((Join-Path $workspaceRoot $OutputDirectory))
$portsPath = [IO.Path]::GetFullPath((Join-Path $workspaceRoot 'docs/golden/ports.json'))
$compareTool = Join-Path $workspaceRoot 'tools/compare-pixels.py'
$goldenDirectory = Join-Path $workspaceRoot 'docs/golden'
$dotnetCandidates = @(
    if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe' }
    (Get-Command dotnet.exe -CommandType Application -All -ErrorAction SilentlyContinue).Source
)

$dotnet = $null
foreach ($candidate in ($dotnetCandidates | Select-Object -Unique)) {
    if (-not $candidate -or -not (Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
    $sdkVersion = & $candidate --version 2>$null
    if ($LASTEXITCODE -eq 0 -and $sdkVersion -match '^11\.') {
        $dotnet = $candidate
        break
    }
}

if (-not $dotnet) {
    throw 'No active .NET 11 SDK was found. Install .NET SDK 11 in %LOCALAPPDATA%\Microsoft\dotnet or on PATH.'
}

$dotnetRoot = Split-Path -Parent $dotnet
$env:DOTNET_ROOT = $dotnetRoot
$env:PATH = "$dotnetRoot;$env:PATH"

if (-not (Test-Path -LiteralPath $resolvedAppDll -PathType Leaf)) {
    throw "C# app DLL not found: $resolvedAppDll"
}
if (-not (Test-Path -LiteralPath $portsPath -PathType Leaf)) {
    throw "Fixed port input not found: $portsPath"
}
if (-not (Test-Path -LiteralPath $compareTool -PathType Leaf)) {
    throw "Pixel comparison tool not found: $compareTool"
}

New-Item -ItemType Directory -Path $resolvedOutputDirectory -Force | Out-Null
$sceneNames = @('dark-empty', 'dark-draft', 'light-draft')
$captureLog = [System.Collections.Generic.List[string]]::new()
$captureLog.Add('# C# visual verification run')
$captureLog.Add('')
$captureLog.Add("- Captured at: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')")
$captureLog.Add("- Application: ``$resolvedAppDll``")
$captureLog.Add("- Windows: $([Environment]::OSVersion.VersionString)")
$captureLog.Add('- Viewport: 1280 x 800 pixels')
$captureLog.Add('- Fixed enumeration: `docs/golden/ports.json`')
$captureLog.Add('')

foreach ($sceneName in $sceneNames) {
    $candidatePath = Join-Path $resolvedOutputDirectory "csharp-$sceneName-1280x800.png"
    $referencePath = Join-Path $goldenDirectory "feiyu-$sceneName-1280x800.png"
    $diffPath = Join-Path $resolvedOutputDirectory "diff-$sceneName-1280x800.png"

    Write-Output "Capturing $sceneName"
    & $dotnet $resolvedAppDll --capture-scene $sceneName --capture-ports $portsPath --capture-output $candidatePath
    if ($LASTEXITCODE -ne 0) {
        throw "Application capture failed for $sceneName with exit code $LASTEXITCODE."
    }

    $compareOutput = & python $compareTool $referencePath $candidatePath --diff $diffPath 2>&1
    $compareExitCode = $LASTEXITCODE
    if ($compareExitCode -gt 1) {
        throw "Pixel comparison failed for $sceneName with exit code $compareExitCode. $compareOutput"
    }

    $captureLog.Add("## $sceneName")
    $captureLog.Add('')
    $captureLog.Add("- Reference: ``docs/golden/feiyu-$sceneName-1280x800.png``")
    $captureLog.Add("- Candidate: ``$([IO.Path]::GetFileName($candidatePath))``")
    $captureLog.Add("- Difference image: ``$([IO.Path]::GetFileName($diffPath))``")
    $captureLog.Add("- Comparison exit code: ``$compareExitCode``")
    $captureLog.Add('')
    $captureLog.Add('```text')
    foreach ($line in $compareOutput) { $captureLog.Add([string]$line) }
    $captureLog.Add('```')
    $captureLog.Add('')
}

$reportPath = Join-Path $resolvedOutputDirectory 'verification-report.md'
[IO.File]::WriteAllLines($reportPath, $captureLog, [Text.UTF8Encoding]::new($false))
Write-Output "Saved candidate images, pixel differences, and report to $resolvedOutputDirectory"
Write-Output "Report: $reportPath"
