# Generates src/FanCenter.App/Assets/fancenter.ico (16/24/32/48/64/128/256 px, PNG-compressed entries).
# Usage: powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
param([string]$Output = (Join-Path $PSScriptRoot '..\src\FanCenter.App\Assets\fancenter.ico'))

Add-Type -AssemblyName System.Drawing

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = [single]$size

    # Background: rounded dark square
    $r = $s * 0.22
    $bg = New-Object System.Drawing.Drawing2D.GraphicsPath
    $bg.AddArc(0, 0, $r, $r, 180, 90)
    $bg.AddArc($s - $r - 1, 0, $r, $r, 270, 90)
    $bg.AddArc($s - $r - 1, $s - $r - 1, $r, $r, 0, 90)
    $bg.AddArc(0, $s - $r - 1, $r, $r, 90, 90)
    $bg.CloseFigure()
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(0, 0)), (New-Object System.Drawing.PointF($s, $s)),
        [System.Drawing.Color]::FromArgb(255, 14, 28, 48), [System.Drawing.Color]::FromArgb(255, 5, 8, 15))
    $g.FillPath($bgBrush, $bg)

    $cx = $s / 2; $cy = $s / 2
    $cyan = [System.Drawing.Color]::FromArgb(255, 0, 229, 255)
    $teal = [System.Drawing.Color]::FromArgb(255, 0, 255, 198)

    # Gauge ring (gap at the bottom) with a soft glow
    $ringR = $s * 0.38
    $ringW = [Math]::Max(1.2, $s * 0.075)
    $rect = New-Object System.Drawing.RectangleF(($cx - $ringR), ($cy - $ringR), ($ringR * 2), ($ringR * 2))
    if ($size -ge 32) {
        $glow = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(70, 0, 229, 255), ($ringW * 2.4))
        $g.DrawArc($glow, $rect, 135, 270)
    }
    $ringPen = New-Object System.Drawing.Pen($cyan, $ringW)
    $ringPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $ringPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawArc($ringPen, $rect, 135, 270)

    # Three-blade fan
    $bladeBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(($cx - $s * 0.25), ($cy - $s * 0.25))),
        (New-Object System.Drawing.PointF(($cx + $s * 0.25), ($cy + $s * 0.25))), $teal, $cyan)
    $L = $s * 0.24
    for ($i = 0; $i -lt 3; $i++) {
        $blade = New-Object System.Drawing.Drawing2D.GraphicsPath
        $blade.AddBezier(
            (New-Object System.Drawing.PointF(0, 0)),
            (New-Object System.Drawing.PointF(($L * 0.15), (-$L * 0.75))),
            (New-Object System.Drawing.PointF(($L * 0.95), (-$L * 0.85))),
            (New-Object System.Drawing.PointF(($L * 1.0), (-$L * 0.2))))
        $blade.AddBezier(
            (New-Object System.Drawing.PointF(($L * 1.0), (-$L * 0.2))),
            (New-Object System.Drawing.PointF(($L * 0.7), (-$L * 0.1))),
            (New-Object System.Drawing.PointF(($L * 0.35), (-$L * 0.05))),
            (New-Object System.Drawing.PointF(0, 0)))
        $m = New-Object System.Drawing.Drawing2D.Matrix
        $m.Translate($cx, $cy)
        $m.Rotate(120 * $i - 20)
        $blade.Transform($m)
        $g.FillPath($bladeBrush, $blade)
    }

    # Hub
    $hubR = [Math]::Max(1.0, $s * 0.07)
    $g.FillEllipse((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 5, 8, 15))), ($cx - $hubR * 1.5), ($cy - $hubR * 1.5), ($hubR * 3), ($hubR * 3))
    $g.FillEllipse((New-Object System.Drawing.SolidBrush($cyan)), ($cx - $hubR), ($cy - $hubR), ($hubR * 2), ($hubR * 2))

    $g.Dispose()
    return $bmp
}

# Small frames as classic 32-bit DIB (widest compatibility, e.g. System.Drawing.Icon / tray), large ones as PNG.
function ConvertTo-DibFrame([System.Drawing.Bitmap]$bmp) {
    $w = $bmp.Width; $h = $bmp.Height
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms)
    $bw.Write([UInt32]40); $bw.Write([Int32]$w); $bw.Write([Int32]($h * 2))
    $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]0)
    $maskStride = [int]([Math]::Ceiling($w / 32.0) * 4)
    $bw.Write([UInt32]($w * $h * 4 + $maskStride * $h))
    $bw.Write([Int32]0); $bw.Write([Int32]0); $bw.Write([UInt32]0); $bw.Write([UInt32]0)
    for ($y = $h - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $w; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $bw.Write([byte]$c.B); $bw.Write([byte]$c.G); $bw.Write([byte]$c.R); $bw.Write([byte]$c.A)
        }
    }
    $bw.Write((New-Object byte[] ($maskStride * $h)))
    $bw.Flush()
    return , $ms.ToArray()
}

$sizes = 16, 24, 32, 48, 64, 128, 256
$images = foreach ($size in $sizes) {
    $bmp = New-IconBitmap $size
    if ($size -lt 128) {
        , (ConvertTo-DibFrame $bmp)
    } else {
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        , $ms.ToArray()
    }
    $bmp.Dispose()
}

$dir = Split-Path -Parent $Output
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
$fs = [System.IO.File]::Create($Output)
$w = New-Object System.IO.BinaryWriter($fs)
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$images[$i].Length); $w.Write([UInt32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Close()
Write-Output "Wrote $Output"
