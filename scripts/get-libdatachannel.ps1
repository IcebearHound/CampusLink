[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$version = '0.25.0'
$destination = Join-Path $repo "artifacts/libdatachannel/$version"
$library = Join-Path $destination 'datachannel.dll'
if (Test-Path -LiteralPath $library -PathType Leaf) { return }
[IO.Directory]::CreateDirectory($destination) > $null
$zip = Join-Path $destination ("upstream-" + [guid]::NewGuid().ToString('N') + ".zip")
$url = "https://github.com/paullouisageneau/libdatachannel/releases/download/v$version/libdatachannel-v$version-windows-x64.zip"
Invoke-WebRequest -Uri $url -OutFile $zip
$expected = '9B7B0BC1446AF329290ADCCDE2BC17034991B09EC23321E64115AC8FD9330E52'
if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $expected) { throw 'libdatachannel archive does not match the upstream release digest.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    $entry = @($archive.Entries | Where-Object { $_.FullName -match '(^|/)bin/datachannel\.dll$' })
    if ($entry.Count -ne 1) { throw 'Expected exactly one upstream Windows x64 datachannel.dll.' }
    $staged = $zip + '.dll'
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry[0],$staged)
    Move-Item -LiteralPath $staged -Destination $library -Force
} finally { $archive.Dispose() }
Write-Output "Prepared libdatachannel v$version Windows x64."
