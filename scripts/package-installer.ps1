[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PortableZip,
    [string]$Compiler,
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'),
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$source = (Get-Item -LiteralPath $PortableZip).FullName
$output = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($output) > $null
$staging = Join-Path $output ('installer-stage-' + [guid]::NewGuid().ToString('N'))
$payload = Join-Path $staging 'payload'
[IO.Directory]::CreateDirectory($staging) > $null
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($source, $payload)

$manifest = Get-Content -Raw -LiteralPath (Join-Path $payload '.campuslink-install.json') | ConvertFrom-Json
$version = $manifest.version
if ($manifest.product -ne 'CampusLink.Windows' -or $version -notmatch '^\d+\.\d+\.\d+$' -or
    (Split-Path -Leaf $source) -ne "CampusLink-$version-win-x64.zip") { throw 'This is not a versioned CampusLink portable package.' }
$files = @($manifest.files) + '.campuslink-install.json'
$actual = @(Get-ChildItem -LiteralPath $payload -File -Force -Recurse | ForEach-Object {
    $_.FullName.Substring($payload.Length + 1).Replace('\', '/')
})
if ($files.Count -ne $actual.Count -or !(Test-Path -LiteralPath (Join-Path $payload 'CampusLink.exe')) -or
    @(Compare-Object ($files | Sort-Object) ($actual | Sort-Object)).Count -ne 0) { throw 'The portable payload does not match its file list.' }

$installer = Join-Path $output "CampusLink-$version-win-x64-Setup.exe"
$tempInstaller = Join-Path $staging "CampusLink-$version-win-x64-Setup.exe"
$legacyList = Join-Path $staging 'payload-files.txt'
foreach ($file in $files) {
    if ($file.Length -gt 240 -or $file -notmatch '^[A-Za-z0-9_.-]+(?:/[A-Za-z0-9_.-]+)*$' -or
        @($file -split '/' | Where-Object { $_ -in '.', '..' }).Count) { throw "Unsupported installer path: $file" }
}
# This inventory remains alongside the uninstaller, outside App. For automatic
# updates the newer payload carries its own matching inventory.
[IO.File]::WriteAllLines($legacyList, @($files | ForEach-Object { $_.Replace('/', '\') }), [Text.Encoding]::ASCII)
if (!$Compiler) {
    $Compiler = $env:ISCC
    if (!$Compiler -and $env:GITHUB_ACTIONS -eq 'true') {
        $Compiler = & (Join-Path $PSScriptRoot 'get-release-iscc.ps1')
    }
    if (!$Compiler) {
        $candidates = @((Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue).Source,
            'D:\Program Files\Inno Setup 7\ISCC.exe',
            (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe'),
            (Join-Path ([Environment]::GetEnvironmentVariable('ProgramFiles(x86)')) 'Inno Setup 6\ISCC.exe'))
        $Compiler = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
    }
}
if (!$Compiler) { throw 'Inno Setup 6.7.3+ is required. Pass -Compiler with the path to ISCC.exe.' }
$Compiler = (Get-Item -LiteralPath $Compiler).FullName
$template = Join-Path $repo 'installer/CampusLink.iss'
$ui = Join-Path $staging 'setup-ui'
$uiProject = Join-Path $repo 'installer/SetupUi/SetupUi.csproj'
$publish = @('publish', $uiProject, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', "-p:Version=$version",
    '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=None', '-p:DebugSymbols=false', '-o', $ui)
& $Dotnet @publish | Out-Host
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath (Join-Path $ui 'CampusLink.SetupUi.exe') -PathType Leaf)) {
    throw 'WPF installer UI publish failed.'
}
& $Compiler /Qp "/DReleaseVersion=$version" "/DPayloadDir=$payload" "/DInventory=$legacyList" "/DUiDir=$ui" "/O$staging" $template | Out-Host
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $tempInstaller -PathType Leaf)) { throw 'Inno Setup installer compilation failed.' }
Move-Item -LiteralPath $tempInstaller -Destination $installer -Force
Get-Item -LiteralPath $installer
