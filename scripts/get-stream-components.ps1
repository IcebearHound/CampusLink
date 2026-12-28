[CmdletBinding()]
param(
    [string]$CacheDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts/stream-components'),
    [switch]$ClientOnly
)
$ErrorActionPreference = 'Stop'
[IO.Directory]::CreateDirectory($CacheDirectory) > $null
$release = 'https://github.com/IcebearHound/CampusLink/releases/download/stream-video-v1'
$components = @(
    @{
        Name = 'Sunshine.v2026.1202.Portable-x64-cl1.zip'
        Sha256 = '656d384a5e75037a7111074f3cfaac9fa9f879504646178b8d9edf6f49023d06'
        Required = @('Sunshine/sunshine.exe', 'Sunshine/assets/apps.json', 'Sunshine/LICENSE', 'Sunshine/NOTICE', 'sunshine.patch')
    },
    @{
        Name = 'Moonlight-VPlus-Portable-x64-6.5.11-cl1.zip'
        Sha256 = 'ff1f41a7ba72cb610436a114cd3bd2e32f6ad132543003839e311ba8152b3d5c'
        Required = @('Moonlight.exe', 'portable.dat', 'Qt6Core.dll', 'SDL2.dll', 'SDL3.dll', 'moonlight.patch')
    }
)
foreach ($component in $components) {
    if ($ClientOnly -and $component.Name -notlike 'Moonlight-*') { continue }
    $archive = Join-Path $CacheDirectory $component.Name
    if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
        $staged = $archive + '.' + [guid]::NewGuid().ToString('N') + '.partial'
        try {
            Invoke-WebRequest -Uri "$release/$($component.Name)" -OutFile $staged
            if ((Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash -ne $component.Sha256) {
                throw "The component SHA-256 does not match: $($component.Name)"
            }
            Move-Item -LiteralPath $staged -Destination $archive -Force
        } finally {
            if (Test-Path -LiteralPath $staged) { Remove-Item -LiteralPath $staged }
        }
    } elseif ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $component.Sha256) {
        throw "The cached component archive failed integrity verification: $archive"
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($required in $component.Required) {
            if (!$zip.GetEntry($required)) { throw "Package entry missing: $($component.Name) / $required" }
        }
    } finally { $zip.Dispose() }
    Get-Item -LiteralPath $archive
}
