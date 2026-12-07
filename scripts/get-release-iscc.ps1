[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or !$env:RUNNER_TEMP) {
    throw 'Install Inno Setup 6.7.3 or newer, or point ISCC to an existing compiler.'
}

# The Windows release runner provisions a verified toolchain in its own
# temporary directory. This script does not install anything on dev machines.
$tool = Join-Path $env:RUNNER_TEMP 'innosetup-7.1.1-x64.exe'
$directory = Join-Path $env:RUNNER_TEMP 'CampusLink-Inno-7.1.1'
$compiler = Join-Path $directory 'ISCC.exe'
if (Test-Path -LiteralPath $compiler -PathType Leaf) { return $compiler }
if (Test-Path -LiteralPath $directory) { throw 'The runner Inno Setup directory is incomplete.' }
Invoke-WebRequest -Uri 'https://github.com/jrsoftware/issrc/releases/download/is-7_1_1/innosetup-7.1.1-x64.exe' -OutFile $tool -TimeoutSec 90
if ((Get-FileHash -LiteralPath $tool -Algorithm SHA256).Hash -ne '8A5A6711C3766A6E5FB74F280BA0E3551E719CE94538D901FDBD1F8F9920B3F0') {
    throw 'Inno Setup compiler SHA-256 mismatch.'
}
$setup = Start-Process -FilePath $tool -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-','/CURRENTUSER','/NOICONS',('/DIR="' + $directory + '"')) -WindowStyle Hidden -PassThru -Wait
if ($setup.ExitCode -ne 0 -or !(Test-Path -LiteralPath $compiler -PathType Leaf)) { throw "Inno Setup was not installed on the runner ($($setup.ExitCode))." }
$compiler
