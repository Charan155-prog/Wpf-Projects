<#
PowerShell helper to create a venv, install ML requirements, set STERILIZATIONGENIE_PYTHON, and run a test inference.
Usage:
  .\tools\test-venv-and-run-inference.ps1 -WorkbookPath "C:\path\to\workbook.xlsx"

Optional: set environment variable INSTALL_TENSORFLOW=1 in the session to install tensorflow into the venv.
#>
param(
    [string]$WorkbookPath = ""
)

$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path | Split-Path -Parent
$VenvPath = Join-Path $RepoRoot ".venv"
$PythonExe = Join-Path $VenvPath "Scripts\python.exe"

function Fail([string]$msg) {
    Write-Error $msg
    exit 1
}

if (-not (Get-Command python -ErrorAction SilentlyContinue)) {
    Fail "No 'python' found on PATH. Install Python and re-run this script."
}

if (-not (Test-Path $PythonExe)) {
    Write-Host "Creating virtual environment at: $VenvPath"
    python -m venv $VenvPath
    if ($LASTEXITCODE -ne 0) {
        Fail "Failed to create virtual environment."
    }
}

& $PythonExe -m pip install --upgrade pip setuptools wheel 2>&1 | Write-Host

$req = Join-Path $RepoRoot "SterilizationGenie\MLInference\requirements.txt"
if (Test-Path $req) {
    Write-Host "Installing requirements from $req"
    & $PythonExe -m pip install -r $req 2>&1 | Write-Host
} else {
    Write-Warning "SterilizationGenie/MLInference/requirements.txt not found. Skipping pip install -r requirements.txt"
}

if ($env:INSTALL_TENSORFLOW -eq '1') {
    Write-Host "INSTALL_TENSORFLOW=1 detected -- installing tensorflow (may take long)."
    & $PythonExe -m pip install tensorflow 2>&1 | Write-Host
}

$fullPython = (Resolve-Path $PythonExe).Path
Write-Host "Using Python: $fullPython"
$env:STERILIZATIONGENIE_PYTHON = $fullPython
try {
    setx STERILIZATIONGENIE_PYTHON "$fullPython" > $null
} catch {
    Write-Warning "Failed to persist STERILIZATIONGENIE_PYTHON with setx. You can set it manually."
}

if ([string]::IsNullOrWhiteSpace($WorkbookPath)) {
    Write-Host "No workbook path provided as parameter. You can re-run the script with -WorkbookPath or enter one now."
    $WorkbookPath = Read-Host "Enter path to workbook (or leave blank to exit)"
    if ([string]::IsNullOrWhiteSpace($WorkbookPath)) {
        Write-Host "No workbook supplied -- script completed environment setup."
        exit 0
    }
}

if (-not (Test-Path $WorkbookPath)) {
    Fail "Workbook path not found: $WorkbookPath"
}

$Runner = Join-Path $RepoRoot "SterilizationGenie\MLInference\run_inference_bridge.py"
$Script = Join-Path $RepoRoot "SterilizationGenie\MLInference\inference_anomaly_detection.py"
$ModelDir = Join-Path $RepoRoot "SterilizationGenie\MLInference\models"
$Out = Join-Path $RepoRoot "SterilizationGenie\MLInference\test_output.csv"

if (-not (Test-Path $Runner)) {
    Fail "Runner script not found: $Runner"
}
if (-not (Test-Path $Script)) {
    Fail "Inference script not found: $Script"
}
if (-not (Test-Path $ModelDir)) {
    Write-Warning "Model directory not found: $ModelDir -- inference may fail if models are missing."
}

Write-Host "Running inference bridge... this may take a while depending on model and workbook size."
& $fullPython $Runner $Script $WorkbookPath $ModelDir $Out
if ($LASTEXITCODE -ne 0) {
    Write-Warning "Python exited with code $LASTEXITCODE -- see output above for the traceback."
}

if (Test-Path $Out) {
    Write-Host "Inference output written to: $Out"
    Write-Host "Showing first 20 lines:"
    Get-Content $Out -TotalCount 20 | ForEach-Object { Write-Host $_ }
    exit 0
} else {
    Fail "Inference did not produce output CSV. Check console output for Python stderr/traceback."
}
