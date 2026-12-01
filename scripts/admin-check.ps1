<#
.SYNOPSIS
  Runs, in one go, the verifications that only work with administrator rights (MFT engine, USN live updates).
.DESCRIPTION
  Run it in an elevated ("Run as administrator") PowerShell window:
    powershell -ExecutionPolicy Bypass -File D:\Projects\DiskLens\scripts\admin-check.ps1

  What it does:
    1. .\build.ps1 test -Admin   (all tests, including the ones that require admin)
    2. Builds the Bench tool and runs "elevated-check":
       an MFT scan of C:\ and D:\, a comparison of the MFT engine against the Dir engine, and a short USN live-update check under %TEMP%.
  It does not change any system settings. Temporary files are created only under %TEMP% and deleted afterwards.
  Outputs: artifacts\admin-check\tests.log, bench-build.log, elevated-check.log
#>
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$root = Split-Path -Parent $PSScriptRoot
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'This script must be run as administrator: right-click PowerShell and choose "Run as administrator".' -ForegroundColor Red
    exit 3
}

$out = Join-Path $root 'artifacts\admin-check'
New-Item -ItemType Directory -Force -Path $out | Out-Null
Set-Location $root

Write-Host '1/2 Running tests (including admin tests, may take a few minutes)...' -ForegroundColor Cyan
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'build.ps1') test -Admin *> (Join-Path $out 'tests.log')
$testCode = $LASTEXITCODE
$summary = Select-String -Path (Join-Path $out 'tests.log') -Pattern '\.Tests\.dll \(net' | ForEach-Object { $_.Line.Trim() }
$summary | ForEach-Object { Write-Host "   $_" }

Write-Host '2/2 MFT and USN check (elevated-check)...' -ForegroundColor Cyan
$benchArtifacts = Join-Path $root 'artifacts\bench'
& $dotnet build (Join-Path $root 'tools\DiskLens.Bench\DiskLens.Bench.csproj') -c Release -nologo --artifacts-path $benchArtifacts *> (Join-Path $out 'bench-build.log')
if ($LASTEXITCODE -ne 0) {
    Write-Host '   Bench build failed, details: artifacts\admin-check\bench-build.log' -ForegroundColor Red
    $benchCode = $LASTEXITCODE
}
else {
    $bench = Join-Path $benchArtifacts 'bin\DiskLens.Bench\release_win-x64\DiskLens.Bench.exe'
    & $bench elevated-check *> (Join-Path $out 'elevated-check.log')
    $benchCode = $LASTEXITCODE
    Get-Content (Join-Path $out 'elevated-check.log') | Select-String -Pattern '"kind":"elevatedCheck"' | ForEach-Object { Write-Host "   $($_.Line)" }
}

Write-Host ''
if ($testCode -eq 0 -and $benchCode -eq 0) {
    Write-Host 'RESULT: All passed.' -ForegroundColor Green
}
else {
    Write-Host "RESULT: Problems found (tests: $testCode, elevated-check: $benchCode). Logs: $out" -ForegroundColor Yellow
}
Write-Host "Logs: $out"
if ($testCode -ne 0) { exit $testCode }
exit $benchCode
