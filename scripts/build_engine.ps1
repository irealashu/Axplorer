param(
    [string]$AxilCompiler = "C:\Users\ASHUTOSH SINGH\GitHub\irealashu\Axil\axil-lang\src\axilc.py"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$DllSource = Join-Path $RepoRoot "engine\axplorer_engine_dll.axil"
$DllOutput = Join-Path $RepoRoot "engine\axplorer_engine.dll"

if (-not (Test-Path $AxilCompiler)) {
    throw "Axil compiler not found at: $AxilCompiler"
}

Write-Host "[Axil Stage 8] Compiling $DllSource -> $DllOutput (windows-x86_64-dll -O2)..."
python $AxilCompiler $DllSource --target windows-x86_64-dll -O2 -o $DllOutput
if ($LASTEXITCODE -ne 0) {
    throw "Axil DLL compilation failed with exit code $LASTEXITCODE"
}

$size = (Get-Item $DllOutput).Length
Write-Host "[Axil Stage 8] Built in-process Win64 PE32+ DLL: $DllOutput ($size bytes)"
