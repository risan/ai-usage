[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$toolsDirectory = Join-Path $projectRoot '.tools'
$zigPath = Join-Path $toolsDirectory 'ziglang\zig.exe'
$zigVersion = '0.13.0'

if (-not (Test-Path -LiteralPath $zigPath -PathType Leaf) -or (& $zigPath version) -ne $zigVersion) {
    python -m pip install --disable-pip-version-check --only-binary ':all:' --upgrade --target $toolsDirectory "ziglang==$zigVersion"
    if ($LASTEXITCODE -ne 0) {
        throw "Installing Zig $zigVersion into '$toolsDirectory' failed with exit code $LASTEXITCODE."
    }
}

if (-not (Test-Path -LiteralPath $zigPath -PathType Leaf) -or (& $zigPath version) -ne $zigVersion) {
    throw "The Zig $zigVersion Windows compiler was not found at '$zigPath'."
}
Write-Output $zigPath
