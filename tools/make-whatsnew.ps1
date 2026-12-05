param(
    [string]$Version = '1.11.5',
    [string]$SourceVersion = '1.11.4'
)

Add-Type -AssemblyName System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root "src/MineLauncher.App/Assets/whatsnew-$SourceVersion.png"
$dst = Join-Path $root "src/MineLauncher.App/Assets/whatsnew-$Version.png"

$bmp = [System.Drawing.Bitmap]::FromFile($src)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
$g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

# Opaque-to-transparent panel over the left half: it hides the old version text and leaves the artwork on the right.
$rect = New-Object System.Drawing.Rectangle 0, 0, 1000, $bmp.Height
$overlayColor = [System.Drawing.Color]::FromArgb(250, 8, 20, 15)
$transparent = [System.Drawing.Color]::FromArgb(0, 8, 20, 15)
$brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    $rect, $overlayColor, $transparent, [System.Drawing.Drawing2D.LinearGradientMode]::Horizontal)
$blend = New-Object System.Drawing.Drawing2D.ColorBlend 3
$blend.Colors = @($overlayColor, $overlayColor, $transparent)
$blend.Positions = @(0.0, 0.72, 1.0)
$brush.InterpolationColors = $blend
$g.FillRectangle($brush, $rect)
$brush.Dispose()

# Soft green glow to keep the "Minecraft at night" atmosphere of the original.
$glowPath = New-Object System.Drawing.Drawing2D.GraphicsPath
$glowPath.AddEllipse(40, 100, 760, 760)
$glow = New-Object System.Drawing.Drawing2D.PathGradientBrush($glowPath)
$glow.CenterColor = [System.Drawing.Color]::FromArgb(46, 54, 205, 116)
$glowPoints = $glowPath.PathPoints
$glowColors = New-Object 'System.Drawing.Color[]' $glowPoints.Length
for ($i = 0; $i -lt $glowColors.Length; $i++) {
    $glowColors[$i] = [System.Drawing.Color]::FromArgb(0, 54, 205, 116)
}
$glow.SurroundColors = $glowColors
$g.FillPath($glow, $glowPath)
$glow.Dispose()
$glowPath.Dispose()

function Draw-SpacedText {
    param(
        [System.Drawing.Graphics]$Graphics,
        [string]$Text,
        [System.Drawing.Font]$Font,
        [System.Drawing.Brush]$Brush,
        [float]$X,
        [float]$Y,
        [float]$Spacing
    )

    $format = [System.Drawing.StringFormat]::GenericTypographic.Clone()
    $format.FormatFlags = $format.FormatFlags -bor [System.Drawing.StringFormatFlags]::MeasureTrailingSpaces
    $cursor = $X
    foreach ($ch in $Text.ToCharArray()) {
        $glyph = [string]$ch
        $Graphics.DrawString($glyph, $Font, $Brush, $cursor, $Y, $format)
        $cursor += $Graphics.MeasureString($glyph, $Font, [System.Drawing.PointF]::new(0, 0), $format).Width + $Spacing
    }
    $format.Dispose()
}

$labelFont = New-Object System.Drawing.Font(
    'Segoe UI', 40, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
$versionFont = New-Object System.Drawing.Font(
    'Arial Black', 150, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
$labelBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 140, 255, 166))
$versionBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 244, 248, 245))

# Built from code points: Windows PowerShell 5.1 reads this BOM-less file as ANSI and would mangle a literal.
$labelText = -join (0x041E, 0x0411, 0x041D, 0x041E, 0x0412, 0x041B, 0x0415, 0x041D, 0x0418, 0x0415 |
    ForEach-Object { [char]$_ })

Draw-SpacedText -Graphics $g -Text $labelText -Font $labelFont -Brush $labelBrush -X 112 -Y 246 -Spacing 5
$g.DrawString($Version, $versionFont, $versionBrush, 104, 326)

# Thin accent line under the version.
$lineBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(150, 60, 180, 120))
$g.FillRectangle($lineBrush, 112, 522, 430, 3)

$labelFont.Dispose()
$versionFont.Dispose()
$labelBrush.Dispose()
$versionBrush.Dispose()
$lineBrush.Dispose()
$g.Dispose()

$bmp.Save($dst, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output $dst