$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$svgPath = Join-Path $PSScriptRoot 'logo.svg'
if (!(Test-Path -LiteralPath $svgPath)) {
    throw "Missing source icon SVG: $svgPath"
}

$edge = @(
    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe"
) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1

if (-not $edge) {
    throw 'Microsoft Edge (msedge.exe) is required to rasterize Assets\logo.svg.'
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ('micashell-icons-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

try {
    $svgContent = Get-Content -LiteralPath $svgPath -Raw -Encoding utf8
    $htmlPath = Join-Path $tempDir 'render.html'
    $masterPath = Join-Path $tempDir 'master-1024.png'
    $profileDir = Join-Path $tempDir 'edge-profile'

    $html = @"
<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8" />
<style>
  * { margin: 0; padding: 0; box-sizing: border-box; }
  html, body {
    width: 1024px;
    height: 1024px;
    overflow: hidden;
    background: transparent !important;
  }
  svg {
    width: 1024px;
    height: 1024px;
    display: block;
  }
</style>
</head>
<body>
$svgContent
</body>
</html>
"@
    [System.IO.File]::WriteAllText($htmlPath, $html, [System.Text.UTF8Encoding]::new($false))

    $fileUrl = 'file:///' + ($htmlPath -replace '\\', '/')
    $proc = Start-Process -FilePath $edge -ArgumentList @(
        '--headless',
        '--disable-gpu',
        '--no-first-run',
        '--no-default-browser-check',
        '--force-device-scale-factor=1',
        '--default-background-color=00000000',
        '--window-size=1024,1024',
        '--hide-scrollbars',
        "--user-data-dir=`"$profileDir`"",
        "--screenshot=`"$masterPath`"",
        "`"$fileUrl`""
    ) -Wait -PassThru -NoNewWindow

    if ($proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath $masterPath)) {
        throw "Edge headless failed to rasterize logo.svg (ExitCode=$($proc.ExitCode))."
    }

    $master = [System.Drawing.Bitmap]::new($masterPath)
    try {
        if ($master.GetPixel(0, 0).A -ne 0) {
            throw "Expected transparent PNG background from logo.svg, but corner alpha was $($master.GetPixel(0, 0).A)."
        }

        $sizes = @(16, 24, 32, 48, 64, 128, 256)
        $frames = [System.Collections.Generic.List[byte[]]]::new()
        foreach ($size in $sizes) {
            $bitmap = [System.Drawing.Bitmap]::new($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            $canvas = [System.Drawing.Graphics]::FromImage($bitmap)
            try {
                $canvas.Clear([System.Drawing.Color]::Transparent)
                $canvas.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceOver
                $canvas.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
                $canvas.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $canvas.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
                $canvas.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $canvas.DrawImage($master, 0, 0, $size, $size)
                $stream = [System.IO.MemoryStream]::new()
                try {
                    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
                    $bytes = $stream.ToArray()
                    $frames.Add($bytes)
                    if ($size -eq 256) {
                        [System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'logo.png'), $bytes)
                    }
                } finally {
                    $stream.Dispose()
                }
            } finally {
                $canvas.Dispose()
                $bitmap.Dispose()
            }
        }

        $icoPath = Join-Path $PSScriptRoot 'icon.ico'
        $file = [System.IO.File]::Create($icoPath)
        $writer = [System.IO.BinaryWriter]::new($file)
        try {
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
        } finally {
            $writer.Dispose()
            $file.Dispose()
        }
    } finally {
        $master.Dispose()
    }
    Write-Output 'Generated MicaShell transparent logo.png (256 px) and icon.ico (16–256 px) from logo.svg.'
} finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
