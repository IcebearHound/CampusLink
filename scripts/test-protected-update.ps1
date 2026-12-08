[CmdletBinding()]
param([Parameter(Mandatory)][string]$Install, [Parameter(Mandatory)][string]$Profile)
$ErrorActionPreference = 'Stop'
$parent = Split-Path -Parent $Install
$root = Split-Path -Parent $parent
if ((Split-Path -Leaf $root) -notmatch '^CampusLink-installer-test-[a-f0-9]{32}$' -or
    (Split-Path -Parent $root) -ne $env:ProgramFiles) { throw 'Expected a disposable protected installer fixture.' }
$broker = Join-Path $parent '.CampusLink.setup\maintenance\CampusLink.exe'
$work = Join-Path $parent '.CampusLink.campuslink'
$journal = Join-Path $work 'pending.json'
$app = Join-Path $Install 'CampusLink.exe'
$manifest = '.campuslink-install.json'
$from = '0.6.2'
$to = '0.7.0'

function ProgramVersion([string]$path) {
    (Get-Content -LiteralPath (Join-Path $path $manifest) -Raw | ConvertFrom-Json).version
}

function FixtureDesktop {
    Get-Process CampusLink -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $app } | Select-Object -First 1
}

function WaitDesktop([string]$version) {
    $end = [DateTimeOffset]::UtcNow.AddSeconds(60)
    do {
        $running = FixtureDesktop
        if ($running -and $running.MainWindowTitle -eq 'CampusLink' -and
            !(Test-Path -LiteralPath $journal) -and (ProgramVersion $Install) -eq $version) { return $running }
        Start-Sleep -Milliseconds 250
    } until ([DateTimeOffset]::UtcNow -gt $end)
    throw "Protected maintenance did not reach v$version. Fixture: $root"
}

function Request([Diagnostics.Process]$Source, [string]$Version, [string]$Action, [switch]$Cancel) {
    $start = [Diagnostics.ProcessStartInfo]::new($broker)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = Split-Path -Parent $broker
    $start.RedirectStandardOutput = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $start.RedirectStandardInput = $true
    foreach ($arg in @('--maintenance-supervise',$Version,$Action,$Source.Id.ToString(),
        $Source.StartTime.ToUniversalTime().Ticks.ToString(),$Profile)) { $start.ArgumentList.Add($arg) }
    $supervisor = [Diagnostics.Process]::Start($start)
    try {
        do {
            $line = $supervisor.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromMinutes(3)).GetAwaiter().GetResult()
        } while ($line -eq 'authorized')
        if ($line -ne 'ready') { throw "Protected supervisor did not prepare: $line (exit=$($supervisor.HasExited))." }
        if (!$Cancel) { $supervisor.StandardInput.WriteLine('apply') }
        $supervisor.StandardInput.Close()
        if (!$Cancel) {
            if ($Source.Path -ne $app) { throw 'Refusing to stop a non-fixture process.' }
            Stop-Process -Id $Source.Id
        }
        if (!$supervisor.WaitForExit(85000)) { throw 'Protected supervisor did not finish.' }
    } finally { $supervisor.Dispose() }
}

if (!(Test-Path -LiteralPath $broker)) { throw 'Machine installation did not deploy the administrator broker.' }
$name = "CampusLink-$from-win-x64.zip"
gh release download "v$from" --repo IcebearHound/CampusLink --pattern $name --dir $root
if ($LASTEXITCODE -ne 0) { throw 'Could not download the published older release for the update smoke.' }
[IO.Directory]::Move($Install, (Join-Path $root 'current-package'))
[IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $root $name), $Install)
try {
    $null = Start-Process -FilePath $app -ArgumentList @('--profile', ('"' + $Profile + '"')) -WindowStyle Hidden -PassThru
    $old = WaitDesktop $from
    Request $old $to 'update'
    $new = WaitDesktop $to
    if ((ProgramVersion (Join-Path $work 'previous')) -ne $from) { throw 'Protected update did not retain the original version.' }
    Write-Host "PASS protected update v$from -> v$to and restart"

    Request $new $from 'rollback' -Cancel
    $end = [DateTimeOffset]::UtcNow.AddSeconds(15)
    while ((Test-Path -LiteralPath $journal) -and [DateTimeOffset]::UtcNow -lt $end) { Start-Sleep -Milliseconds 250 }
    if ($new.HasExited -or (Test-Path -LiteralPath $journal) -or (ProgramVersion $Install) -ne $to) {
        throw 'Cancelling the prepared protected transaction changed the installation.'
    }
    Write-Host 'PASS cancelling protected maintenance keeps the running version'

    Request $new $from 'rollback'
    $null = WaitDesktop $from
    if ((Test-Path -LiteralPath (Join-Path $work 'previous')) -or
        @(Get-ChildItem -LiteralPath $work -Filter 'job-*' -Force).Count -ne 0) {
        throw 'Protected rollback retained installers or more than the supported backup.'
    }
    Write-Host "PASS protected rollback v$to -> v$from, restart and cleanup"
} finally {
    $process = FixtureDesktop
    if ($process -and $process.Path -eq $app) { Stop-Process -Id $process.Id; $process.WaitForExit() }
}
