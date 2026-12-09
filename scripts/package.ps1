[CmdletBinding()]
param([string]$Dotnet = 'dotnet', [string]$VersionOverride, [switch]$PortableOnly)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
& (Join-Path $PSScriptRoot 'get-libdatachannel.ps1')
$artifacts = Join-Path $repo 'artifacts'
$stage = Join-Path $artifacts ('win-x64-' + [Guid]::NewGuid().ToString('N'))
$version = ([xml](Get-Content -Raw -LiteralPath (Join-Path $repo 'Directory.Build.props'))).Project.PropertyGroup.Version
if ($VersionOverride) {
    if ($VersionOverride -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part version.' }
    $version = $VersionOverride
}
$zip = Join-Path $artifacts "CampusLink-$version-win-x64.zip"
& $Dotnet publish (Join-Path $repo 'src/CampusLink.App/CampusLink.App.csproj') -c Release -r win-x64 --self-contained true "-p:Version=$version" -p:DebugType=None -p:DebugSymbols=false -o $stage
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }
Copy-Item (Join-Path $repo 'README.md') -Destination $stage
Copy-Item (Join-Path $repo 'docs') -Destination $stage -Recurse
$streamComponents = New-Item -ItemType Directory -Path (Join-Path $stage 'StreamComponents')
foreach ($archive in @(& (Join-Path $PSScriptRoot 'get-stream-components.ps1'))) {
    Copy-Item -LiteralPath $archive.FullName -Destination $streamComponents.FullName
}
$files = @(Get-ChildItem -LiteralPath $stage -Recurse -File -Force | ForEach-Object {
    $_.FullName.Substring($stage.Length + 1).Replace('\', '/')
} | Sort-Object)
$files += '.campuslink-files.txt'
$inventory = @($files + '.campuslink-install.json' | ForEach-Object { $_.Replace('/', '\') })
[IO.File]::WriteAllLines((Join-Path $stage '.campuslink-files.txt'), $inventory, [Text.Encoding]::ASCII)
$manifest = @{ product = 'CampusLink.Windows'; version = $version; files = $files } | ConvertTo-Json -Depth 3
[IO.File]::WriteAllText((Join-Path $stage '.campuslink-install.json'), $manifest, [Text.UTF8Encoding]::new($false))
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
if ((Get-Item -LiteralPath $zip).Length -gt 256MB) { throw 'This package exceeds the limit supported by the installed updater.' }
Get-Item -LiteralPath $zip
if (!$PortableOnly) { & (Join-Path $PSScriptRoot 'package-installer.ps1') -PortableZip $zip -OutputDirectory $artifacts -Dotnet $Dotnet }
