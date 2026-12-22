[CmdletBinding()]
param(
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-RoundedPath {
    param(
        [single]$X,
        [single]$Y,
        [single]$Width,
        [single]$Height,
        [single]$Radius
    )

    $diameter = $Radius * 2.0
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    [void]$path.AddArc($X, $Y, $diameter, $diameter, 180.0, 90.0)
    [void]$path.AddArc(($X + $Width - $diameter), $Y, $diameter, $diameter, 270.0, 90.0)
    [void]$path.AddArc(($X + $Width - $diameter), ($Y + $Height - $diameter), $diameter, $diameter, 0.0, 90.0)
    [void]$path.AddArc($X, ($Y + $Height - $diameter), $diameter, $diameter, 90.0, 90.0)
    $path.CloseFigure()
    return $path
}

function ConvertTo-DibBytes {
    param([System.Drawing.Bitmap]$Image)

    $width = $Image.Width
    $height = $Image.Height
    $maskStride = (($width + 31) -shr 5) * 4
    $mask = [byte[]]::new($maskStride * $height)
    $stream = [System.IO.MemoryStream]::new()
    $writer = [System.IO.BinaryWriter]::new($stream)
    try {
        # The DIB height includes both the color bitmap and the AND mask.
        $writer.Write([uint32]40)
        $writer.Write([int]$width)
        $writer.Write([int]($height * 2))
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]0) # BI_RGB
        $writer.Write([uint32]0) # Image size is optional for BI_RGB.
        $writer.Write([int]0) # Horizontal pixels per meter
        $writer.Write([int]0) # Vertical pixels per meter
        $writer.Write([uint32]0) # Colors used
        $writer.Write([uint32]0) # Important colors

        # Both bitmaps are bottom-up. AND mask rows are DWORD-aligned, high bit first.
        for ($row = 0; $row -lt $height; $row++) {
            for ($x = 0; $x -lt $width; $x++) {
                $pixel = $Image.GetPixel($x, $height - 1 - $row)
                if ($pixel.A -eq 0) {
                    $maskIndex = ($row * $maskStride) + ($x -shr 3)
                    $mask[$maskIndex] = $mask[$maskIndex] -bor (0x80 -shr ($x -band 7))
                    $writer.Write([int]0)
                }
                else {
                    # BinaryWriter writes ARGB integers as little-endian BGRA bytes.
                    $writer.Write($pixel.ToArgb())
                }
            }
        }

        $writer.Write($mask)
        return ,$stream.ToArray()
    }
    finally {
        $writer.Dispose()
    }
}

