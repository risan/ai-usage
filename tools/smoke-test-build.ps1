[CmdletBinding()]
param(
    [string]$ZigPath
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (-not $ZigPath) {
    $ZigPath = Join-Path $projectRoot '.tools\ziglang\zig.exe'
}
$tempDirectory = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path.TrimEnd('\')
$temporaryRoot = Join-Path $tempDirectory ('AiUsage build smoke ' + [Guid]::NewGuid().ToString('N'))
$ZigPath = (Resolve-Path -LiteralPath $ZigPath).Path

function New-SmokeProject {
    param(
        [string]$Path,
        [bool]$IncludeWslHistory
    )

    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $projectRoot 'build.ps1') -Destination $Path
    Copy-Item -LiteralPath (Join-Path $projectRoot 'app.manifest') -Destination $Path
    Copy-Item -LiteralPath (Join-Path $projectRoot 'AiUsage.ico') -Destination $Path
    $nativeDirectory = Join-Path $Path 'native'
    New-Item -ItemType Directory -Path $nativeDirectory -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $projectRoot 'native\app.rc') -Destination $nativeDirectory

    @'
#include <windows.h>

BOOL dump_worker_resource(HINSTANCE instance);

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR command_line, int show_command)
{
    if (!LoadIconW(instance, MAKEINTRESOURCEW(1))) {
        return 1;
    }
    if (!FindResourceW(instance, MAKEINTRESOURCEW(1), RT_MANIFEST) || !IsProcessDPIAware()) {
        return 2;
    }
    return dump_worker_resource(instance) ? 0 : 3;
}
'@ | Set-Content -LiteralPath (Join-Path $nativeDirectory 'main.c') -Encoding Ascii

    @'
#include <stdio.h>
#include <windows.h>

BOOL dump_worker_resource(HINSTANCE instance)
{
    HRSRC resource = FindResourceW(instance, MAKEINTRESOURCEW(101), RT_RCDATA);
    if (!resource) {
        return FALSE;
    }
    HGLOBAL loaded = LoadResource(instance, resource);
    DWORD size = SizeofResource(instance, resource);
    const void *data = loaded ? LockResource(loaded) : NULL;
    if (!data || !size) {
        return FALSE;
    }

    FILE *output = fopen("embedded-worker.bin", "wb");
    if (!output) {
        return FALSE;
    }
    size_t written = fwrite(data, 1, size, output);
    return fclose(output) == 0 && written == size;
}
'@ | Set-Content -LiteralPath (Join-Path $nativeDirectory 'resource.c') -Encoding Ascii

    @'
using System;

internal static class StubEntryPoint
{
    [STAThread]
    private static void Main()
    {
        Console.WriteLine("AiUsage build smoke test");
    }
}
'@ | Set-Content -LiteralPath (Join-Path $Path 'Stub.cs') -Encoding UTF8

    'sample,csv' | Set-Content -LiteralPath (Join-Path $Path 'sample.csv') -Encoding ASCII

    if ($IncludeWslHistory) {
        $toolsDirectory = Join-Path $Path 'tools'
        New-Item -ItemType Directory -Path $toolsDirectory -Force | Out-Null
        'WSL_RESOURCE_SMOKE_MARKER' | Set-Content -LiteralPath (Join-Path $toolsDirectory 'wsl_history.py') -Encoding ASCII
        'WSL_EXTRA_COPY_SHOULD_NOT_EXIST' | Set-Content -LiteralPath (Join-Path $toolsDirectory 'wsl_extra.py') -Encoding ASCII
    }
}

