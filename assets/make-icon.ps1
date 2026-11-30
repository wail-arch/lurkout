# Rebuilds lurkout.ico from lurkout-icon.svg.
# Edge draws the vector once at 1024 px with a transparent background; each size Windows uses is
# then scaled down from that with high-quality filtering and stored in one .ico (PNG inside, which
# Windows supports since Vista). Run from anywhere: powershell -File assets\make-icon.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$svg = Join-Path $here 'lurkout-icon.svg'
$ico = Join-Path $here 'lurkout.ico'
$work = Join-Path ([IO.Path]::GetTempPath()) ('lurkout-icon-' + [guid]::NewGuid())
New-Item -ItemType Directory $work | Out-Null

try {
    # 1. Draw the vector at 1024 px.
    $page = Join-Path $work 'render.html'
    $markup = [IO.File]::ReadAllText($svg) -replace '<svg ', '<svg width="1024" height="1024" '
    [IO.File]::WriteAllText($page, "<!doctype html><html><body style=`"margin:0;background:transparent`">$markup</body></html>")
    $edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $edge) { throw 'Microsoft Edge is needed to draw the icon.' }
    $big = Join-Path $work 'big.png'
    $args = @('--headless=new', '--disable-gpu', '--hide-scrollbars', '--default-background-color=00000000', '--window-size=1024,1024', "--user-data-dir=$work\profile", "--screenshot=$big", ([Uri]$page).AbsoluteUri)
    Start-Process $edge -ArgumentList $args -Wait -WindowStyle Hidden
    if (-not (Test-Path $big)) { throw 'Edge did not produce the picture.' }

    # 2. Scale it down to every size Windows asks for.
    $source = [Drawing.Image]::FromFile($big)
    $sizes = 256, 128, 64, 48, 40, 32, 24, 20, 16
    $images = foreach ($s in $sizes) {
        $bmp = New-Object Drawing.Bitmap $s, $s, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [Drawing.Graphics]::FromImage($bmp)
        $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::HighQuality
        $g.CompositingQuality = [Drawing.Drawing2D.CompositingQuality]::HighQuality
        $g.DrawImage($source, 0, 0, $s, $s)
        $g.Dispose()
        $ms = New-Object IO.MemoryStream
        $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        , $ms.ToArray()
    }
    $source.Dispose()

    # 3. Pack them into one .ico: a 6-byte header, a 16-byte entry per size, then the PNGs.
    $out = New-Object IO.MemoryStream
    $w = New-Object IO.BinaryWriter $out
    $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]
        $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256))   # 256 is written as 0
        $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([uint16]1); $w.Write([uint16]32)
        $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($img in $images) { $w.Write($img) }
    [IO.File]::WriteAllBytes($ico, $out.ToArray())
    $w.Dispose()

    # A PNG of the large size too, for anything that wants a picture rather than an .ico.
    [IO.File]::WriteAllBytes((Join-Path $here 'lurkout-256.png'), $images[0])
    "lurkout.ico written: $($sizes.Count) sizes, $([math]::Round((Get-Item $ico).Length / 1KB)) KB"
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
