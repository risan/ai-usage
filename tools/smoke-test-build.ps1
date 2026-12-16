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
    foreach ($file in @('worker.c', 'worker.h')) {
        Copy-Item -LiteralPath (Join-Path $projectRoot "native\$file") -Destination $nativeDirectory
    }

    @'
#include <stdio.h>
#include <windows.h>
#include "worker.h"

BOOL dump_worker_resource(HINSTANCE instance);

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR command_line, int show_command)
{
    if (!LoadIconW(instance, MAKEINTRESOURCEW(1))) {
        return 1;
    }
    if (!FindResourceW(instance, MAKEINTRESOURCEW(1), RT_MANIFEST) || !IsProcessDPIAware()) {
        return 2;
    }
    if (!dump_worker_resource(instance)) {
        return 3;
    }

    wchar_t directory[MAX_PATH];
    DWORD length = GetCurrentDirectoryW(MAX_PATH, directory);
    if (!length || length >= MAX_PATH || !SetEnvironmentVariableW(L"LOCALAPPDATA", directory)) {
        return 4;
    }

    const wchar_t *modes[] = {L"--collect", L"--diagnose", L"--view 0 1 -1 0", L"--claude-status", L"--settings"};
    for (size_t i = 0; i < sizeof(modes) / sizeof(modes[0]); ++i) {
        int result = run_worker(modes[i], NULL);
        if (result != 0) {
            fprintf(stderr, "%ls returned %d (10 = startup flags, 11 = redirected input, 12 = missing mode)\n",
                    modes[i], result);
            return 5;
        }
    }
    return 0;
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
using System.Runtime.InteropServices;

internal static class StubEntryPoint
{
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void GetStartupInfoW(out StartupInfo startup);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0) return 12;

        const uint STARTF_USESHOWWINDOW = 0x1, STARTF_FORCEOFFFEEDBACK = 0x80, STARTF_USESTDHANDLES = 0x100;
        const ushort SW_HIDE = 0, SW_SHOWNORMAL = 1;
        bool settings = args[0] == "--settings";
        bool redirect = args[0] == "--claude-status";
        uint expected = STARTF_USESHOWWINDOW;
        if (!settings) expected |= STARTF_FORCEOFFFEEDBACK;
        if (redirect) expected |= STARTF_USESTDHANDLES;

        StartupInfo startup;
        GetStartupInfoW(out startup);
        const uint mask = STARTF_USESHOWWINDOW | STARTF_FORCEOFFFEEDBACK | STARTF_USESTDHANDLES;
        if ((startup.Flags & mask) != expected || startup.ShowWindow != (settings ? SW_SHOWNORMAL : SW_HIDE)) {
            return 10;
        }
        if (redirect) {
            if (Console.ReadLine() != "worker stdin") return 11;
            Console.WriteLine("worker stdout");
            Console.Error.WriteLine("worker stderr");
        }
        return 0;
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

    $stdinPath = Join-Path $Path 'stdin.txt'
    $stdoutPath = Join-Path $Path 'stdout.txt'
    $stderrPath = Join-Path $Path 'stderr.txt'
    Set-Content -LiteralPath $stdinPath -Value 'worker stdin' -Encoding ASCII
    $process = Start-Process -FilePath $executable -WorkingDirectory $Path -WindowStyle Hidden `
        -RedirectStandardInput $stdinPath -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath `
        -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        $details = Get-Content -LiteralPath $stderrPath -Raw
        throw "Native smoke host exited with code $($process.ExitCode) (1 = icon, 2 = manifest, 3 = worker resource, 4 = test directory, 5 = worker launch). $details"
    }
    if ([IO.File]::ReadAllText($stdoutPath).TrimEnd() -cne 'worker stdout' -or
        [IO.File]::ReadAllText($stderrPath).TrimEnd() -cne 'worker stderr') {
        throw 'The worker did not write the expected redirected output and error messages.'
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

    Write-Output 'Build smoke test passed (native GUI, Win32 resources, optional WSL worker payload, and worker launch with redirected streams).'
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
