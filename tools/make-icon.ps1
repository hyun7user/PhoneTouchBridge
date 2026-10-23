# Draws windows\app.ico: a landscape phone with a touch point. Run again after editing.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$output = Join-Path (Split-Path -Parent $PSScriptRoot) 'windows\app.ico'
$sizes = @(16, 24, 32, 48, 64, 128, 256)

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

$images = @()
foreach ($size in $sizes) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = [float]$size

    # Phone body (landscape), dark with a light frame.
    $body = New-RoundedPath ($s * 0.06) ($s * 0.22) ($s * 0.88) ($s * 0.56) ($s * 0.11)
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 30, 34, 44))), $body)
    $framePen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 120, 130, 150)), ([Math]::Max(1.0, $s * 0.035))
    $g.DrawPath($framePen, $body)

    # Touch point: filled dot with a ring.
    $cx = $s * 0.5; $cy = $s * 0.5
    $dot = $s * 0.11
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 0, 229, 255))),
        $cx - $dot, $cy - $dot, $dot * 2, $dot * 2)
    if ($size -ge 24) {
        $ring = $s * 0.2
        $ringPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(200, 0, 229, 255)), ([Math]::Max(1.0, $s * 0.03))
        $g.DrawEllipse($ringPen, $cx - $ring, $cy - $ring, $ring * 2, $ring * 2)
    }
    $g.Dispose()

    $stream = New-Object System.IO.MemoryStream
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
    $images += ,@($size, $stream.ToArray())
}

# ICO container with PNG-compressed entries (supported since Windows Vista).
$file = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter $file
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($image in $images) {
    $dim = if ($image[0] -ge 256) { 0 } else { $image[0] }
    $writer.Write([byte]$dim); $writer.Write([byte]$dim); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$image[1].Length); $writer.Write([uint32]$offset)
    $offset += $image[1].Length
}
foreach ($image in $images) { $writer.Write([byte[]]$image[1]) }
$writer.Flush()
[System.IO.File]::WriteAllBytes($output, $file.ToArray())
Write-Host "Wrote $output ($($file.Length) bytes)"
