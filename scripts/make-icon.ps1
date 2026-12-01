<#
.SYNOPSIS
  Renders assets\logo\*.svg with headless Microsoft Edge and builds assets\logo\DiskLens.ico (PNG entries) and
  assets\logo\disklens-256.png. Only needed when the logo changes; the generated files are committed.
  Sizes up to 40 px use the simplified disklens-small.svg, larger sizes the master disklens.svg.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$logo = Join-Path $root 'assets\logo'
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw 'Microsoft Edge not found.' }

$work = Join-Path $env:TEMP ('DiskLensIcon-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
    $pngs = @()
    foreach ($s in $sizes) {
        $svgName = if ($s -le 40) { 'disklens-small.svg' } else { 'disklens.svg' }
        $svg = [IO.File]::ReadAllText((Join-Path $logo $svgName))
        $svg = $svg -replace '<svg ([^>]*?)width="\d+" height="\d+"', "<svg `$1width=`"$s`" height=`"$s`""
        $html = "<!doctype html><html><head><style>html,body{margin:0;padding:0;background:transparent;overflow:hidden}svg{display:block}</style></head><body>$svg</body></html>"
        $htmlPath = Join-Path $work "icon-$s.html"
        [IO.File]::WriteAllText($htmlPath, $html)
        $png = Join-Path $work "icon-$s.png"
        $profile = Join-Path $work 'profile'
        # Start-Process (no pipes): Edge's helper processes would keep a redirected pipe open.
        $edgeArgs = @('--headless=new', '--disable-gpu', '--hide-scrollbars', '--no-first-run', "--user-data-dir=`"$profile`"",
            '--default-background-color=00000000', '--force-device-scale-factor=1', "--window-size=$s,$s",
            "--screenshot=`"$png`"", ([Uri]$htmlPath).AbsoluteUri)
        # Headless Edge sometimes never exits after writing the screenshot: wait for the file, not for the process,
        # then end every Edge process of this private profile (retry once if nothing was written).
        for ($attempt = 1; $attempt -le 2 -and -not (Test-Path $png); $attempt++) {
            Start-Process -FilePath $edge -ArgumentList $edgeArgs -WindowStyle Hidden
            for ($i = 0; $i -lt 300 -and -not (Test-Path $png); $i++) { Start-Sleep -Milliseconds 100 }
            Start-Sleep -Milliseconds 300
            Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" |
                Where-Object { $_.CommandLine -and $_.CommandLine.Contains($work) } |
                ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
        }
        if (-not (Test-Path $png)) { throw "Edge did not render $s px." }
        $pngs += , @($s, [IO.File]::ReadAllBytes($png))
    }

    # ICO with PNG-compressed entries (supported by Windows Vista and later for every size).
    $ms = New-Object IO.MemoryStream
    $w = New-Object IO.BinaryWriter($ms)
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count)
    $offset = 6 + 16 * $pngs.Count
    foreach ($p in $pngs) {
        $s = $p[0]; $bytes = $p[1]
        $dim = if ($s -ge 256) { 0 } else { $s }
        $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$bytes.Length); $w.Write([uint32]$offset)
        $offset += $bytes.Length
    }
    foreach ($p in $pngs) { $w.Write([byte[]]$p[1]) }
    $w.Flush()
    [IO.File]::WriteAllBytes((Join-Path $logo 'DiskLens.ico'), $ms.ToArray())
    Copy-Item (Join-Path $work 'icon-256.png') (Join-Path $logo 'disklens-256.png') -Force
    foreach ($s in 16, 32, 48) { Copy-Item (Join-Path $work "icon-$s.png") (Join-Path $work "keep-$s.png") }
    Write-Host "DiskLens.ico: $($pngs.Count) sizes, $((Get-Item (Join-Path $logo 'DiskLens.ico')).Length) bytes"
}
finally {
    Start-Sleep -Milliseconds 300
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
