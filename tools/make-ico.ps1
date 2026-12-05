# Builds app.ico from App-icon.png: one PNG frame per standard Windows size (Vista+ .ico format).
# Run once after the source artwork changes: powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-ico.ps1
Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$sourcePath = Join-Path $root "App-icon.png"
$targetPath = Join-Path $root "src\MineLauncher.App\app.ico"

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$source = [System.Drawing.Image]::FromFile($sourcePath)
$frames = @()

foreach ($size in $sizes) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $graphics.Clear([System.Drawing.Color]::Transparent)
    $graphics.DrawImage($source, 0, 0, $size, $size)
    $graphics.Dispose()

    $stream = New-Object System.IO.MemoryStream
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $frames += ,@{ Size = $size; Bytes = $stream.ToArray() }
    $stream.Dispose()
    $bitmap.Dispose()
}

$source.Dispose()

$output = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $output
$writer.Write([UInt16]0)             # reserved
$writer.Write([UInt16]1)             # type: icon
$writer.Write([UInt16]$frames.Count) # image count

$offset = 6 + 16 * $frames.Count
foreach ($frame in $frames) {
    $dimension = if ($frame.Size -ge 256) { 0 } else { $frame.Size }
    $writer.Write([Byte]$dimension)  # width (0 means 256)
    $writer.Write([Byte]$dimension)  # height
    $writer.Write([Byte]0)           # palette size
    $writer.Write([Byte]0)           # reserved
    $writer.Write([UInt16]1)         # colour planes
    $writer.Write([UInt16]32)        # bits per pixel
    $writer.Write([UInt32]$frame.Bytes.Length)
    $writer.Write([UInt32]$offset)
    $offset += $frame.Bytes.Length
}

foreach ($frame in $frames) { $writer.Write($frame.Bytes) }
$writer.Flush()

[System.IO.File]::WriteAllBytes($targetPath, $output.ToArray())
$writer.Dispose()
$output.Dispose()

"wrote $targetPath ($($frames.Count) frames)"
