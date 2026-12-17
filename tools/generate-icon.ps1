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

$master = [System.Drawing.Bitmap]::new(1024, 1024, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$graphics = [System.Drawing.Graphics]::FromImage($master)
try {
    $graphics.Clear([System.Drawing.Color]::Transparent)
    $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $graphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality

    $backgroundPath = New-RoundedPath 34 34 956 956 200
    $backgroundBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
        [System.Drawing.RectangleF]::new(34, 34, 956, 956),
        [System.Drawing.Color]::FromArgb(255, 36, 39, 54),
        [System.Drawing.Color]::FromArgb(255, 16, 17, 22),
        135.0
    )
    try {
        $graphics.FillPath($backgroundBrush, $backgroundPath)
    }
    finally {
        $backgroundBrush.Dispose()
        $backgroundPath.Dispose()
    }

    $barX = @(250, 440, 630)
    $barHeights = @(238, 394, 550)
    $barWidth = 132
    $baseline = 748
    for ($index = 0; $index -lt $barX.Length; $index++) {
        $x = [single]$barX[$index]
        $height = [single]$barHeights[$index]
        $y = [single]($baseline - $height)
        $barPath = New-RoundedPath $x $y $barWidth $height 47
        $barBrush = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
            [System.Drawing.RectangleF]::new($x, $y, $barWidth, $height),
            [System.Drawing.Color]::FromArgb(255, 186, 194, 255),
            [System.Drawing.Color]::FromArgb(255, 166, 175, 255),
            90.0
        )
        try {
            $graphics.FillPath($barBrush, $barPath)
        }
        finally {
            $barBrush.Dispose()
            $barPath.Dispose()
        }
    }
}
finally {
    $graphics.Dispose()
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
$images = [System.Collections.ArrayList]::new()
try {
    foreach ($size in $sizes) {
        [void]$images.Add((ConvertTo-IconImageBytes -Master $master -Size $size))
    }
}
finally {
    $master.Dispose()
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
