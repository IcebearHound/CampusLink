[CmdletBinding()]
param([string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $repo 'artifacts'
$root = Join-Path $artifacts ('update-test-' + [guid]::NewGuid().ToString('N'))
$install = Join-Path $root 'Portable'
$work = Join-Path $root '.Portable.campuslink'
$profile = Join-Path $root 'profile'
$exe = Join-Path $install 'CampusLink.exe'
$journal = Join-Path $work 'pending.json'
$source = ([xml](Get-Content -Raw -LiteralPath (Join-Path $repo 'Directory.Build.props'))).Project.PropertyGroup.Version
$v = [version]$source
$target = "$($v.Major).$($v.Minor).$($v.Build + 901)"
$encoding = [Text.UTF8Encoding]::new($false)
[IO.Directory]::CreateDirectory($work) > $null
[IO.Directory]::CreateDirectory($profile) > $null
[IO.File]::WriteAllText((Join-Path $work 'installation.txt'), $install, $encoding)
[IO.File]::WriteAllText((Join-Path $profile 'settings.json'), '{"AutoCheckUpdates":false}', $encoding)
$receipt = Join-Path $root 'receipt.txt'
[IO.File]::WriteAllText($receipt, 'personal data untouched', $encoding)
Add-Type -AssemblyName System.IO.Compression.FileSystem

function CurrentProcess {
    @(Get-Process CampusLink -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) | Select-Object -First 1
}
function WaitVersion([string]$wanted, [string]$job = '') {
    $end = [DateTimeOffset]::UtcNow.AddSeconds(70)
    do {
        $p = CurrentProcess
        $manifest = Join-Path $install '.campuslink-install.json'
        if ($p -and $p.MainWindowTitle -eq 'CampusLink' -and (Test-Path -LiteralPath $manifest) -and
            !(Test-Path -LiteralPath $journal) -and (!$job -or !(Test-Path -LiteralPath $job))) {
            $actual = (Get-Content -Raw -LiteralPath $manifest | ConvertFrom-Json).version
            if ($actual -eq $wanted) { return $p }
        }
        Start-Sleep -Milliseconds 350
    } while ([DateTimeOffset]::UtcNow -lt $end)
    throw "Did not reach v$wanted. Retained fixture: $root"
}
function SwitchVersion([Diagnostics.Process]$parent, [string]$wanted, [bool]$rollback) {
    $id = [guid]::NewGuid().ToString('N')
    $job = Join-Path $work "job-$id"
    [IO.Directory]::CreateDirectory($job) > $null
    $runner = Join-Path $job 'runner'
    Copy-Item -LiteralPath $install -Destination $runner -Recurse
    if (!$rollback) {
        $archive = Join-Path $artifacts "CampusLink-$wanted-win-x64.zip"
        [IO.Compression.ZipFile]::ExtractToDirectory($archive, (Join-Path $job 'next'))
    }
    $plan = @{ Id = ([guid]$id).ToString(); Rollback = $rollback; ParentPid = $parent.Id; ParentStarted = $parent.StartTime.ToUniversalTime().Ticks;
        Profile = $profile; Version = $wanted } | ConvertTo-Json
    [IO.File]::WriteAllText($journal, $plan, $encoding)
    $helper = Start-Process -FilePath (Join-Path $runner 'CampusLink.exe') -WorkingDirectory $runner -ArgumentList @('--maintenance', ('"' + $install + '"'), $id) -WindowStyle Hidden -PassThru
    # This fixture owns the isolated process and has no active file transfer.
    if ($parent.Path -eq $exe) { Stop-Process -Id $parent.Id }
    $next = WaitVersion $wanted $job
    if (!$helper.HasExited) { throw 'Update helper did not exit.' }
    return $next
}

& (Join-Path $PSScriptRoot 'package.ps1') -Dotnet $Dotnet -VersionOverride $target -PortableOnly
$sourceZip = Join-Path $artifacts "CampusLink-$source-win-x64.zip"
if (!(Test-Path -LiteralPath $sourceZip)) { & (Join-Path $PSScriptRoot 'package.ps1') -Dotnet $Dotnet -PortableOnly }
[IO.Compression.ZipFile]::ExtractToDirectory($sourceZip, $install)
try {
    $null = Start-Process -FilePath $exe -WorkingDirectory $install -ArgumentList @('--profile', ('"' + $profile + '"')) -WindowStyle Hidden -PassThru
    $current = WaitVersion $source
    $current = SwitchVersion $current $target $false
    $backup = Join-Path $work 'previous/.campuslink-install.json'
    if ((Get-Content -Raw -LiteralPath $backup | ConvertFrom-Json).version -ne $source) { throw 'Wrong backup.' }
    Write-Host "PASS live update from $source to $target and restart at the original path"
    $current = SwitchVersion $current $source $true
    if ((Test-Path -LiteralPath (Join-Path $work 'previous')) -or (Get-Content -Raw -LiteralPath $receipt) -ne 'personal data untouched') { throw 'Rollback state is incorrect.' }
    Write-Host "PASS rollback from $target to $source and cleanup"
} finally {
    $own = CurrentProcess
    if ($own -and $own.Path -eq $exe) { Stop-Process -Id $own.Id }
    Write-Host "Retained test fixture: $root"
}
