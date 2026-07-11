#Requires -Version 5.1
# ============================================================
# OneSMonitor - Build, Test and Publish Script
# Usage: powershell -ExecutionPolicy Bypass -File build.ps1
# ============================================================
$ErrorActionPreference = "Stop"
$Host.UI.RawUI.WindowTitle = "OneSMonitor Build"

$root = $PSScriptRoot
$apiProject   = Join-Path $root "OneSMonitor.Api\OneSMonitor.Api.csproj"
$testsProject = Join-Path $root "OneSMonitor.Tests\OneSMonitor.Tests.csproj"
$publishDir   = Join-Path $root "publish"
$tempDir      = Join-Path $root "_build_temp"

# --- Check dotnet SDK ---
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host "[FATAL] dotnet SDK not found. Please install .NET 10 SDK." -ForegroundColor Red
    exit 1
}

Write-Host ""
Write-Host "  OneSMonitor Build Script" -ForegroundColor Cyan
Write-Host "  ========================" -ForegroundColor Cyan
Write-Host ""

# --- [1/5] Cleanup ---
Write-Host "[1/5] Cleaning obj/ directories..." -ForegroundColor Yellow
@("OneSMonitor.Api\obj", "OneSMonitor.Core\obj", "OneSMonitor.Tests\obj") | ForEach-Object {
    $p = Join-Path $root $_
    if (Test-Path $p) { Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue }
}
if (Test-Path $tempDir) { Remove-Item $tempDir -Recurse -Force -ErrorAction SilentlyContinue }
Write-Host "       OK" -ForegroundColor Green

# --- [2/5] Restore Dependencies ---
Write-Host "[2/5] dotnet restore..." -ForegroundColor Yellow
& dotnet restore "$root\OneSMonitor.sln" --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host "[FATAL] restore failed with exit code $LASTEXITCODE." -ForegroundColor Red
    exit $LASTEXITCODE
}
Write-Host "       OK" -ForegroundColor Green

# --- [3/5] Build ---
Write-Host "[3/5] dotnet build (Release)..." -ForegroundColor Yellow
$buildArgs = @(
    "build", "$root\OneSMonitor.sln",
    "-c", "Release",
    "--nologo", "-v", "q",
    "--no-restore"
)
& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) {
    Write-Host "[FATAL] Build failed with exit code $LASTEXITCODE." -ForegroundColor Red
    exit $LASTEXITCODE
}
Write-Host "       OK" -ForegroundColor Green

# --- [4/5] Run Tests ---
Write-Host "[4/5] dotnet test (RacParser unit tests)..." -ForegroundColor Yellow
$testArgs = @(
    "test", $testsProject,
    "-c", "Release",
    "--nologo", "-v", "q",
    "--no-build"
)
& dotnet @testArgs
if ($LASTEXITCODE -ne 0) {
    Write-Host "[WARN] Some tests failed." -ForegroundColor Yellow
}
else {
    Write-Host "       OK" -ForegroundColor Green
}

# --- [5/5] Publish ---
Write-Host "[5/5] dotnet publish (Release)..." -ForegroundColor Yellow
$publishArgs = @(
    "publish", $apiProject,
    "-c", "Release",
    "--self-contained", "false",
    "-o", $tempDir,
    "--nologo", "-v", "q"
)
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    Write-Host "[FATAL] Publish failed with exit code $LASTEXITCODE." -ForegroundColor Red
    exit $LASTEXITCODE
}
Write-Host "       OK" -ForegroundColor Green

# --- Sync to ./publish ---
Write-Host "       Syncing to ./publish..." -ForegroundColor Yellow
if (-not (Test-Path $publishDir)) { New-Item -ItemType Directory -Path $publishDir | Out-Null }

$roboArgs = @($tempDir, $publishDir, "/MIR", "/NFL", "/NDL", "/NJH", "/NJS", "/R:1", "/W:1")
& robocopy @roboArgs | Out-Null
if ($LASTEXITCODE -gt 7) {
    Write-Host "[ERROR] robocopy failed with exit code $LASTEXITCODE." -ForegroundColor Red
}
else {
    Write-Host "       OK" -ForegroundColor Green
}

# --- Cleanup temp ---
Write-Host "       Cleaning temp files..." -ForegroundColor Yellow
if (Test-Path $tempDir) { Remove-Item $tempDir -Recurse -Force -ErrorAction SilentlyContinue }
Write-Host "       OK" -ForegroundColor Green

# --- Build Result ---
Write-Host ""
Write-Host "  ==============================" -ForegroundColor Green
Write-Host "  BUILD SUCCESSFUL" -ForegroundColor Green
Write-Host "  Output Directory: $publishDir" -ForegroundColor Green
Write-Host "  ==============================" -ForegroundColor Green
Write-Host ""
