#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$base = 'https://raw.githubusercontent.com/soredake/opencode-no-flash/main'
$dir = Join-Path $env:TEMP ('opencode-no-flash-' + [guid]::NewGuid().ToString('N'))
$installer = Join-Path $dir 'install.py'
$shim = Join-Path $dir 'OpenCodeShim.exe'

try {
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    Invoke-WebRequest -UseBasicParsing -Uri "$base/OpenCodeShim.exe" -OutFile $shim
    Invoke-WebRequest -UseBasicParsing -Uri "$base/install.py" -OutFile $installer

    $installArgs = @()
    if ($Uninstall) {
        $installArgs += '--uninstall'
    }

    $py = Get-Command py.exe -ErrorAction SilentlyContinue
    if ($py) {
        & $py.Source -3 $installer @installArgs
        $code = $LASTEXITCODE
    }
    else {
        $python = Get-Command python.exe -ErrorAction SilentlyContinue
        if (-not $python) {
            throw 'Python 3 is required. Install it from https://www.python.org/downloads/ and run this command again.'
        }
        & $python.Source $installer @installArgs
        $code = $LASTEXITCODE
    }

    if ($code -ne 0) {
        throw "Installer failed with exit code $code."
    }
}
finally {
    Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction SilentlyContinue
}
