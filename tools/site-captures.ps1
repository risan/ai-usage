[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$ZigPath
)

$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if ([string]::IsNullOrWhiteSpace($ZigPath)) {
    $ZigPath = Join-Path $projectRoot '.tools\ziglang\zig.exe'
}
$ZigPath = (Resolve-Path -LiteralPath $ZigPath).Path

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path ([IO.Path]::GetTempPath()) (
        'AiUsage-Site-Captures-' + [Guid]::NewGuid().ToString('N'))
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$rootPrefix = $projectRoot.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
if ($OutputDirectory.Equals($projectRoot, [StringComparison]::OrdinalIgnoreCase) -or
    $OutputDirectory.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDirectory must be outside the project tree so captures stay isolated.'
}
if (Test-Path -LiteralPath $OutputDirectory) {
    if (-not (Test-Path -LiteralPath $OutputDirectory -PathType Container) -or
        @(Get-ChildItem -LiteralPath $OutputDirectory -Force).Count -ne 0) {
        throw "OutputDirectory must be a new or empty directory: '$OutputDirectory'."
    }
}
else {
    New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
}

$nativeDirectory = Join-Path $projectRoot 'native'
$harnessSource = Join-Path $PSScriptRoot 'site-captures.c'
$dataSource = Join-Path $nativeDirectory 'data.c'
$drawSources = @(Get-ChildItem -LiteralPath $nativeDirectory -Filter 'draw*.c' -File | Sort-Object Name)
foreach ($source in @($harnessSource, $dataSource)) {
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
        throw "Required capture source is missing: '$source'."
    }
}
if ($drawSources.Count -eq 0) {
    throw "No native/draw*.c sources are available under '$nativeDirectory'."
}

$harnessPath = Join-Path $OutputDirectory 'site-captures.exe'
$iconScript = Join-Path $OutputDirectory 'site-captures.rc'
$iconResource = Join-Path $OutputDirectory 'site-captures.res'
$compilerArguments = @(
    'cc', '-target', 'x86_64-windows-gnu', '-std=c99', '-municode', '-O2', '-g0',
    '-Wno-unused-command-line-argument', '-DUNICODE', '-D_UNICODE',
    '-o', $harnessPath, $harnessSource, $dataSource
)
foreach ($source in $drawSources) {
    $compilerArguments += $source.FullName
}
$compilerArguments += @($iconResource, '-luser32', '-lgdi32', '-lkernel32', '-lmsimg32')

try {
    Set-Content -LiteralPath $iconScript -Value '1 ICON "AiUsage.ico"' -Encoding ASCII
    & $ZigPath rc /x /:no-preprocess /i $projectRoot /fo $iconResource $iconScript
    if ($LASTEXITCODE -ne 0) {
        throw "Icon resource compilation failed with exit code $LASTEXITCODE."
    }
    & $ZigPath @compilerArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Native capture helper compilation failed with exit code $LASTEXITCODE."
    }

    Write-Output "Isolated output directory: $OutputDirectory"
    & $harnessPath $OutputDirectory
    if ($LASTEXITCODE -ne 0) {
        throw "Native renderer failed with exit code $LASTEXITCODE."
    }

    Add-Type -AssemblyName System.Drawing
    $captureNames = @('dashboard-7d', 'widget', 'dashboard-today', 'dashboard-models',
        'dashboard-30d', 'dashboard-30d-models')
    foreach ($name in $captureNames) {
        $bmpPath = Join-Path $OutputDirectory ($name + '.bmp')
        $pngPath = Join-Path $OutputDirectory ($name + '.png')
        if (-not (Test-Path -LiteralPath $bmpPath -PathType Leaf) -or
            (Get-Item -LiteralPath $bmpPath).Length -le 54) {
            throw "Native renderer did not produce a valid BMP: '$bmpPath'."
        }

        $bitmap = $null
        try {
            $bitmap = [System.Drawing.Bitmap]::FromFile($bmpPath)
            $bitmap.SetResolution(192.0, 192.0)
            $width = $bitmap.Width
            $height = $bitmap.Height
            $bitmap.Save($pngPath, [System.Drawing.Imaging.ImageFormat]::Png)
        }
        finally {
            if ($null -ne $bitmap) {
                $bitmap.Dispose()
            }
        }
        Remove-Item -LiteralPath $bmpPath
        Write-Output ("Image: {0} ({1}x{2}, 192 dpi)" -f $pngPath, $width, $height)
    }

    $fixturePath = Join-Path $OutputDirectory 'synthetic.tsv'
    if (-not (Test-Path -LiteralPath $fixturePath -PathType Leaf)) {
        throw 'The native helper did not leave its synthetic TSV for review.'
    }
    Write-Output "Synthetic fixture: $fixturePath"
}
finally {
    foreach ($buildArtifact in @($harnessPath, $iconScript, $iconResource, [IO.Path]::ChangeExtension($harnessPath, '.pdb'))) {
        if (Test-Path -LiteralPath $buildArtifact -PathType Leaf) {
            Remove-Item -LiteralPath $buildArtifact
        }
    }
}
