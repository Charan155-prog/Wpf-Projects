param(
    [string]$ReleasePath = "",
    [switch]$SkipPythonCheck
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ReleasePath)) {
    $ReleasePath = Join-Path $repoRoot "artifacts\release\SterilizationGenie-win-x64"
}

function Add-Failure {
    param([string]$Message)
    $script:Failures += $Message
    Write-Host "[FAIL] $Message" -ForegroundColor Red
}

function Add-Ok {
    param([string]$Message)
    Write-Host "[ OK ] $Message" -ForegroundColor Green
}

function Find-Python {
    param([string]$BasePath)

    $candidates = @(
        (Join-Path $BasePath "Python\python.exe"),
        (Join-Path $BasePath "python.exe")
    )

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }

    $current = Get-Item -LiteralPath $BasePath
    while ($null -ne $current) {
        $venvPython = Join-Path $current.FullName ".venv\Scripts\python.exe"
        if (Test-Path -LiteralPath $venvPython) {
            return (Resolve-Path -LiteralPath $venvPython).Path
        }
        $current = $current.Parent
    }

    $pathPython = Get-Command python.exe -ErrorAction SilentlyContinue
    if ($pathPython) {
        return $pathPython.Source
    }

    $pathPython3 = Get-Command python3.exe -ErrorAction SilentlyContinue
    if ($pathPython3) {
        return $pathPython3.Source
    }

    return ""
}

$Failures = @()
$ReleasePath = [System.IO.Path]::GetFullPath($ReleasePath)

Write-Host "Checking release folder:"
Write-Host $ReleasePath
Write-Host ""

if (-not (Test-Path -LiteralPath $ReleasePath)) {
    Add-Failure "Release folder not found."
} else {
    Add-Ok "Release folder exists."
}

$requiredPaths = @(
    "SterilizationGenie.exe",
    "Python\python.exe",
    "MLInference\03_inference_V.1.1.0.py",
    "MLInference\inference_session_worker.py",
    "MLInference\requirements.txt",
    "MLInference\models"
)

foreach ($relativePath in $requiredPaths) {
    $candidate = Join-Path $ReleasePath $relativePath
    if (Test-Path -LiteralPath $candidate) {
        Add-Ok "Found $relativePath"
    } else {
        Add-Failure "Missing $relativePath"
    }
}

if (-not $SkipPythonCheck) {
    $python = Find-Python -BasePath $ReleasePath
    if ([string]::IsNullOrWhiteSpace($python)) {
        Add-Failure "Python was not found. Install Python or ship Python\python.exe beside SterilizationGenie.exe."
    } else {
        Add-Ok "Python found: $python"
        $importCheck = "import numpy, pandas, openpyxl, joblib, sklearn, tensorflow, keras; print('ML imports OK')"
        & $python -c $importCheck
        if ($LASTEXITCODE -eq 0) {
            Add-Ok "Required ML Python packages import successfully."
        } else {
            Add-Failure "Python was found, but one or more ML packages are missing. Run: python -m pip install -r MLInference\requirements.txt"
        }
    }
}

Write-Host ""
if ($Failures.Count -gt 0) {
    Write-Host "Release verification failed:" -ForegroundColor Red
    foreach ($failure in $Failures) {
        Write-Host " - $failure" -ForegroundColor Red
    }
    exit 1
}

Write-Host "Release verification passed." -ForegroundColor Green
