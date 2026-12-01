<#
.SYNOPSIS
  Live-update end-to-end check (plan M8): thin wrapper around "DiskLens.Bench live-check".
.DESCRIPTION
  Creates a fresh fixture under -Dir, scans it with the directory engine, attaches DiskLens.Live, runs the churn
  workload (creates, appends, renames, moves, a subtree delete, one big file written in chunks, case-only
  renames), waits for quiescence, compares the live store with a fresh scan per path and deletes the fixture.
  Watcher: the directory watcher (ReadDirectoryChangesExW) by default; -Usn uses the USN journal watcher and
  needs an elevated prompt. The exit code of the Bench is passed through:
    0 = no differences, 1 = differences or failure, 2 = usage, 3 = needs elevation / no active journal.
.EXAMPLE
  .\scripts\live-check.ps1
.EXAMPLE
  .\scripts\live-check.ps1 -Files 3000 -BigMb 256 -Dir D:\Projects\DiskLens\artifacts\livecheck
.EXAMPLE
  .\scripts\live-check.ps1 -Usn -Dir $env:TEMP     # elevated prompt
#>
param(
    [string]$Dir,
    [int]$Files = 10000,
    [int]$BigMb = 1024,
    [switch]$Usn,
    [int]$TimeoutSec = 120,
    [int]$Limit = 50,
    [switch]$Keep,
    [string]$BenchExe,
    [switch]$NoBuild,
    [string]$ArtifactsPath
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
if (-not $Dir) { $Dir = Join-Path $repo 'artifacts\livecheck' }
if (-not $ArtifactsPath) { $ArtifactsPath = Join-Path $repo 'artifacts\bench' }
$elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($Usn -and -not $elevated) {
    Write-Host 'live-check -Usn reads the USN change journal and needs an elevated prompt (or drop -Usn for the directory watcher).'
    exit 3
}
if (-not $BenchExe) {
    $BenchExe = Join-Path $ArtifactsPath 'bin\DiskLens.Bench\release_win-x64\DiskLens.Bench.exe'
    if (-not $NoBuild) {
        & $dotnet build (Join-Path $repo 'tools\DiskLens.Bench\DiskLens.Bench.csproj') -c Release --artifacts-path $ArtifactsPath -v q -nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { Write-Host "Bench build failed ($LASTEXITCODE)"; exit 2 }
    }
}
if (-not (Test-Path $BenchExe)) { Write-Host "DiskLens.Bench not found: $BenchExe"; exit 2 }

$watcher = if ($Usn) { 'usn' } else { 'dir' }
$dirArg = if ($Dir.Length -gt 3) { $Dir.TrimEnd('\') } else { $Dir } # PowerShell 5.1 quoting: no trailing backslash
$benchArgs = @('live-check', $dirArg,'--files', $Files, '--big-mb', $BigMb, '--watcher', $watcher, '--timeout', $TimeoutSec, '--limit', $Limit)
if ($Keep) { $benchArgs += '--keep' }
& $BenchExe @benchArgs
exit $LASTEXITCODE
