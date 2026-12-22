[CmdletBinding()]
param(
    [string]$ProjectRoot,
    [string]$ZigPath,
    [switch]$WorkerOnly
)

$ErrorActionPreference = 'Stop'

if (-not $ProjectRoot) {
    $ProjectRoot = $PSScriptRoot
}
if (-not $ZigPath) {
    $ZigPath = Join-Path $PSScriptRoot '.tools\ziglang\zig.exe'
}
$root = (Resolve-Path -LiteralPath $ProjectRoot).Path
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$manifestPath = Join-Path $root 'app.manifest'
$iconPath = Join-Path $root 'AiUsage.ico'
$buildDirectory = Join-Path $root '.build'
$workerPath = Join-Path $buildDirectory 'AiUsage.Worker.exe'
$outputDirectory = Join-Path $root 'bin'
$outputPath = Join-Path $outputDirectory 'AiUsage.exe'

if (-not $WorkerOnly) {
    $nativeDirectory = Join-Path $root 'native'
    $nativeSources = @(Get-ChildItem -LiteralPath $nativeDirectory -File -Filter '*.c' -ErrorAction SilentlyContinue | Sort-Object Name)
    if ($nativeSources.Count -eq 0) {
        throw "No native C source files were found in '$nativeDirectory'. Use -WorkerOnly to build just the C# worker."
    }
    $resourceScript = Join-Path $nativeDirectory 'app.rc'
    if (-not (Test-Path -LiteralPath $resourceScript -PathType Leaf)) {
        throw "The native resource script was not found at '$resourceScript'."
    }
    if (-not (Test-Path -LiteralPath $ZigPath -PathType Leaf)) {
        throw "Zig was not found at '$ZigPath'. Run tools\bootstrap-zig.ps1 or pass -ZigPath."
    }
    $ZigPath = (Resolve-Path -LiteralPath $ZigPath).Path
}

if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw "The .NET Framework 4.x 64-bit C# compiler was not found at '$compiler'."
}
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "The application manifest was not found at '$manifestPath'."
}

$sourceFiles = @(Get-ChildItem -LiteralPath $root -File -Filter '*.cs' | Sort-Object Name)
if ($sourceFiles.Count -eq 0) {
    throw "No C# source files were found in '$root'."
}

if (-not (Test-Path -LiteralPath $iconPath -PathType Leaf)) {
    $iconGenerator = Join-Path $root 'tools\generate-icon.ps1'
    if (-not (Test-Path -LiteralPath $iconGenerator -PathType Leaf)) {
        throw "The application icon was not found, and its generator is missing at '$iconGenerator'."
    }
    & $iconGenerator -OutputPath $iconPath
    if (-not (Test-Path -LiteralPath $iconPath -PathType Leaf)) {
        throw "The icon generator did not create '$iconPath'."
    }
}

$references = @(
    'System.dll',
    'System.Drawing.dll',
    'System.Windows.Forms.dll',
    'System.Web.Extensions.dll',
    'System.Net.Http.dll',
    'System.Runtime.Serialization.dll',
    'System.Data.dll',
    'System.Xml.dll',
    'System.Core.dll',
    'System.Security.dll',
    'Microsoft.CSharp.dll'
)

New-Item -ItemType Directory -Path $buildDirectory -Force | Out-Null
$lockPath = Join-Path $buildDirectory 'build.lock'
try {
    $buildLock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'Write', 'None')
}
catch [IO.IOException] {
    throw "Could not acquire the build lock at '$lockPath'. $($_.Exception.Message)"
}

function Publish-Executable {
    param([string]$Source, [string]$Destination)

    # Replacing a running executable leaves its old image behind until it exits.
    Get-ChildItem -LiteralPath (Split-Path -Parent $Destination) -File -Force |
        Where-Object { $_.Name -like ((Split-Path -Leaf $Destination) + '~RF*.TMP') } |
        Remove-Item -Force -ErrorAction SilentlyContinue

    if ([IO.File]::Exists($Destination)) {
        [IO.File]::Replace($Source, $Destination, [NullString]::Value)
    }
    else {
        [IO.File]::Move($Source, $Destination)
    }
}

try {
    $stagingDirectory = Join-Path $buildDirectory 'staging'
    New-Item -ItemType Directory -Path $stagingDirectory -Force | Out-Null
    $stagedWorker = Join-Path $stagingDirectory 'AiUsage.Worker.exe'
    $compilerArguments = @(
        '-target:winexe',
        '-optimize+',
        '-platform:x64',
        '-codepage:65001',
        "-out:$stagedWorker",
        "-win32icon:$iconPath",
        "-win32manifest:$manifestPath"
    )
    foreach ($reference in $references) {
        $compilerArguments += "-reference:$reference"
    }
    $wslHistoryScript = Join-Path $root 'tools\wsl_history.py'
    if (Test-Path -LiteralPath $wslHistoryScript -PathType Leaf) {
        $compilerArguments += "-resource:$wslHistoryScript,wsl_history.py"
    }
    foreach ($sourceFile in $sourceFiles) {
        $compilerArguments += $sourceFile.FullName
    }

    & $compiler @compilerArguments
    if ($LASTEXITCODE -ne 0) {
        throw "C# worker compilation failed with exit code $LASTEXITCODE."
    }

    if ($WorkerOnly) {
        Publish-Executable -Source $stagedWorker -Destination $workerPath
        Write-Output "Built $workerPath"
        return
    }

    $compiledResources = Join-Path $stagingDirectory 'app.res'
    $stagedNative = Join-Path $stagingDirectory 'AiUsage.exe'
    Push-Location -LiteralPath $stagingDirectory
    try {
        & $ZigPath rc /x /:no-preprocess /i $root /i $stagingDirectory /fo $compiledResources $resourceScript
        if ($LASTEXITCODE -ne 0) {
            throw "Native resource compilation failed with exit code $LASTEXITCODE."
        }

        $nativeArguments = @(
            'cc', '-target', 'x86_64-windows-gnu', '-std=c99',
            '-Os', '-s', '-municode', '-Wl,--subsystem,windows', '-DUNICODE', '-D_UNICODE',
            '-o', $stagedNative
        )
        $nativeArguments += $nativeSources.FullName
        $nativeArguments += @(
            $compiledResources, '-luser32', '-lgdi32', '-lcomctl32', '-lshell32',
            '-lkernel32', '-ladvapi32', '-lmsimg32', '-ldwmapi'
        )
        & $ZigPath @nativeArguments
        if ($LASTEXITCODE -ne 0) {
            throw "Native C compilation or linking failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }

    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    Publish-Executable -Source $stagedNative -Destination $outputPath
    Publish-Executable -Source $stagedWorker -Destination $workerPath
    Write-Output "Built $outputPath"
}
finally {
    $buildLock.Dispose()
}
