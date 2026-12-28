[CmdletBinding()]
param([string]$Artifacts = (Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts'))
$ErrorActionPreference = 'Stop'
$source = [IO.Directory]::CreateDirectory((Join-Path $Artifacts 'upstream'))
$output = [IO.Directory]::CreateDirectory((Join-Path $Artifacts 'stream-components'))
$components = @(
    @{
        Project='sunshine'
        Entry='Sunshine/sunshine.exe'
        Url='https://github.com/AlkaidLab/foundation-sunshine/releases/download/v2026.1202.61647.%E6%9D%82%E9%B1%BC/Sunshine.v2026.1202.Portable-x64.zip'
        Sha256='3213241ffac0404e175babf41fca24ad18be1120c9998a44a24f242cc08e3c88'
    },
    @{
        Project='moonlight'
        Entry='Moonlight.exe'
        Url='https://github.com/qiin2333/moonlight-qt/releases/download/v6.5.11/Moonlight-VPlus-Portable-x64-6.5.11.zip'
        Sha256='60aebf6f176eaf1a0bb9ac2171732a190ae018fc6f5bca105520b654e2d41c72'
    }
)
foreach ($component in $components) {
    $base = [IO.Path]::GetFileNameWithoutExtension($component.Url)
    $original = Join-Path $source.FullName "$base.zip"
    if (!(Test-Path -LiteralPath $original)) { Invoke-WebRequest $component.Url -OutFile $original }
    if ((Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash -ne $component.Sha256) {
        throw "Unexpected upstream archive: $original"
    }
    $binary = Get-Item -LiteralPath (Join-Path $Artifacts ('native/' + [IO.Path]::GetFileName($component.Entry)))
    $target = Join-Path $output.FullName "$base-cl1.zip"
    Copy-Item -LiteralPath $original -Destination "$target.partial"
    $zip = [IO.Compression.ZipFile]::Open("$target.partial", [IO.Compression.ZipArchiveMode]::Update)
    try {
        $zip.GetEntry($component.Entry).Delete()
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$binary.FullName,$component.Entry) > $null
        $patch = $component.Project + '.patch'
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,"$PSScriptRoot/$patch",$patch) > $null
        foreach ($notice in @('Streaming-Components.md','Moonlight-VPlus-GPL-3.0.txt')) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,"$PSScriptRoot/../docs/licenses/$notice",$notice) > $null
        }
    } finally { $zip.Dispose() }
    Move-Item -LiteralPath "$target.partial" -Destination $target -Force
    Get-Item -LiteralPath $target
}
