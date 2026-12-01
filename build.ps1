<#
.SYNOPSIS
  DiskLens build helper. Always uses the x64 .NET host (the PATH 'dotnet' may be an SDK-less x86 host).
.EXAMPLE
  .\build.ps1 build
  .\build.ps1 test
  .\build.ps1 test -Admin            # also runs tests tagged [Trait("Requires","Admin")] (needs elevation)
  .\build.ps1 test -Project tests\DiskLens.Dir.Tests
  .\build.ps1 publish                # framework-dependent, ReadyToRun, to .\publish
  .\build.ps1 installer              # self-contained per-user installer -> dist\DiskLensSetup.exe (+ .sha256), smoke-tested
  .\build.ps1 installer -Quality 7   # faster pack, larger setup (Brotli quality 0-11, default 10)
  The setup is NativeAOT: 'installer' needs the MSVC linker (Visual Studio or Build Tools, "Desktop development with C++").
#>
param(
    [ValidateSet('build', 'test', 'publish', 'clean', 'run', 'installer')]
    [string]$Task = 'build',
    [string]$Configuration = 'Release',
    [string]$Project = 'DiskLens.slnx',
    [switch]$Admin,
    [string]$ArtifactsPath,
    [string]$Filter,
    # installer: Brotli settings and the runtime packs (default: the newest 10.0.x whose packs are ALL in the NuGet cache).
    [ValidateRange(0, 11)][int]$Quality = 10,
    [ValidateRange(10, 24)][int]$Window = 24,
    [string]$RuntimeVersion,
    [string]$SetupRuntimeVersion
)
$ErrorActionPreference = 'Stop'
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { throw "x64 .NET SDK not found at $dotnet" }
Set-Location $PSScriptRoot
$common = @('-c', $Configuration, '-nologo')
if ($ArtifactsPath) { $common += @('--artifacts-path', $ArtifactsPath) }