function Invoke-SmokeBuild {
    param(
        [string]$Path,
        [bool]$ExpectWslResource
    )

    & (Join-Path $Path 'build.ps1') -ProjectRoot $Path -ZigPath $ZigPath

    $outputDirectory = Join-Path $Path 'bin'
    $executable = Join-Path $outputDirectory 'AiUsage.exe'
    $binEntries = @(Get-ChildItem -LiteralPath $outputDirectory -Force)
    if ($binEntries.Count -ne 1 -or $binEntries[0].Name -ne 'AiUsage.exe' -or $binEntries[0].PSIsContainer) {
        throw 'The smoke build must produce only AiUsage.exe in bin.'
    }

    $image = [IO.File]::ReadAllBytes($executable)
    $peHeader = [BitConverter]::ToInt32($image, 0x3c)
    $optionalHeader = $peHeader + 24
    $machine = [BitConverter]::ToUInt16($image, $peHeader + 4)
    $subsystem = [BitConverter]::ToUInt16($image, $optionalHeader + 68)
    # PE32+ data directories start at byte 112. Entry 14 describes the CLR header.
    $clrHeaderAddress = [BitConverter]::ToUInt32($image, $optionalHeader + 112 + 14 * 8)
    if ($machine -ne 0x8664 -or $subsystem -ne 2 -or $clrHeaderAddress -ne 0) {
        throw 'AiUsage.exe must be a native x64 Windows GUI executable.'
    }

    $process = Start-Process -FilePath $executable -WorkingDirectory $Path -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        throw "Native resource retrieval failed with exit code $($process.ExitCode) (1 = icon, 2 = manifest, 3 = worker)."
    }

    $workerPath = Join-Path $Path '.build\AiUsage.Worker.exe'
    $extractedWorkerPath = Join-Path $Path 'embedded-worker.bin'
    if ((Get-FileHash -LiteralPath $extractedWorkerPath).Hash -ne (Get-FileHash -LiteralPath $workerPath).Hash) {
        throw 'The RCDATA worker differs from the C# build output.'
    }

    $worker = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($extractedWorkerPath))
    $resourceNames = $worker.GetManifestResourceNames()
    if ($ExpectWslResource) {
        if ($resourceNames.Count -ne 1 -or $resourceNames[0] -ne 'wsl_history.py') {
            throw 'The embedded worker must contain only the wsl_history.py managed resource.'
        }
        $reader = [IO.StreamReader]::new($worker.GetManifestResourceStream('wsl_history.py'))
        try {
            if ($reader.ReadToEnd().Trim() -cne 'WSL_RESOURCE_SMOKE_MARKER') {
                throw 'The embedded worker contains the wrong WSL history resource payload.'
            }
        }
        finally {
            $reader.Dispose()
        }
    }
    elseif ($resourceNames -contains 'wsl_history.py') {
        throw 'A WSL resource name appeared even though tools\wsl_history.py was absent.'
    }
}

try {
    $withoutWslRoot = Join-Path $temporaryRoot 'without-wsl-resource'
    $withWslRoot = Join-Path $temporaryRoot 'with-wsl-resource'

    New-SmokeProject -Path $withoutWslRoot -IncludeWslHistory $false
    & (Join-Path $withoutWslRoot 'build.ps1') -WorkerOnly
    if (-not (Test-Path -LiteralPath (Join-Path $withoutWslRoot '.build\AiUsage.Worker.exe') -PathType Leaf) -or
        (Test-Path -LiteralPath (Join-Path $withoutWslRoot 'bin'))) {
        throw 'The worker-only build must produce .build\AiUsage.Worker.exe.'
    }
    Invoke-SmokeBuild -Path $withoutWslRoot -ExpectWslResource $false

    New-SmokeProject -Path $withWslRoot -IncludeWslHistory $true
    Invoke-SmokeBuild -Path $withWslRoot -ExpectWslResource $true

    Write-Output 'Build smoke test passed (native GUI, Win32 resources, and optional WSL worker payload).'
}
finally {
    if (Test-Path -LiteralPath $temporaryRoot) {
        $resolvedRoot = (Resolve-Path -LiteralPath $temporaryRoot).Path
        if ([IO.Path]::GetDirectoryName($resolvedRoot) -eq $tempDirectory -and
            [IO.Path]::GetFileName($resolvedRoot).StartsWith('AiUsage build smoke ')) {
            Remove-Item -LiteralPath $resolvedRoot -Recurse -Force
        }
    }
}