function ConvertTo-IconImageBytes {
    param(
        [System.Drawing.Bitmap]$Master,
        [int]$Size
    )

    $image = [System.Drawing.Bitmap]::new($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $graphics = [System.Drawing.Graphics]::FromImage($image)
        try {
            $graphics.Clear([System.Drawing.Color]::Transparent)
            $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $graphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $graphics.DrawImage($Master, [System.Drawing.Rectangle]::new(0, 0, $Size, $Size))
        }
        finally {
            $graphics.Dispose()
        }

        if ($Size -le 64) {
            return ,(ConvertTo-DibBytes -Image $image)
        }

        $stream = [System.IO.MemoryStream]::new()
        try {
            $image.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
            return ,$stream.ToArray()
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $image.Dispose()
    }
}

if (-not $PSBoundParameters.ContainsKey('OutputPath')) {
    $OutputPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'AiUsage.ico'
}
$outputFullPath = [System.IO.Path]::GetFullPath($OutputPath)
$outputDirectory = [System.IO.Path]::GetDirectoryName($outputFullPath)
if (-not (Test-Path -LiteralPath $outputDirectory -PathType Container)) {
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
}

# A quota gauge around a spark. Tray sizes get a full-bleed tile, a heavier arc,
# and a dot, because the spark blurs away below 32 pixels.
function New-IconMaster {
    param([bool]$Small)

    $master = [System.Drawing.Bitmap]::new(1024, 1024, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($master)
    try {
        $graphics.Clear([System.Drawing.Color]::Transparent)
        $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $graphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality

        $inset = if ($Small) { 0 } else { 24 }
        $tile = New-RoundedPath $inset $inset (1024 - 2 * $inset) (1024 - 2 * $inset) 230
        $brush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
            [System.Drawing.Point]::new(0, 0), [System.Drawing.Point]::new(1024, 1024),
            [System.Drawing.Color]::FromArgb(255, 43, 47, 69),
            [System.Drawing.Color]::FromArgb(255, 18, 19, 26))
        $graphics.FillPath($brush, $tile)
        $brush.Dispose()
        $tile.Dispose()

        $radius = if ($Small) { 315 } else { 290 }
        $thickness = if ($Small) { 180 } else { 124 }
        $bounds = [System.Drawing.RectangleF]::new(512 - $radius, 512 - $radius, 2 * $radius, 2 * $radius)
        $track = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(255, 69, 75, 102), $thickness)
        $track.StartCap = $track.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $graphics.DrawArc($track, $bounds, 135, 270)
        $track.Dispose()

        # GDI+ has no sweep gradient, so step the color along overlapping short arcs.
        $stops = @(@(255, 157, 128), @(200, 160, 255), @(136, 166, 255))
        $sweep = 190
        for ($angle = 0; $angle -lt $sweep; $angle += 2) {
            $position = $angle / ($sweep - 2) * ($stops.Length - 1)
            $from = [Math]::Min([int][Math]::Floor($position), $stops.Length - 2)
            $mix = $position - $from
            $channels = 0..2 | ForEach-Object {
                [int]($stops[$from][$_] * (1 - $mix) + $stops[$from + 1][$_] * $mix)
            }
            $pen = [System.Drawing.Pen]::new(
                [System.Drawing.Color]::FromArgb(255, $channels[0], $channels[1], $channels[2]), $thickness)
            if ($angle -eq 0) { $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round }
            if ($angle -ge $sweep - 2) { $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round }
            $graphics.DrawArc($pen, $bounds, 135 + $angle, 3)
            $pen.Dispose()
        }

        if ($Small) {
            $graphics.FillEllipse([System.Drawing.Brushes]::White, 422, 422, 180, 180)
        }
        else {
            $spark = [System.Drawing.Drawing2D.GraphicsPath]::new()
            $points = @(@(0, -1), @(1, 0), @(0, 1), @(-1, 0))
            for ($index = 0; $index -lt 4; $index++) {
                $start = $points[$index]
                $end = $points[($index + 1) % 4]
                $spark.AddBezier(
                    [single](512 + 165 * $start[0]), [single](512 + 165 * $start[1]),
                    [single](512 + 30 * $start[0]), [single](512 + 30 * $start[1]),
                    [single](512 + 30 * $end[0]), [single](512 + 30 * $end[1]),
                    [single](512 + 165 * $end[0]), [single](512 + 165 * $end[1]))
            }
            $graphics.FillPath([System.Drawing.Brushes]::White, $spark)
            $spark.Dispose()
        }
    }
    finally {
        $graphics.Dispose()
    }
    return $master
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$images = [System.Collections.ArrayList]::new()
$smallMaster = New-IconMaster -Small $true
$largeMaster = New-IconMaster -Small $false
try {
    foreach ($size in $sizes) {
        $master = if ($size -le 24) { $smallMaster } else { $largeMaster }
        [void]$images.Add((ConvertTo-IconImageBytes -Master $master -Size $size))
    }
}
finally {
    $smallMaster.Dispose()
    $largeMaster.Dispose()
}

$fileStream = [System.IO.FileStream]::new($outputFullPath, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write)
$writer = [System.IO.BinaryWriter]::new($fileStream)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Length)

    $imageOffset = 6 + (16 * $sizes.Length)
    for ($index = 0; $index -lt $sizes.Length; $index++) {
        $size = [int]$sizes[$index]
        $imageBytes = [byte[]]$images[$index]
        $dimensionByte = if ($size -eq 256) { [byte]0 } else { [byte]$size }
        $writer.Write($dimensionByte)
        $writer.Write($dimensionByte)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$imageBytes.Length)
        $writer.Write([uint32]$imageOffset)
        $imageOffset += $imageBytes.Length
    }

    foreach ($imageBytes in $images) {
        $writer.Write([byte[]]$imageBytes)
    }
}
finally {
    $writer.Dispose()
    $fileStream.Dispose()
}

Write-Output "Generated icon $outputFullPath"
