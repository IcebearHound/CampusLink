[CmdletBinding()]
param([string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $repo 'artifacts'
$stage = Join-Path $artifacts ('win-x64-' + [Guid]::NewGuid().ToString('N'))
$version = ([xml](Get-Content -Raw -LiteralPath (Join-Path $repo 'Directory.Build.props'))).Project.PropertyGroup.Version
$zip = Join-Path $artifacts "CampusLink-$version-win-x64.zip"
& $Dotnet publish (Join-Path $repo 'src/CampusLink.App/CampusLink.App.csproj') -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $stage
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }
Copy-Item (Join-Path $repo 'README.md') -Destination $stage
Copy-Item (Join-Path $repo 'docs') -Destination $stage -Recurse
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
Get-Item -LiteralPath $zip
