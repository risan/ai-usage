<#
.SYNOPSIS
Builds and runs the isolated native dashboard fixture harness.
.DESCRIPTION
The harness links native/data.c and native/draw*.c into a temporary x64 GUI
process. It uses synthetic dashboard data and leaves its report and BMPs in
the printed TEMP directory. It does not launch the app or read user data.
#>
[CmdletBinding()]
param(
    [string]$ZigPath
)

$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if ([string]::IsNullOrWhiteSpace($ZigPath)) {
    $ZigPath = Join-Path $projectRoot '.tools\ziglang\zig.exe'
}

$nativeDirectory = Join-Path $projectRoot 'native'
$zigCompiler = (Resolve-Path -LiteralPath $ZigPath).Path
$dataSource = Join-Path $nativeDirectory 'data.c'
$harnessSource = Join-Path $PSScriptRoot 'native-check.c'
$drawSources = @(Get-ChildItem -LiteralPath $nativeDirectory -Filter 'draw*.c' -File | Sort-Object Name)
if (-not (Test-Path -LiteralPath $dataSource -PathType Leaf)) {
    throw "Native data reader is missing: '$dataSource'."
}
if ($drawSources.Count -eq 0) {
    throw "No native/draw*.c files are available yet. Run this script after the native drawing sources are present."
}

$temporaryDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ('AiUsage-Native-Check-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temporaryDirectory | Out-Null
$manifestResource = Join-Path $temporaryDirectory 'native-check.rc'
$resourceObject = Join-Path $temporaryDirectory 'native-check.res'
$harnessPath = Join-Path $temporaryDirectory 'native-check.exe'
$reportPath = Join-Path $temporaryDirectory 'native-check.txt'

try {
    Set-Content -LiteralPath $manifestResource -Value @('1 ICON "AiUsage.ico"', '1 24 "app.manifest"') -Encoding ASCII
    Push-Location -LiteralPath $temporaryDirectory
    try {
        $resourceArguments = @(
            'rc', '/x', '/:no-preprocess', '/i', $projectRoot,
            '/fo', $resourceObject, $manifestResource
        )
        & $zigCompiler @resourceArguments
        if ($LASTEXITCODE -ne 0) {
            throw "Zig manifest resource compilation failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }

    $compilerArguments = @(
        'cc', '-target', 'x86_64-windows-gnu', '-std=c99', '-municode', '-mwindows', '-Os',
        '-Wno-unused-command-line-argument', '-Wl,--subsystem,windows',
        '-DUNICODE', '-D_UNICODE',
        '-o', $harnessPath, $harnessSource, $dataSource
    )
    foreach ($source in $drawSources) {
        $compilerArguments += $source.FullName
    }
    $compilerArguments += @(
        $resourceObject,
        '-luser32', '-lgdi32', '-lcomctl32', '-lshell32', '-ladvapi32',
        '-lmsimg32', '-ldwmapi', '-lpsapi', '-lkernel32'
    )
    & $zigCompiler @compilerArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Native fixture compilation failed with exit code $LASTEXITCODE."
    }

    Write-Output "Temporary fixture directory: $temporaryDirectory"
    $harnessProcess = Start-Process -FilePath $harnessPath `
        -ArgumentList ('"' + $temporaryDirectory + '"') -Wait -PassThru
    $harnessExitCode = $harnessProcess.ExitCode
    if (Test-Path -LiteralPath $reportPath -PathType Leaf) {
        Get-Content -LiteralPath $reportPath
    }
    if ($harnessExitCode -ne 0) {
        throw "Native fixture harness failed with exit code $harnessExitCode. Artifacts were kept in '$temporaryDirectory'."
    }

    foreach ($imageName in @('dashboard-full.bmp', 'dashboard-compact.bmp')) {
        $imagePath = Join-Path $temporaryDirectory $imageName
        if (-not (Test-Path -LiteralPath $imagePath -PathType Leaf) -or
            (Get-Item -LiteralPath $imagePath).Length -le 54) {
            throw "Expected dashboard image was not produced: '$imagePath'."
        }
        Write-Output "Image: $imagePath"
    }
    Write-Output "Report: $reportPath"
}
catch {
    Write-Output "Temporary fixture directory: $temporaryDirectory"
    throw
}
