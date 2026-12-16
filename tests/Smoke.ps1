<#
.SYNOPSIS
Builds and runs the isolated AiUsage WinForms smoke harness.
.DESCRIPTION
The synthetic UI pass uses temporary preferences and sample usage data. -Diagnose additionally launches the worker with --diagnose against configured sources and writes its diagnostics report to the app's local application data directory.
#>
[CmdletBinding()]
param(
    [string]$ExecutablePath,
    [string]$OutputPath,
    [ValidateRange(1, 60)]
    [int]$IdleSeconds = 2,
    [switch]$Diagnose,
    [ValidateRange(1, 600)]
    [int]$DiagnoseTimeoutSeconds = 60
)

$ErrorActionPreference = 'Stop'

$projectRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if ([string]::IsNullOrWhiteSpace($ExecutablePath)) {
    $ExecutablePath = Join-Path $projectRoot '.build\AiUsage.Worker.exe'
}
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path ([System.IO.Path]::GetTempPath()) 'AiUsage-Smoke'
}

$compilerPath = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$manifestPath = Join-Path $projectRoot 'app.manifest'
$sourcePath = Join-Path $PSScriptRoot 'Smoke.cs'

if (-not (Test-Path -LiteralPath $compilerPath -PathType Leaf)) {
    throw "The .NET Framework 4.x 64-bit C# compiler was not found at '$compilerPath'."
}
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "The application manifest was not found at '$manifestPath'."
}
if (-not (Test-Path -LiteralPath $ExecutablePath -PathType Leaf)) {
    throw "The managed worker was not found at '$ExecutablePath'. Build the app first with '$projectRoot\build.ps1'."
}

$temporaryDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ('AiUsage-Smoke-Harness-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temporaryDirectory | Out-Null
$harnessPath = Join-Path $temporaryDirectory 'Smoke.exe'

try {
    $compilerArguments = @(
        '-nologo',
        '-target:exe',
        '-platform:x64',
        '-langversion:5',
        '-optimize+',
        '-codepage:65001',
        "-out:$harnessPath",
        "-win32manifest:$manifestPath",
        '-reference:System.dll',
        '-reference:System.Core.dll',
        '-reference:System.Drawing.dll',
        '-reference:System.Windows.Forms.dll',
        $sourcePath
    )
    & $compilerPath @compilerArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Smoke harness compilation failed with exit code $LASTEXITCODE."
    }

    $harnessArguments = @(
        '--app', (Resolve-Path -LiteralPath $ExecutablePath).Path,
        '--output', $OutputPath,
        '--idle-seconds', $IdleSeconds.ToString([Globalization.CultureInfo]::InvariantCulture)
    )
    if ($Diagnose) {
        $harnessArguments += '--diagnose'
        $harnessArguments += '--diagnose-timeout-seconds'
        $harnessArguments += $DiagnoseTimeoutSeconds.ToString([Globalization.CultureInfo]::InvariantCulture)
    }

    & $harnessPath @harnessArguments
    $harnessExitCode = $LASTEXITCODE
    if ($harnessExitCode -ne 0) {
        throw "Smoke harness failed with exit code $harnessExitCode."
    }
}
finally {
    $temporaryRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd([char[]]@('\', '/')) + [System.IO.Path]::DirectorySeparatorChar
    $resolvedTemporaryDirectory = [System.IO.Path]::GetFullPath($temporaryDirectory)
    $temporaryLeaf = Split-Path -Leaf $resolvedTemporaryDirectory
    if ($resolvedTemporaryDirectory.StartsWith($temporaryRoot, [System.StringComparison]::OrdinalIgnoreCase) -and
        $temporaryLeaf.StartsWith('AiUsage-Smoke-Harness-', [System.StringComparison]::Ordinal)) {
        Remove-Item -LiteralPath $resolvedTemporaryDirectory -Recurse -Force
    }
}
