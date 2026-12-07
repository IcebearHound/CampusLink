[CmdletBinding()]
param([string]$ToolsDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/tools'))
$ErrorActionPreference = 'Stop'

# Tauri's pinned mirror of the upstream NSIS 3.13 ZIP.
$version = '3.13'
$url = 'https://github.com/tauri-apps/binary-releases/releases/download/nsis-3.13/nsis-3.13.zip'
$digest = 'BA63DFFC4410EE89193E1CB5A41989991BD77C61068DA17E3156D136B7B0B3D8'
$base = [IO.Path]::GetFullPath($ToolsDirectory)
$directory = Join-Path $base "nsis-$version"
$compiler = Join-Path $directory 'makensis.exe'
if (Test-Path -LiteralPath $compiler -PathType Leaf) { return $compiler }

[IO.Directory]::CreateDirectory($base) > $null
$temp = Join-Path $base ('bootstrap-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($temp) > $null
$zip = Join-Path $temp "nsis-$version.zip"
Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 60 -OutFile $zip
if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $digest) {
    throw 'The NSIS compiler archive does not match the pinned SHA-256.'
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $temp)
$expanded = Join-Path $temp "nsis-$version"
if (!(Test-Path -LiteralPath (Join-Path $expanded 'makensis.exe') -PathType Leaf)) { throw 'NSIS compiler missing after extraction.' }
if (Test-Path -LiteralPath $directory) { throw "Tool directory exists but is incomplete: $directory" }
Move-Item -LiteralPath $expanded -Destination $directory
Remove-Item -LiteralPath $zip
Remove-Item -LiteralPath $temp
$compiler
