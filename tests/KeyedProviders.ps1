$ErrorActionPreference = 'Stop'

$project = Split-Path -Parent $PSScriptRoot
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$temporary = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$work = Join-Path $temporary ('AiUsage-keyed-tests-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $test = Join-Path $work 'KeyedProviders.Tests.exe'
    $references = 'System.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Web.Extensions.dll',
        'System.Net.Http.dll', 'System.Runtime.Serialization.dll', 'System.Data.dll', 'System.Xml.dll',
        'System.Core.dll', 'System.Security.dll', 'Microsoft.CSharp.dll'
    $options = @('-nologo', '-langversion:5', '-target:exe', '-platform:x64', '-codepage:65001',
        '-main:AiUsage.KeyedProviderTests', "-out:$test")
    $options += @($references | ForEach-Object { "-reference:$_" })
    $options += @(Get-ChildItem -LiteralPath $project -File -Filter '*.cs' | Sort-Object Name | ForEach-Object FullName)
    $options += Join-Path $PSScriptRoot 'KeyedProviders.cs'
    & $compiler @options
    if ($LASTEXITCODE -ne 0) { throw "Keyed provider fixture compilation failed with exit code $LASTEXITCODE." }
    & $test $work
    if ($LASTEXITCODE -ne 0) { throw "Keyed provider fixtures failed with exit code $LASTEXITCODE." }
}
finally {
    $resolved = (Resolve-Path -LiteralPath $work).Path
    if ($resolved.StartsWith((Join-Path $temporary 'AiUsage-keyed-tests-'), [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
