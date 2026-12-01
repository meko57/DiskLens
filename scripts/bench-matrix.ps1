<#
.SYNOPSIS
  DiskLens speed matrix: targets x engines x cache state x repeats, plus the DiskLens app end to end.
  Writes bench-results\matrix-<timestamp>.csv and prints a median/min/max summary.
.DESCRIPTION
  Matrix:
    targets  : -Targets (default 'C:\Program Files', 'C:\Windows\WinSxS', 'D:\', 'C:\'; missing ones are skipped)
    engines  : dir, plus mft when the process is elevated (-Engines to override)
    cache    : warm; plus cold with -Cold
    repeats  : -Repeat (default 5)
  Every measurement is a separate process:
    bench    : DiskLens.Bench scan <target> --engine <e>      (Ms = engine + finalize time inside the process)
    app      : DiskLens.exe --engine <e> --trace-timing f.json --exit-when-done <target>
               (Ms = process start -> scan complete; also first paint, idle, UI stall)
  Warm runs are preceded by one unrecorded warm-up run per target/engine/kind (-NoWarmup to skip).
  Cold runs need a cold file cache: before every cold run the script asks you to run RAMMap
  ("Empty System Working Set" + "Empty Standby List", needs an elevated RAMMap) or to reboot, waits for Enter,
  and records the \PhysicalDisk(_Total)\Disk Read Bytes/sec counter delta (raw cumulative bytes, read via CIM so
  it works on localized Windows). A cold run that read less than -ColdMinMB is flagged ColdVerified=False.
  The app runs with DISKLENS_DATA_DIR pointing at a temporary folder (settings are not touched; with
  --trace-timing the app never registers the Explorer verb).
.EXAMPLE
  .\scripts\bench-matrix.ps1 -Repeat 2
.EXAMPLE
  .\scripts\bench-matrix.ps1 -Targets 'D:\' -Repeat 5 -Cold
.EXAMPLE
  .\scripts\bench-matrix.ps1 -BenchExe D:\Projects\DiskLens\artifacts\int-bench\bin\DiskLens.Bench\release_win-x64\DiskLens.Bench.exe -NoApp
#>
param(
    [string[]]$Targets = @('C:\Program Files', 'C:\Windows\WinSxS', 'D:\', 'C:\'),
    [string[]]$Engines,
    [int]$Repeat = 5,
    [switch]$Cold,
    [string]$AppExe,
    [switch]$NoApp,
    [string]$BenchExe,
    [switch]$NoBuild,
    [string]$ArtifactsPath,
    [string]$OutDir,
    [switch]$NoWarmup,
    [int]$ColdMinMB = 16,
    [int]$AppTimeoutSec = 600
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
$inv = [Globalization.CultureInfo]::InvariantCulture
$repo = Split-Path -Parent $PSScriptRoot
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
if (-not $ArtifactsPath) { $ArtifactsPath = Join-Path $repo 'artifacts\bench' }
if (-not $OutDir) { $OutDir = Join-Path $repo 'bench-results' }
$elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $Engines) { $Engines = if ($elevated) { @('dir', 'mft') } else { @('dir') } }
if (-not $elevated -and ($Engines -contains 'mft')) {
    Write-Warning 'Not elevated: the mft engine is skipped (run from an elevated prompt to include it).'
    $Engines = @($Engines | Where-Object { $_ -ne 'mft' })
}

# ---- tools ------------------------------------------------------------------------------------------
if (-not $BenchExe) {
    $BenchExe = Join-Path $ArtifactsPath 'bin\DiskLens.Bench\release_win-x64\DiskLens.Bench.exe'
    if (-not $NoBuild) {
        Write-Host "Building DiskLens.Bench (Release) -> $ArtifactsPath"
        & $dotnet build (Join-Path $repo 'tools\DiskLens.Bench\DiskLens.Bench.csproj') -c Release --artifacts-path $ArtifactsPath -v q -nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Bench build failed ($LASTEXITCODE)" }
    }
}
if (-not (Test-Path $BenchExe)) { throw "DiskLens.Bench not found: $BenchExe" }
if (-not $NoApp -and -not $AppExe) {
    $default = Join-Path $repo 'artifacts\app-int\publish\DiskLens.exe'
    if (Test-Path $default) { $AppExe = $default }
}
if ($NoApp) { $AppExe = $null }
if ($AppExe -and -not (Test-Path $AppExe)) { throw "DiskLens app not found: $AppExe" }
if (-not $AppExe -and -not $NoApp) { Write-Warning 'DiskLens.exe not found (pass -AppExe): the app end-to-end runs are skipped.' }

$present = @()
foreach ($t in $Targets) {
    if (Test-Path -LiteralPath $t -PathType Container) { $present += $t } else { Write-Warning "Target not found, skipped: $t" }
}
$Targets = $present
if ($Targets.Count -eq 0) { throw 'No target exists.' }

$stamp = (Get-Date).ToString('yyyyMMdd-HHmmss', $inv)
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$csv = Join-Path $OutDir "matrix-$stamp.csv"
$tmp = Join-Path ([IO.Path]::GetTempPath()) "DiskLens.matrix-$stamp"
New-Item -ItemType Directory -Force -Path $tmp | Out-Null
$results = New-Object System.Collections.Generic.List[object]

# ---- helpers ----------------------------------------------------------------------------------------
function Get-DiskReadBytes {
    try { return [uint64](Get-CimInstance Win32_PerfRawData_PerfDisk_PhysicalDisk -Filter "Name='_Total'").DiskReadBytesPersec }
    catch { return [uint64]0 }
}

# Native argument for a path: no trailing backslash unless it is a drive root (PowerShell 5.1 quoting turns
# "C:\Program Files\" into an escaped quote).
function Format-PathArg([string]$p) {
    if ($p.Length -gt 3) { return $p.TrimEnd('\') }
    return $p
}

function Wait-Cold([string]$label) {
    Write-Host ''
    Write-Host "COLD RUN: $label" -ForegroundColor Yellow
    Write-Host '  Empty the file cache now: RAMMap (elevated) -> Empty -> "Empty System Working Set", then "Empty Standby List";'
    Write-Host '  or reboot and start this script again. Close other disk-heavy programs.'
    [void](Read-Host '  Press Enter when the cache is empty')
}

function ConvertTo-Number([string]$s) {
    $v = 0.0
    if ([double]::TryParse($s, [Globalization.NumberStyles]::Float, $inv, [ref]$v)) { return $v }
    if ([double]::TryParse($s, [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::CurrentCulture, [ref]$v)) { return $v }
    return $null
}

function Get-Prop($obj, [string]$name) {
    if ($null -eq $obj) { return $null }
    $p = $obj.PSObject.Properties[$name]
    if ($p) { return $p.Value }
    return $null
}

function New-Row([string]$kind, [string]$target, [string]$engine, [string]$cache, [int]$run) {
    [pscustomobject][ordered]@{
        Timestamp = (Get-Date).ToString('s', $inv); Kind = $kind; Target = $target; Engine = $engine; Cache = $cache; Run = $run
        Ms = $null; EngineMs = $null; FirstPaintMs = $null; IdleMs = $null; MaxUiStallMs = $null
        Nodes = $null; Files = $null; Dirs = $null; SizeBytes = $null; AllocBytes = $null; EntriesPerSec = $null
        PeakWorkingSetMB = $null; PrivateMB = $null; BytesPerNode = $null; ReadMBps = $null
        DiskReadMB = $null; ColdVerified = $null; Elevated = $elevated; EngineUsed = $null; ExitCode = $null; Error = $null
    }
}

# A run only counts when the process exited with 0 (a crash after the JSON line was written must not pass) and
# the requested engine really ran (the app falls back from mft to dir with only an info bar).
function Test-RunResult($row, [string]$engine) {
    if (-not $row.Error -and $row.ExitCode -ne 0) { $row.Error = "exit code $($row.ExitCode)" }
    if (-not $row.Error -and $engine -ne 'auto' -and $row.EngineUsed -and $row.EngineUsed -ne $engine) {
        $row.Error = "engine $($row.EngineUsed) ran instead of $engine"
    }
}

function Invoke-BenchScan([string]$target, [string]$engine, [string]$cache, [int]$run, [bool]$record) {
    $row = New-Row 'bench' $target $engine $cache $run
    $before = Get-DiskReadBytes
    $lines = @(& $BenchExe scan (Format-PathArg $target) --engine $engine)
    $row.ExitCode = $LASTEXITCODE
    $after = Get-DiskReadBytes
    $row.DiskReadMB = [Math]::Round(($after - $before) / 1MB, 1)
    $json = $null
    foreach ($l in $lines) { $s = "$l"; if ($s.StartsWith('{')) { try { $json = $s | ConvertFrom-Json } catch {} } }
    if ($json -eq $null) { $row.Error = (($lines | ForEach-Object { "$_" }) -join ' ').Trim() }
    elseif (Get-Prop $json 'error') { $row.Error = Get-Prop $json 'error' }
    else {
        $row.Ms = Get-Prop $json 'ms'; $row.EngineMs = Get-Prop $json 'ms'; $row.Nodes = Get-Prop $json 'nodes'
        $row.Files = Get-Prop $json 'files'; $row.Dirs = Get-Prop $json 'dirs'; $row.SizeBytes = Get-Prop $json 'size'
        $row.AllocBytes = Get-Prop $json 'alloc'; $row.EntriesPerSec = Get-Prop $json 'entriesPerSec'
        $pws = Get-Prop $json 'peakWorkingSet'; if ($pws) { $row.PeakWorkingSetMB = [Math]::Round($pws / 1MB, 1) }
        $pb = Get-Prop $json 'privateBytes'; if ($pb) { $row.PrivateMB = [Math]::Round($pb / 1MB, 1) }
        $row.BytesPerNode = Get-Prop $json 'bytesPerNode'; $row.ReadMBps = Get-Prop $json 'readMBps'
        $row.EngineUsed = Get-Prop $json 'engine'
        $f = Get-Prop $json 'fault'; if ($f) { $row.Error = $f }
        $ph = Get-Prop $json 'phase'; if (-not $row.Error -and $ph -and $ph -ne 'Complete') { $row.Error = "phase $ph" }
    }
    Test-RunResult $row $engine
    if ($cache -eq 'cold') { $row.ColdVerified = ($row.DiskReadMB -ge $ColdMinMB) }
    if ($record) {
        $results.Add($row)
        Write-Host ("  bench {0,-4} {1,-4} run {2}: {3,8} ms  nodes {4}  read {5} MB {6}" -f $engine, $cache, $run, $row.Ms, $row.Nodes, $row.DiskReadMB, $(if ($row.Error) { '! ' + $row.Error } else { '' }))
    }
}

function Invoke-App([string]$target, [string]$engine, [string]$cache, [int]$run, [bool]$record) {
    $row = New-Row 'app' $target $engine $cache $run
    $trace = Join-Path $tmp ("app-{0}.trace.json" -f [Guid]::NewGuid().ToString('N'))
    $dataDir = Join-Path $tmp 'appdata'
    New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
    $old = $env:DISKLENS_DATA_DIR
    $env:DISKLENS_DATA_DIR = $dataDir
    try {
        $before = Get-DiskReadBytes
        $argList = @('--engine', $engine, '--trace-timing', ('"' + $trace + '"'), '--exit-when-done')
        $t = Format-PathArg $target
        if ($t.EndsWith('\')) { $argList += ('"' + $t + '\"') } else { $argList += ('"' + $t + '"') }
        $p = Start-Process -FilePath $AppExe -ArgumentList $argList -PassThru
        $null = $p.Handle # keeps the handle so ExitCode is available after the exit
        if (-not $p.WaitForExit($AppTimeoutSec * 1000)) {
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            $row.Error = "timeout after $AppTimeoutSec s"
            [void]$p.WaitForExit(10000) # Kill is asynchronous: ExitCode throws until the process is gone
        }
        if ($p.HasExited) { $row.ExitCode = $p.ExitCode }
        $after = Get-DiskReadBytes
        $row.DiskReadMB = [Math]::Round(($after - $before) / 1MB, 1)
    }
    finally { $env:DISKLENS_DATA_DIR = $old }
    if (Test-Path $trace) {
        $j = Get-Content -Raw $trace | ConvertFrom-Json
        Remove-Item $trace -Force
        $row.Ms = Get-Prop $j 'scanCompleteMs'; $row.EngineMs = Get-Prop $j 'scanElapsedMs'
        $row.FirstPaintMs = Get-Prop $j 'firstPaintMs'; $row.IdleMs = Get-Prop $j 'idleMs'
        $row.MaxUiStallMs = Get-Prop $j 'maxUiStallMs'; $row.Nodes = Get-Prop $j 'nodes'
        $ws = Get-Prop $j 'peakWorkingSetBytes'; if (-not $ws) { $ws = Get-Prop $j 'workingSetBytes' } # older builds: working set at idle
        if ($ws) { $row.PeakWorkingSetMB = [Math]::Round($ws / 1MB, 1) }
        $pb = Get-Prop $j 'privateBytes'; if ($pb) { $row.PrivateMB = [Math]::Round($pb / 1MB, 1) }
        $row.EngineUsed = Get-Prop $j 'engine'
        $ph = Get-Prop $j 'phase'; if (-not $row.Error -and $ph -and $ph -ne 'Complete') { $row.Error = "phase $ph" }
        if (-not $row.Error -and $null -eq $row.Ms) { $row.Error = 'scan did not complete' }
    }
    elseif (-not $row.Error) { $row.Error = 'no trace file written' }
    Test-RunResult $row $engine
    if ($cache -eq 'cold') { $row.ColdVerified = ($row.DiskReadMB -ge $ColdMinMB) }
    if ($record) {
        $results.Add($row)
        Write-Host ("  app   {0,-4} {1,-4} run {2}: {3,8} ms  (engine {4} ms, first paint {5} ms)  read {6} MB {7}" -f $engine, $cache, $run, $row.Ms, $row.EngineMs, $row.FirstPaintMs, $row.DiskReadMB, $(if ($row.Error) { '! ' + $row.Error } else { '' }))
    }
}

# ---- matrix -----------------------------------------------------------------------------------------
$caches = @('warm')
if ($Cold) { $caches += 'cold' }
Write-Host ("DiskLens bench matrix {0}: elevated={1}, engines={2}, caches={3}, repeat={4}, app={5}" -f $stamp, $elevated, ($Engines -join ','), ($caches -join ','), $Repeat, $(if ($AppExe) { $AppExe } else { '-' }))
foreach ($target in $Targets) {
    Write-Host ''
    Write-Host "== $target" -ForegroundColor Cyan
    foreach ($engine in $Engines) {
        foreach ($cache in $caches) {
            if ($cache -eq 'warm' -and -not $NoWarmup) { Invoke-BenchScan $target $engine 'warm' 0 $false }
            for ($i = 1; $i -le $Repeat; $i++) {
                if ($cache -eq 'cold') { Wait-Cold "bench $engine $target (run $i/$Repeat)" }
                Invoke-BenchScan $target $engine $cache $i $true
            }
            if ($AppExe) {
                if ($cache -eq 'warm' -and -not $NoWarmup) { Invoke-App $target $engine 'warm' 0 $false }
                for ($i = 1; $i -le $Repeat; $i++) {
                    if ($cache -eq 'cold') { Wait-Cold "app $engine $target (run $i/$Repeat)" }
                    Invoke-App $target $engine $cache $i $true
                }
            }
        }
    }
}

# ---- output -----------------------------------------------------------------------------------------
# Machine-readable CSV: numbers in the invariant culture (not "31,2" on a Turkish system).
$results | ForEach-Object {
    $o = [ordered]@{}
    foreach ($prop in $_.PSObject.Properties) {
        $v = $prop.Value
        if ($v -is [double] -or $v -is [single] -or $v -is [decimal] -or $v -is [int] -or $v -is [long] -or $v -is [uint64]) { $v = $v.ToString($inv) }
        $o[$prop.Name] = $v
    }
    [pscustomobject]$o
} | Export-Csv -NoTypeInformation -Encoding UTF8 -Path $csv
Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue

function Get-Median([double[]]$v) {
    if ($v.Count -eq 0) { return $null }
    $s = @($v | Sort-Object)
    $m = [int][Math]::Floor($s.Count / 2)
    if ($s.Count % 2 -eq 1) { return $s[$m] }
    return ($s[$m - 1] + $s[$m]) / 2
}

# Cold runs that read too little from disk were served from the cache: they stay in the CSV but not in the statistics.
$summary = foreach ($g in ($results | Where-Object { $_.Ms -ne $null -and -not $_.Error -and $_.ColdVerified -ne $false } | Group-Object Kind, Target, Engine, Cache)) {
    $ms = [double[]]@($g.Group | ForEach-Object { [double]$_.Ms })
    $first = $g.Group[0]
    $nodes = $first.Nodes
    $med = Get-Median $ms
    [pscustomobject][ordered]@{
        Kind = $first.Kind; Target = $first.Target; Engine = $first.Engine; Cache = $first.Cache; Runs = $ms.Count
        MedianMs = [Math]::Round($med, 0); MinMs = [Math]::Round(($ms | Measure-Object -Minimum).Minimum, 0)
        MaxMs = [Math]::Round(($ms | Measure-Object -Maximum).Maximum, 0); Nodes = $nodes
        NodesPerSec = $(if ($nodes -and $med -gt 0) { [Math]::Round([double]$nodes / ($med / 1000.0), 0) } else { $null })
        PeakWsMB = ($g.Group | Measure-Object -Property PeakWorkingSetMB -Maximum).Maximum
        DiskReadMB = Get-Median ([double[]]@($g.Group | ForEach-Object { [double]$_.DiskReadMB }))
    }
}
Write-Host ''
Write-Host 'Summary (median/min/max of Ms; bench = in-process scan, app = process start -> scan complete):'
$summary | Sort-Object Target, Kind, Engine, Cache | Format-Table -Property * -AutoSize | Out-String -Width 220 | Write-Host

$failed = @($results | Where-Object { $_.Error })
if ($failed.Count -gt 0) {
    Write-Warning "$($failed.Count) run(s) failed:"
    $failed | Select-Object Kind, Target, Engine, Cache, Run, ExitCode, Error | Format-Table -AutoSize | Out-String -Width 220 | Write-Host
}
$coldBad = @($results | Where-Object { $_.Cache -eq 'cold' -and $_.ColdVerified -eq $false })
if ($coldBad.Count -gt 0) { Write-Warning "$($coldBad.Count) cold run(s) read less than $ColdMinMB MB from disk: the cache was probably not empty. They are left out of the summary." }

Write-Host "CSV: $csv"
if ($failed.Count -gt 0 -or $coldBad.Count -gt 0) { exit 1 }
exit 0
