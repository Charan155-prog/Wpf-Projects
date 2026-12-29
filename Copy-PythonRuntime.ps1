param(
    [Parameter(Mandatory = $true)]
    [string]$OutputPath,

    [Parameter(Mandatory = $true)]
    [string]$VenvPath
)

$ErrorActionPreference = "Stop"

function Copy-Tree {
    param(
        [string]$Source,
        [string]$Destination
    )

    if (-not (Test-Path -LiteralPath $Source)) {
        return
    }

    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    robocopy $Source $Destination /E /MT:16 /R:1 /W:1 /NFL /NDL /NJH /NJS /NP /XF *.pyc /XD __pycache__ | Out-Null
    if ($LASTEXITCODE -gt 7) {
        throw "robocopy failed from '$Source' to '$Destination' with exit code $LASTEXITCODE"
    }
}

function Copy-FileIfExists {
    param(
        [string]$Source,
        [string]$DestinationDirectory
    )

    if (Test-Path -LiteralPath $Source) {
        New-Item -ItemType Directory -Force -Path $DestinationDirectory | Out-Null
        $sourceDirectory = Split-Path -Parent $Source
        $fileName = Split-Path -Leaf $Source
        robocopy $sourceDirectory $DestinationDirectory $fileName /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -gt 7) {
            throw "robocopy failed for '$Source' with exit code $LASTEXITCODE"
        }
    }
}

$venvFullPath = [System.IO.Path]::GetFullPath($VenvPath)
$outputFullPath = [System.IO.Path]::GetFullPath($OutputPath)
$venvPython = Join-Path $venvFullPath "Scripts\python.exe"
$pyvenvCfg = Join-Path $venvFullPath "pyvenv.cfg"

if (-not (Test-Path -LiteralPath $venvPython)) {
    throw "Virtual environment Python was not found: $venvPython"
}

$pythonHome = (& $venvPython -c "import sys; print(sys.base_prefix)") | Select-Object -First 1
if ($null -eq $pythonHome) {
    $pythonHome = ""
}
$pythonHome = $pythonHome.Trim()
if (-not (Test-Path -LiteralPath (Join-Path $pythonHome "python.exe"))) {
    throw "Base Python runtime was not found: $pythonHome"
}

New-Item -ItemType Directory -Force -Path $outputFullPath | Out-Null

$runtimeDirectories = @("DLLs", "Lib", "libs", "tcl")
foreach ($directory in $runtimeDirectories) {
    Copy-Tree -Source (Join-Path $pythonHome $directory) -Destination (Join-Path $outputFullPath $directory)
}

$runtimeFiles = @(
    "python.exe",
    "pythonw.exe",
    "python3.dll",
    "python313.dll",
    "vcruntime140.dll",
    "vcruntime140_1.dll"
)

foreach ($file in $runtimeFiles) {
    Copy-FileIfExists -Source (Join-Path $pythonHome $file) -DestinationDirectory $outputFullPath
}

$sourceSitePackages = Join-Path $venvFullPath "Lib\site-packages"
$targetSitePackages = Join-Path $outputFullPath "Lib\site-packages"
Copy-Tree -Source $sourceSitePackages -Destination $targetSitePackages

$pythonExe = Join-Path $outputFullPath "python.exe"
if (-not (Test-Path -LiteralPath $pythonExe)) {
    throw "Bundled Python was not created: $pythonExe"
}

Write-Host "Bundled Python runtime ready: $outputFullPath"