switch ($Task) {
    'build' { & $dotnet build $Project @common; break }
    'test' {
        $f = $Filter
        if (-not $Admin) { $f = if ($f) { "($f)&Requires!=Admin" } else { 'Requires!=Admin' } }
        elseif (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw '-Admin tests require an elevated PowerShell.'
        }
        # Timing-sensitive tests (Category=Perf) run afterwards on their own, never in parallel with other assemblies.
        # Category=Installer needs dist\DiskLensSetup.exe and runs in '.\build.ps1 installer'.
        $main = if ($f) { "($f)&Category!=Perf&Category!=Installer" } else { 'Category!=Perf&Category!=Installer' }
        & $dotnet test $Project @common --filter $main
        $code = $LASTEXITCODE
        $perf = if ($f) { "($f)&Category=Perf" } else { 'Category=Perf' }
        & $dotnet test $Project @common --no-build --filter $perf -- RunConfiguration.MaxCpuCount=1
        if ($LASTEXITCODE -ne 0) { $code = $LASTEXITCODE }
        exit $code
    }
    'publish' {
        & $dotnet publish src\DiskLens.App\DiskLens.App.csproj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o publish
        break
    }
    'run' { & $dotnet run --project src\DiskLens.App\DiskLens.App.csproj -c $Configuration; break }
    'installer' {
        $total = [Diagnostics.Stopwatch]::StartNew()
        $inst = Join-Path $PSScriptRoot 'artifacts\installer'
        $build = Join-Path $inst 'build'          # separate bin/obj: the self-contained restore never touches the normal build
        $appOut = Join-Path $inst 'app'
        $setupOut = Join-Path $inst 'setup'
        $packOut = Join-Path $inst 'pack'
        $dist = Join-Path $PSScriptRoot 'dist'
        $out = Join-Path $dist 'DiskLensSetup.exe'
        foreach ($d in $appOut, $setupOut, $packOut) { if (Test-Path $d) { Remove-Item $d -Recurse -Force } }

        # Versions: the newest 10.0.x for which EVERY pack a publish restores is in the NuGet cache, so the build also
        # works offline. Transitive framework downloads (Microsoft.AspNetCore.App.Runtime, never used) are switched off.
        $cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
        function Get-CachedVersions([string[]]$Packs) {
            $common = $null
            foreach ($p in $Packs) {
                $v = @(Get-ChildItem (Join-Path $cache $p) -Directory -ErrorAction SilentlyContinue | Where-Object Name -Match '^10\.0\.\d+$' | ForEach-Object Name)
                $common = if ($null -eq $common) { $v } else { @($common | Where-Object { $v -contains $_ }) }
            }
            @($common | Sort-Object { [version]$_ })
        }
        function Get-AssetVersions([string]$Assets, [string[]]$Ids) {
            if (-not (Test-Path $Assets)) { return '?' }
            $names = (Get-Content $Assets -Raw | ConvertFrom-Json).libraries.PSObject.Properties.Name
            ($Ids | ForEach-Object { $id = $_; $m = @($names | Where-Object { $_ -like "$id/*" }); if ($m) { $m -join '+' } else { "$id (none)" } }) -join ', '
        }
        $noTransitive = '-p:DisableTransitiveFrameworkReferenceDownloads=true'
        # App: self-contained ReadyToRun = runtime packs + crossgen.
        $appPacks = 'microsoft.netcore.app.runtime.win-x64', 'microsoft.windowsdesktop.app.runtime.win-x64', 'microsoft.netcore.app.crossgen2.win-x64'
        if (-not $RuntimeVersion) { $RuntimeVersion = Get-CachedVersions $appPacks | Select-Object -Last 1 }
        # Setup: NativeAOT = ILCompiler + its win-x64 runtime pack + ILLink (independent of the app's version).
        $setupPacks = 'microsoft.dotnet.ilcompiler', 'runtime.win-x64.microsoft.dotnet.ilcompiler', 'microsoft.net.illink.tasks'
        $setupNote = ''
        if (-not $SetupRuntimeVersion) { $SetupRuntimeVersion = Get-CachedVersions $setupPacks | Select-Object -Last 1 }
        if (-not $SetupRuntimeVersion) { $SetupRuntimeVersion = $RuntimeVersion; $setupNote = ' - not in the NuGet cache, restored from nuget.org' }
        $rfv = @(); if ($RuntimeVersion) { $rfv = @("-p:RuntimeFrameworkVersion=$RuntimeVersion") }
        $srfv = @(); if ($SetupRuntimeVersion) { $srfv = @("-p:RuntimeFrameworkVersion=$SetupRuntimeVersion") }

        Write-Host "== [1/4] DiskLens.App, self-contained R2R (runtime packs: $(if ($RuntimeVersion) { $RuntimeVersion } else { 'SDK default' }))" -ForegroundColor Cyan
        & $dotnet publish src\DiskLens.App\DiskLens.App.csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true @rfv $noTransitive --artifacts-path $build -o $appOut -nologo
        if ($LASTEXITCODE -ne 0) { throw 'App publish failed.' }
        $rc = Get-Content (Join-Path $appOut 'DiskLens.runtimeconfig.json') -Raw | ConvertFrom-Json
        $frameworks = ($rc.runtimeOptions.includedFrameworks | ForEach-Object { "$($_.name) $($_.version)" }) -join ', '
        Write-Host "   included frameworks: $frameworks"

        Write-Host "== [2/4] DiskLens.Setup, NativeAOT single native file (ILCompiler/ILLink $SetupRuntimeVersion$setupNote)" -ForegroundColor Cyan
        # The ILCompiler finds link.exe through vswhere; the vcvarsall of VS 2026 calls vswhere without a path.
        $vsInstaller = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
        if ((Test-Path (Join-Path $vsInstaller 'vswhere.exe')) -and ($env:PATH -notlike "*$vsInstaller*")) { $env:PATH = "$vsInstaller;$env:PATH" }
        & $dotnet publish src\DiskLens.Setup\DiskLens.Setup.csproj -c Release -r win-x64 @srfv $noTransitive -p:IlcGenerateMapFile=true --artifacts-path $build -o $setupOut -nologo
        if ($LASTEXITCODE -ne 0) { throw 'Setup publish failed (NativeAOT needs the MSVC tools: Visual Studio / Build Tools with "Desktop development with C++").' }
        $stub = Join-Path $setupOut 'DiskLensSetup.exe'
        $extra = Get-ChildItem $setupOut -File | Where-Object Name -NE 'DiskLensSetup.exe'
        if ($extra) { throw "Setup publish is not a single file: $($extra.Name -join ', ')" }
        # DLL-planting guard: a P/Invoke the runtime binds lazily is looked up in the exe folder first unless its search
        # flags say System32 (2048). Only comctl32 (side-by-side v6, our own System32-only import) may be lazy.
        $map = Join-Path $build 'obj\DiskLens.Setup\release_win-x64\native\DiskLensSetup.map.xml'
        if (-not (Test-Path $map)) { throw "ILCompiler map not found: $map" }
        $lazy = @(Select-String -Path $map -Pattern 'PInvokeModuleFixup Name="__nativemodule_DiskLensSetup__Module__([^"]+)"' | ForEach-Object { $_.Matches[0].Groups[1].Value })
        $bad = @($lazy | Where-Object { $_ -ne 'comctl32_dll_2048' })
        if ($bad) { throw "Lazily bound P/Invoke modules that may be searched in the exe folder (add them to DirectPInvoke): $($bad -join ', ')" }
        Write-Host "   lazily bound P/Invoke modules: $(if ($lazy) { $lazy -join ', ' } else { 'none' }) (all others are static imports)"
        $setupAssets = Get-AssetVersions (Join-Path $build 'obj\DiskLens.Setup\project.assets.json') 'Microsoft.DotNet.ILCompiler', 'runtime.win-x64.Microsoft.DotNet.ILCompiler', 'Microsoft.NET.ILLink.Tasks'
        $coreAssets = Get-AssetVersions (Join-Path $build 'obj\DiskLens.Setup.Core\project.assets.json') 'Microsoft.NET.ILLink.Tasks'
        Write-Host "   restored: $setupAssets; Setup.Core analyzers: $coreAssets"

        Write-Host "== [3/4] DiskLens.Pack (Brotli q$Quality w$Window)" -ForegroundColor Cyan
        & $dotnet publish tools\DiskLens.Pack\DiskLens.Pack.csproj -c Release --artifacts-path $build -o $packOut -nologo
        if ($LASTEXITCODE -ne 0) { throw 'Pack publish failed.' }
        New-Item -ItemType Directory -Force $dist | Out-Null
        & (Join-Path $packOut 'DiskLens.Pack.exe') --app $appOut --setup $stub --out $out --quality $Quality --window $Window
        if ($LASTEXITCODE -ne 0) { throw 'Packing failed.' }

        Write-Host '== [4/4] Smoke test (silent install -> DiskLens.exe --echo-args / --probe-ui -> uninstall, in a %TEMP% test root)' -ForegroundColor Cyan
        $root = Join-Path ([IO.Path]::GetTempPath()) ('DiskLensSmoke-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        try {
            $dir = Join-Path $root 'Programs\DiskLens'
            $sw = [Diagnostics.Stopwatch]::StartNew()
            & $out --silent --test-root $root | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Silent install failed with exit code $LASTEXITCODE (log: $root\setup.log)" }
            Write-Host ("   install: exit 0 in {0:N1} s" -f $sw.Elapsed.TotalSeconds)
            foreach ($f in 'DiskLens.exe', 'Uninstall.exe', 'install-manifest.json') {
                if (-not (Test-Path (Join-Path $dir $f))) { throw "Missing $f in $dir" }
            }
            foreach ($f in 'StartMenu\DiskLens.lnk', 'Desktop\DiskLens.lnk', 'registry.json') {
                if (-not (Test-Path (Join-Path $root $f))) { throw "Missing $f in the test root" }
            }
            $installed = Get-ChildItem $dir -File -Recurse
            Write-Host ("   installed: {0} files, {1:N1} MB" -f $installed.Count, (($installed | Measure-Object Length -Sum).Sum / 1MB))
            $echo = Join-Path $root 'echo.txt'
            & (Join-Path $dir 'DiskLens.exe') --echo-args $echo 'C:\' | Out-Null
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path $echo)) { throw "Installed DiskLens.exe --echo-args failed (exit $LASTEXITCODE)" }
            Write-Host "   installed DiskLens.exe --echo-args: $((Get-Content $echo) -join ' | ')"
            Remove-Item $echo
            # --echo-args returns before any WinForms code: --probe-ui proves the self-contained WindowsDesktop runtime.
            $probe = Join-Path $root 'probe.txt'
            & (Join-Path $dir 'DiskLens.exe') --probe-ui $probe | Out-Null
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path $probe) -or ((Get-Content $probe) -notcontains 'ui=ok')) { throw "Installed DiskLens.exe --probe-ui failed (exit $LASTEXITCODE)" }
            Write-Host "   installed DiskLens.exe --probe-ui: $((Get-Content $probe) -join ' | ')"
            Remove-Item $probe
            $sw.Restart()
            # Uninstall.exe returns when the work is done (it waits for its relocated copy).
            & (Join-Path $dir 'Uninstall.exe') --silent --test-root $root | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Uninstall.exe failed with exit code $LASTEXITCODE" }
            if (Test-Path $dir) { throw "Install folder still present after Uninstall.exe returned: $dir" }
            Write-Host ("   uninstall: exit 0 in {0:N1} s" -f $sw.Elapsed.TotalSeconds)
            $tempDir = Join-Path $root 'Temp'
            while ($sw.Elapsed.TotalSeconds -lt 60 -and (Test-Path $tempDir) -and (Get-ChildItem $tempDir)) { Start-Sleep -Milliseconds 250 }
            if ((Test-Path $tempDir) -and (Get-ChildItem $tempDir)) { throw "Relocated uninstaller copy not cleaned up in $tempDir" }
            Write-Host ("   relocated uninstaller copy removed after {0:N1} s" -f $sw.Elapsed.TotalSeconds)
            $left = @(Get-ChildItem $root -File -Recurse -Name)
            $unexpected = $left | Where-Object { $_ -notin 'setup.log', 'setup.1.log', 'registry.json' }
            if ($unexpected) { throw "Unexpected leftovers in the test root: $($unexpected -join ', ')" }
            $keys = (Get-Content (Join-Path $root 'registry.json') -Raw | ConvertFrom-Json).keys.PSObject.Properties.Name
            if ($keys) { throw "Fake registry still has keys: $($keys -join ', ')" }
            Write-Host "   leftovers: $($left -join ', ') (fake registry empty)"
            Write-Host '   setup.log (last lines):'
            Get-Content (Join-Path $root 'setup.log') -Tail 6 | ForEach-Object { Write-Host "     $_" }
        }
        finally {
            if (Test-Path $root) { Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue }
        }

        Write-Host '== End-to-end tests (Category=Installer: silent and interactive runs, DLL planting, test-root confinement)' -ForegroundColor Cyan
        & $dotnet test tests\DiskLens.Setup.Tests\DiskLens.Setup.Tests.csproj -c $Configuration -nologo --filter 'Category=Installer'
        if ($LASTEXITCODE -ne 0) { throw 'Installer end-to-end tests failed.' }

        $app = Get-ChildItem $appOut -File -Recurse
        $hash = (Get-Content "$out.sha256" -Raw).Split(' ')[0]
        Write-Host ''
        Write-Host ("Installer : {0}  {1:N0} bytes ({2:N1} MB)" -f $out, (Get-Item $out).Length, ((Get-Item $out).Length / 1MB)) -ForegroundColor Green
        Write-Host ("Setup stub: {0:N0} bytes ({1:N1} MB) = Uninstall.exe, NativeAOT ({2})" -f (Get-Item $stub).Length, ((Get-Item $stub).Length / 1MB), $setupAssets)
        Write-Host ("App       : {0} files, {1:N1} MB installed ({2})" -f $app.Count, (($app | Measure-Object Length -Sum).Sum / 1MB), $frameworks)
        Write-Host "SHA-256   : $hash"
        Write-Host ("Total time: {0:N0} s" -f $total.Elapsed.TotalSeconds)
        exit 0
    }
    'clean' {
        Get-ChildItem -Path src, tests, tools -Include bin, obj -Recurse -Directory | Remove-Item -Recurse -Force
        if (Test-Path artifacts) { Remove-Item artifacts -Recurse -Force }
        break
    }
}
exit $LASTEXITCODE
