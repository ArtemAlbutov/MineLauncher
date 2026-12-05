# Draws the launcher icon: a rounded Material-3 tile with an isometric cube.
# Writes App-icon.png (512) for tools\make-ico.ps1 and the in-app copy under Resources.
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-appicon.ps1
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$appIcon = Join-Path $root "App-icon.png"
$resourceIcon = Join-Path $root "src\MineLauncher.App\Resources\icon-app.png"

function New-RoundedPath([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-CubePolygon([single[]]$points) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddPolygon([System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new($points[0], $points[1]),
        [System.Drawing.PointF]::new($points[2], $points[3]),
        [System.Drawing.PointF]::new($points[4], $points[5]),
        [System.Drawing.PointF]::new($points[6], $points[7])))
    $path.CloseFigure()
    return $path
}

function New-LauncherIcon([int]$size) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $scale = $size / 512.0
    $g.ScaleTransform($scale, $scale)

    $tile = New-RoundedPath 32 32 448 448 116
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush (
        [System.Drawing.PointF]::new(32, 32)),
        ([System.Drawing.PointF]::new(480, 480)),
        ([System.Drawing.Color]::FromArgb(255, 0x8C, 0x74, 0xD6)),
        ([System.Drawing.Color]::FromArgb(255, 0x4F, 0x37, 0x8C))
    $g.FillPath($brush, $tile)
    $brush.Dispose()

    $rim = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(48, 255, 255, 255)), 3
    $g.DrawPath($rim, $tile)
    $rim.Dispose()

    # Cube: light top, mid left, darker right — the same read as the hero art.
    $top = New-CubePolygon @(256, 132, 374, 198, 256, 264, 138, 198)
    $left = New-CubePolygon @(138, 198, 256, 264, 256, 396, 138, 330)
    $right = New-CubePolygon @(256, 264, 374, 198, 374, 330, 256, 396)

    $topBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0xF3, 0xEE, 0xFF))
    $leftBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0xD6, 0xC9, 0xF5))
    $rightBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0xB9, 0xA6, 0xEA))

    $g.FillPath($leftBrush, $left)
    $g.FillPath($rightBrush, $right)
    $g.FillPath($topBrush, $top)

    $edge = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(40, 0x2A, 0x1B, 0x4F)), 2
    $g.DrawPath($edge, $top)
    $g.DrawPath($edge, $left)
    $g.DrawPath($edge, $right)
    $edge.Dispose()

    $topBrush.Dispose()
    $leftBrush.Dispose()
    $rightBrush.Dispose()
    $tile.Dispose()
    $top.Dispose()
    $left.Dispose()
    $right.Dispose()
    $g.Dispose()
    return $bitmap
}

$big = New-LauncherIcon 512
$big.Save($appIcon, [System.Drawing.Imaging.ImageFormat]::Png)
$big.Dispose()

$small = New-LauncherIcon 256
$small.Save($resourceIcon, [System.Drawing.Imaging.ImageFormat]::Png)
$small.Dispose()

"icon: $appIcon"
"icon: $resourceIcon"
