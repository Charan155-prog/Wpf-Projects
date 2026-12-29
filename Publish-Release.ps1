param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$OutputPath = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "SterilizationGenie\SterilizationGenie.csproj"

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot "artifacts\release\SterilizationGenie-$Runtime"
}

if (-not (Test-Path -LiteralPath $projectPath)) {
    throw "Project file not found: $projectPath"
}

New-Item -ItemType Directory -Force -Path $OutputPath | Out-Null

dotnet publish $projectPath `
    --configuration $Configuration `
    --runtime $Runtime `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $OutputPath

$requiredPaths = @(
    "SterilizationGenie.exe",
    "Python\python.exe",
    "Python\Lib\site-packages\numpy",
    "Python\Lib\site-packages\pandas",
    "Python\Lib\site-packages\sklearn",
    "Python\Lib\site-packages\tensorflow",
    "MLInference\03_inference_V.1.1.0.py",
    "MLInference\inference_session_worker.py",
    "MLInference\models",
    "MLInference\requirements.txt"
)

$missing = @()
foreach ($relativePath in $requiredPaths) {
    $candidate = Join-Path $OutputPath $relativePath
    if (-not (Test-Path -LiteralPath $candidate)) {
        $missing += $relativePath
    }
}

if ($missing.Count -gt 0) {
    throw "Publish completed, but required release files are missing: $($missing -join ', ')"
}

Write-Host ""
Write-Host "Release folder ready:" -ForegroundColor Green
Write-Host $OutputPath
Write-Host ""
Write-Host "Clean-system ready:" -ForegroundColor Green
Write-Host "Send this entire folder to QA. ML inference will use the bundled Python\python.exe runtime."
