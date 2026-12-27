[CmdletBinding()]
param(
    [string]$CacheDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/stream-components'),
    [switch]$ClientOnly
)
$ErrorActionPreference = 'Stop'
[IO.Directory]::CreateDirectory($CacheDirectory) > $null
$components = @(
    @{
        Name = 'Sunshine.v2026.1202.Portable-x64.zip'
        Url = 'https://github.com/AlkaidLab/foundation-sunshine/releases/download/v2026.1202.61647.%E6%9D%82%E9%B1%BC/Sunshine.v2026.1202.Portable-x64.zip'
        Sha256 = '3213241ffac0404e175babf41fca24ad18be1120c9998a44a24f242cc08e3c88'
        Required = @('Sunshine/sunshine.exe', 'Sunshine/assets/apps.json', 'Sunshine/LICENSE', 'Sunshine/NOTICE')
    },
    @{
        Name = 'Moonlight-VPlus-Portable-x64-6.5.11.zip'
        Url = 'https://github.com/qiin2333/moonlight-qt/releases/download/v6.5.11/Moonlight-VPlus-Portable-x64-6.5.11.zip'
        Sha256 = '60aebf6f176eaf1a0bb9ac2171732a190ae018fc6f5bca105520b654e2d41c72'
        Required = @('Moonlight.exe', 'portable.dat', 'Qt6Core.dll', 'SDL2.dll', 'SDL3.dll')
    }
)
foreach ($component in $components) {
    if ($ClientOnly -and $component.Name -notlike 'Moonlight-*') { continue }
    $archive = Join-Path $CacheDirectory $component.Name
    if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
        $staged = $archive + '.' + [guid]::NewGuid().ToString('N') + '.partial'
        try {
            Invoke-WebRequest -Uri $component.Url -OutFile $staged
            if ((Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash -ne $component.Sha256) {
                throw "The upstream SHA-256 does not match: $($component.Name)"
            }
            Move-Item -LiteralPath $staged -Destination $archive -Force
        } finally {
            if (Test-Path -LiteralPath $staged) { Remove-Item -LiteralPath $staged }
        }
    } elseif ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $component.Sha256) {
        throw "The cached upstream archive failed integrity verification: $archive"
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($required in $component.Required) {
            if (!$zip.GetEntry($required)) { throw "Package entry missing: $($component.Name) / $required" }
        }
    } finally { $zip.Dispose() }
    Get-Item -LiteralPath $archive
}
