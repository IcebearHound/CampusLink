[CmdletBinding()]
param([Parameter(Mandatory)][string]$Installer)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$exe = (Get-Item -LiteralPath $Installer).FullName
$receipt = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{867FCA6B-31DF-45E5-A079-6A612FE8DD1B}_is1'
if (Test-Path -LiteralPath $receipt) { throw 'Run this smoke test in an account without an existing CampusLink installation.' }
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'CampusLink.lnk'
if (Test-Path -LiteralPath $shortcut) { throw 'An existing CampusLink shortcut is not a test fixture.' }
$test = Join-Path (Join-Path $repo 'artifacts') ('installer-test-' + [Guid]::NewGuid().ToString('N'))
$parent = Join-Path $test 'Program Files'
$app = Join-Path $parent 'CampusLink'
$profile = Join-Path $test 'Profile'
[IO.Directory]::CreateDirectory($profile) > $null
$settings = Join-Path $profile 'settings.json'
[IO.File]::WriteAllText($settings, '{"AutoCheckUpdates":false}')
$uninstaller = Join-Path $parent '.CampusLink.setup\unins000.exe'
$appExe = Join-Path $app 'CampusLink.exe'
$userFile = Join-Path $app 'personal-note.txt'
$own = $null

function RemoveTestInstall {
    if (!(Test-Path -LiteralPath $receipt) -or !(Test-Path -LiteralPath $uninstaller)) { return }
    if ((Get-ItemPropertyValue -LiteralPath $receipt -Name InstallLocation).TrimEnd('\') -ne $app) { throw 'Refusing to uninstall a different installation.' }
    $p = Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART') -WindowStyle Hidden -PassThru -Wait
    if ($p.ExitCode -ne 0 -or (Test-Path -LiteralPath $receipt)) { throw 'Uninstall did not remove the test registration.' }
}
try {
    $log=Join-Path $test 'setup.log'
    $p = Start-Process -FilePath $exe -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-','/LANG=zh',('/DIR="' + $app + '"'),('/LOG="' + $log + '"')) -WindowStyle Hidden -PassThru -Wait
    if ($p.ExitCode -ne 0) { throw "Installation failed ($($p.ExitCode)). Setup log: $log" }
    if ((Get-ItemPropertyValue -LiteralPath $receipt -Name InstallLocation).TrimEnd('\') -ne $app -or
        !(Test-Path -LiteralPath $shortcut) -or !(Test-Path -LiteralPath $uninstaller)) { throw 'Windows integration is incomplete.' }
    $manifest = Get-Content -Raw -LiteralPath (Join-Path $app '.campuslink-install.json') | ConvertFrom-Json
    $expected = @($manifest.files) + '.campuslink-install.json'
    $actual = @(Get-ChildItem -LiteralPath $app -File -Recurse -Force | ForEach-Object {
        $_.FullName.Substring($app.Length + 1).Replace('\', '/')
    })
    if (@(Compare-Object ($expected | Sort-Object) ($actual | Sort-Object)).Count -ne 0) { throw 'Installed App directory no longer matches the updater manifest.' }
    $own = Start-Process -FilePath $appExe -ArgumentList @('--profile', ('"' + $profile + '"')) -WindowStyle Hidden -PassThru
    $end = [DateTimeOffset]::UtcNow.AddSeconds(20)
    do { Start-Sleep -Milliseconds 350; $own.Refresh() } while (!$own.HasExited -and $own.MainWindowTitle -ne 'CampusLink' -and [DateTimeOffset]::UtcNow -lt $end)
    if ($own.HasExited -or $own.MainWindowTitle -ne 'CampusLink') { throw 'Installed executable did not open the desktop window.' }
    Write-Host "PASS v$($manifest.version) install, Start menu, ARP registration, exact updater manifest and desktop launch"

    if ($own.Path -eq $appExe) { Stop-Process -Id $own.Id; $own.WaitForExit() }
    [IO.File]::WriteAllText($userFile, 'retained user file')
    RemoveTestInstall
    if ((Test-Path -LiteralPath $appExe) -or (Test-Path -LiteralPath $shortcut) -or
        (Test-Path -LiteralPath $uninstaller) -or !(Test-Path -LiteralPath $settings) -or
        (Get-Content -Raw -LiteralPath $userFile) -ne 'retained user file') { throw 'Uninstall cleanup or data preservation failed.' }
    Write-Host 'PASS uninstall removes the application and shortcuts, not the profile or unlisted files'
} finally {
    if ($own -and !$own.HasExited -and $own.Path -eq $appExe) { Stop-Process -Id $own.Id; $own.WaitForExit() }
    if (Test-Path -LiteralPath $receipt) { RemoveTestInstall }
}
