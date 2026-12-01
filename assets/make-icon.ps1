# Rebuilds lurkout.ico (and the tray's lurkout-muted.ico) from lurkout-icon.svg.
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
    function Write-Ico($path, $pngs) {
        $out = New-Object IO.MemoryStream
        $w = New-Object IO.BinaryWriter $out
        $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $s = $sizes[$i]
            $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256))   # 256 is written as 0
            $w.Write([byte]0); $w.Write([byte]0)
            $w.Write([uint16]1); $w.Write([uint16]32)
            $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
            $offset += $pngs[$i].Length
        }
        foreach ($img in $pngs) { $w.Write($img) }
        [IO.File]::WriteAllBytes($path, $out.ToArray())
        $w.Dispose()
    }
    Write-Ico $ico $images

    # 4. The tray's "mic muted" version: the same icon with a red no-entry badge in the corner,
    #    ringed in the icon's background colour so it stays readable at 16 px.
    $muted = for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]
        $bmp = [Drawing.Bitmap]::FromStream((New-Object IO.MemoryStream (, $images[$i])))
        $g = [Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $d = [math]::Round($s * 0.5); $ring = [math]::Max(1, $s / 16)
        $x = $s - $d; $y = $s - $d
        $g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 0x0B, 0x0F, 0x17))), $x - $ring, $y - $ring, $d + 2 * $ring, $d + 2 * $ring)
        $g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 0xF0, 0x55, 0x4E))), $x, $y, $d, $d)
        $pen = New-Object Drawing.Pen ([Drawing.Color]::White), ([math]::Max(1.5, $s * 0.09))
        $pen.StartCap = [Drawing.Drawing2D.LineCap]::Round; $pen.EndCap = [Drawing.Drawing2D.LineCap]::Round
        $g.DrawLine($pen, $x + $d * 0.28, $y + $d * 0.72, $x + $d * 0.72, $y + $d * 0.28)
        $g.Dispose()
        $ms = New-Object IO.MemoryStream
        $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        , $ms.ToArray()
    }
    Write-Ico (Join-Path $here 'lurkout-muted.ico') $muted

    # A PNG of the large size too, for anything that wants a picture rather than an .ico.
    [IO.File]::WriteAllBytes((Join-Path $here 'lurkout-256.png'), $images[0])
    "lurkout.ico written: $($sizes.Count) sizes, $([math]::Round((Get-Item $ico).Length / 1KB)) KB"
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
