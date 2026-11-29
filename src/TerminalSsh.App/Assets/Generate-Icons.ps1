$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-RoundedPath([single]$x, [single]$y, [single]$width, [single]$height, [single]$radius) {
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $diameter = 2 * $radius
    $path.AddArc($x, $y, $diameter, $diameter, 180, 90)
    $path.AddArc($x + $width - $diameter, $y, $diameter, $diameter, 270, 90)
    $path.AddArc($x + $width - $diameter, $y + $height - $diameter, $diameter, $diameter, 0, 90)
    $path.AddArc($x, $y + $height - $diameter, $diameter, $diameter, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-Color([string]$hex) { return [System.Drawing.ColorTranslator]::FromHtml($hex) }

$master = [System.Drawing.Bitmap]::new(1024, 1024, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$graphics = [System.Drawing.Graphics]::FromImage($master)
$graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.ScaleTransform(4, 4)
$graphics.Clear([System.Drawing.Color]::Transparent)
$shadow = New-RoundedPath 20 49 216 174 24
$shadowBrush = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::FromArgb(41, 16, 22, 28))
$graphics.FillPath($shadowBrush, $shadow)
$outline = New-RoundedPath 20 36 216 180 24
$graphics.SetClip($outline)
$tab1 = [System.Drawing.SolidBrush]::new((New-Color '#B7C2CB'))
$tab2 = [System.Drawing.SolidBrush]::new((New-Color '#7C8B98'))
$tab3 = [System.Drawing.SolidBrush]::new((New-Color '#4E606E'))
$graphics.FillRectangle($tab1, 20, 36, 78, 44)
$graphics.FillRectangle($tab2, 98, 36, 69, 44)
$graphics.FillRectangle($tab3, 167, 36, 69, 44)
$bodyBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
    [System.Drawing.Point]::new(36, 64), [System.Drawing.Point]::new(214, 216),
    (New-Color '#39434E'), (New-Color '#151B22'))
$bodyBrush.WrapMode = [System.Drawing.Drawing2D.WrapMode]::TileFlipXY
$graphics.FillRectangle($bodyBrush, 20, 68, 216, 148)
$graphics.ResetClip()

$promptBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
    [System.Drawing.Point]::new(64, 105), [System.Drawing.Point]::new(108, 169),
    (New-Color '#FFFFFF'), (New-Color '#D9E3EA'))
$promptBrush.WrapMode = [System.Drawing.Drawing2D.WrapMode]::TileFlipXY
$promptPen = [System.Drawing.Pen]::new($promptBrush, 15)
$promptPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
$promptPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
$promptPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
$graphics.DrawLines($promptPen, [System.Drawing.Point[]]@(
    [System.Drawing.Point]::new(66, 108), [System.Drawing.Point]::new(100, 138), [System.Drawing.Point]::new(66, 168)))
$cursorPen = [System.Drawing.Pen]::new((New-Color '#79DBC5'), 14)
$cursorPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
$cursorPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
$graphics.DrawLine($cursorPen, 127, 171, 185, 171)
$tabPen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(179, 240, 245, 248), 4)
$tabPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
$tabPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
$graphics.DrawLine($tabPen, 39, 51, 79, 51)

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$frames = [System.Collections.Generic.List[byte[]]]::new()
foreach ($size in $sizes) {
    $bitmap = [System.Drawing.Bitmap]::new($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $canvas = [System.Drawing.Graphics]::FromImage($bitmap)
    $canvas.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $canvas.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $canvas.DrawImage($master, 0, 0, $size, $size)
    $stream = [System.IO.MemoryStream]::new()
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $frames.Add($stream.ToArray())
    if ($size -eq 256) { [System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'logo.png'), $stream.ToArray()) }
    $stream.Dispose()
    $canvas.Dispose()
    $bitmap.Dispose()
}

$file = [System.IO.File]::Create((Join-Path $PSScriptRoot 'icon.ico'))
$writer = [System.IO.BinaryWriter]::new($file)
$writer.Write([uint16]0)
$writer.Write([uint16]1)
$writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($index = 0; $index -lt $sizes.Count; $index++) {
    $dimension = if ($sizes[$index] -eq 256) { 0 } else { $sizes[$index] }
    $writer.Write([byte]$dimension)
    $writer.Write([byte]$dimension)
    $writer.Write([byte]0)
    $writer.Write([byte]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([uint32]$frames[$index].Length)
    $writer.Write([uint32]$offset)
    $offset += $frames[$index].Length
}
foreach ($frame in $frames) { $writer.Write($frame) }
$writer.Dispose()
$graphics.Dispose()
$master.Dispose()
foreach ($item in @($shadow, $shadowBrush, $outline, $tab1, $tab2, $tab3, $bodyBrush, $promptBrush, $promptPen, $cursorPen, $tabPen)) { $item.Dispose() }
Write-Output 'Generated logo.png (256 px) and icon.ico (16–256 px).'
