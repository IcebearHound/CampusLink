[CmdletBinding()]
param([Parameter(Mandatory)][string]$Installer, [string]$PreviousInstaller, [string]$LegacyZip,
    [switch]$AllUsers, [switch]$Maintenance)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$exe = (Get-Item -LiteralPath $Installer).FullName
$previousExe = if ($PreviousInstaller) { (Get-Item -LiteralPath $PreviousInstaller).FullName }
$legacyArchive = if ($LegacyZip) { (Get-Item -LiteralPath $LegacyZip).FullName }
$info = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
$version = @($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart) -join '.'
$receiptKey = '\Software\Microsoft\Windows\CurrentVersion\Uninstall\{867FCA6B-31DF-45E5-A079-6A612FE8DD1B}_is1'
$personalReceipt = "HKCU:$receiptKey"
$sharedReceipt = "HKLM:$receiptKey"
$receipt = if ($AllUsers) { $sharedReceipt } else { $personalReceipt }
$legacyReceipt = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\CampusLink'
$startupKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
function StartupCommand { (Get-ItemProperty -LiteralPath $startupKey -Name CampusLink -ErrorAction SilentlyContinue).CampusLink }
if ((Test-Path -LiteralPath $personalReceipt) -or (Test-Path -LiteralPath $sharedReceipt) -or (Test-Path -LiteralPath $legacyReceipt)) {
    throw 'Run this smoke test in an account without an existing CampusLink installation.'
}
if ($null -ne (StartupCommand)) { throw 'An existing CampusLink startup entry is not a test fixture.' }
$scope = if ($AllUsers) { 'all users' } else { 'current user' }
$programs = if ($AllUsers) { 'CommonPrograms' } else { 'Programs' }
$desktop = if ($AllUsers) { 'CommonDesktopDirectory' } else { 'DesktopDirectory' }
$startShortcut = Join-Path ([Environment]::GetFolderPath($programs, 'DoNotVerify')) 'CampusLink.lnk'
$desktopShortcut = Join-Path ([Environment]::GetFolderPath($desktop, 'DoNotVerify')) 'CampusLink.lnk'
if ((Test-Path -LiteralPath $startShortcut) -or (Test-Path -LiteralPath $desktopShortcut)) {
    throw 'An existing CampusLink shortcut is not a test fixture.'
}
$testParent = if ($Maintenance -and $AllUsers) { $env:ProgramFiles } else { Join-Path $repo 'artifacts' }
$test = Join-Path $testParent ('CampusLink-installer-test-' + [Guid]::NewGuid().ToString('N'))
$parent = Join-Path $test 'Program Files'
$app = Join-Path $parent 'CampusLink'
$profile = Join-Path $test 'Profile'
[IO.Directory]::CreateDirectory($profile) > $null
$settings = Join-Path $profile 'settings.json'
$workspaceKey = [guid]::NewGuid().ToString('N').Substring(0,12).ToUpperInvariant()
$workspaceId = "{1D3E8C52-6898-4E0F-98AD-$workspaceKey}"
$entryPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\$workspaceId"
$classPath = "HKCU:\Software\Classes\CLSID\$workspaceId"
$workspace = Join-Path $profile 'shared-workspace'
[IO.Directory]::CreateDirectory($workspace) > $null
$workspaceFile = Join-Path $workspace 'workspace-probe.txt'
[IO.File]::WriteAllText($workspaceFile, 'kept after Shell entry removal')
[IO.File]::WriteAllText($settings, (@{ AutoCheckUpdates = $false; TrayOnClose = $false; CacheKey = $workspaceKey } | ConvertTo-Json))
$uninstaller = Join-Path $parent '.CampusLink.setup\unins000.exe'
$appExe = Join-Path $app 'CampusLink.exe'
$userFile = Join-Path $app 'personal-note.txt'
$own = $null

function InvokeTestSetup([string]$Destination, [string]$Log, [switch]$UiWorker, [switch]$OmitExtras,
    [switch]$Upgrade, [string]$Package = $exe) {
    $args = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-','/LANG=zh',
        ('/DIR="' + $Destination + '"'), ('/LOG="' + $Log + '"'))
    if ($UiWorker) { $args += '/CLINTERACTIVE=yes' }
    if ($Upgrade) { $args += '/CLUPGRADE=yes' }
    if ($AllUsers) { $args += '/ALLUSERS' }
    if ($OmitExtras) { $args += '/MERGETASKS=!desktopicon,!startup' }
    return Start-Process -FilePath $Package -ArgumentList $args -WindowStyle Hidden -PassThru -Wait
}

function AssertRejected([string]$Destination, [string]$Reason, [switch]$UiWorker) {
    $log = Join-Path $test "$Reason.log"
    $p = InvokeTestSetup $Destination $log -UiWorker:$UiWorker
    if ($p.ExitCode -eq 0 -or !(Select-String -LiteralPath $log -SimpleMatch "CampusLink setup preflight: $Reason" -Quiet)) {
        throw "Expected rejection '$Reason'. Setup log: $log"
    }
}

function RemoveTestInstall {
    if (!(Test-Path -LiteralPath $receipt) -or !(Test-Path -LiteralPath $uninstaller)) { return }
    if ((Get-ItemPropertyValue -LiteralPath $receipt -Name InstallLocation).TrimEnd('\') -ne $app) { throw 'Refusing to uninstall a different installation.' }
    $p = Start-Process -FilePath $uninstaller -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART') -WindowStyle Hidden -PassThru -Wait
    if ($p.ExitCode -ne 0 -or (Test-Path -LiteralPath $receipt)) { throw 'Uninstall did not remove the test registration.' }
}
try {
    if (!$AllUsers) {
        $protected = Join-Path $parent 'Protected'
        [IO.Directory]::CreateDirectory($protected) > $null
        $originalAcl = Get-Acl -LiteralPath $protected
        $acl = Get-Acl -LiteralPath $protected
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $rule = [Security.AccessControl.FileSystemAccessRule]::new($identity, 'CreateDirectories', 'Deny')
        $acl.AddAccessRule($rule)
        Set-Acl -LiteralPath $protected -AclObject $acl
        try {
            $denied = Join-Path $protected 'CampusLink'
            AssertRejected $denied 'Permissions' -UiWorker
            if ((Test-Path -LiteralPath $denied) -or (Test-Path -LiteralPath $receipt)) {
                throw 'Write-denied preflight changed the installation or registration.'
            }
        } finally { Set-Acl -LiteralPath $protected -AclObject $originalAcl }
        Write-Host 'PASS access denied is reported before writes (safe to request elevation)'
    }
    $occupied = Join-Path $parent 'Occupied'
    [IO.Directory]::CreateDirectory($occupied) > $null
    $unlisted = Join-Path $occupied 'personal-note.txt'
    [IO.File]::WriteAllText($unlisted, 'keep this file')
    AssertRejected $occupied 'Occupied'
    if ((Get-Content -Raw -LiteralPath $unlisted) -ne 'keep this file' -or (Test-Path -LiteralPath $receipt)) {
        throw 'The rejected installer changed an occupied directory or registered an install.'
    }
    $log=Join-Path $test 'setup.log'
    $p = if ($previousExe) { InvokeTestSetup $app $log -Package $previousExe } else { InvokeTestSetup $app $log }
    if ($p.ExitCode -ne 0) { throw "Installation failed ($($p.ExitCode)). Setup log: $log" }
    if ((Get-ItemPropertyValue -LiteralPath $receipt -Name InstallLocation).TrimEnd('\') -ne $app -or
        !(Test-Path -LiteralPath $startShortcut) -or !(Test-Path -LiteralPath $desktopShortcut) -or
        !(Test-Path -LiteralPath $uninstaller)) { throw "Windows integration is incomplete ($scope)." }
    $shell = New-Object -ComObject WScript.Shell
    if ($shell.CreateShortcut($desktopShortcut).TargetPath -ne $appExe) { throw 'The desktop shortcut points to the wrong target.' }
    if ($AllUsers) {
        if ($null -ne (StartupCommand)) { throw 'A machine worker changed its administrator account startup.' }
    } else {
        if ((StartupCommand) -cne ('"' + $appExe + '" --tray')) { throw 'Current-user Setup did not enable tray startup.' }
        Write-Host 'PASS fresh current-user installation defaults to tray startup at sign-in'
    }
    $second = Join-Path $parent 'Second'
    AssertRejected $second 'AlreadyInstalled' -UiWorker
    if (Test-Path -LiteralPath $second) { throw 'A second installation directory was created.' }
    if ($previousExe) {
        $startBefore = StartupCommand
        $desktopBefore = (Get-Item -LiteralPath $desktopShortcut).LastWriteTimeUtc
        $sidecar = Split-Path -Parent $uninstaller
        $journal = Join-Path $parent '.CampusLink.campuslink\pending.json'
        [IO.Directory]::CreateDirectory((Split-Path -Parent $journal)) > $null
        [IO.File]::WriteAllText($journal, 'test pending update')
        try { AssertRejected $app 'PendingUpdate' -UiWorker }
        finally {
            Remove-Item -LiteralPath $journal
            [IO.Directory]::Delete((Split-Path -Parent $journal))
        }
        $obsolete = Join-Path $app 'old-payload.txt'
        [IO.File]::WriteAllText($obsolete, 'removed in the new release')
        Add-Content -LiteralPath (Join-Path $app '.campuslink-files.txt') -Value 'old-payload.txt'
        [IO.File]::WriteAllText($userFile, 'keep during upgrade')
        $upLog = Join-Path $test 'upgrade.log'
        # Only the disposable hosted machine gets an input fixture. No task or
        # valid credentials: Setup must replace only the old binary, never enroll.
        $fixture = $null
        try {
            if ($AllUsers -and $Maintenance -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted') {
                $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
                $dir = Join-Path $env:ProgramFiles "CampusLink Input $sid"
                if (Test-Path -LiteralPath $dir) { throw 'Refusing to use a pre-existing input directory.' }
                $fixture = New-Item -ItemType Directory -Path $dir -ErrorAction Stop
                $policy = Join-Path $dir 'devices.txt'
                $worker = Join-Path $dir 'CampusLink.Input.exe'
                [IO.File]::WriteAllText($policy,"fixture-a`r`nfixture-b`r`n")
                [IO.File]::WriteAllText($worker,'legacy placeholder')
                foreach ($item in @($dir,$policy,$worker)) {
                    $acl = Get-Acl -LiteralPath $item
                    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
                    Set-Acl -LiteralPath $item -AclObject $acl
                }
            }
            $p = InvokeTestSetup $app $upLog -UiWorker -Upgrade -OmitExtras
            if ($p.ExitCode -ne 0) { throw "In-place upgrade failed ($scope). Setup log: $upLog" }
            if ($fixture) {
                if ([Diagnostics.FileVersionInfo]::GetVersionInfo($worker).FileVersion -ne "$version.0" -or
                    [IO.File]::ReadAllText($policy) -cne "fixture-a`r`nfixture-b`r`n" -or
                    $fixture.GetFiles().Count -ne 2) {
                    throw 'Elevated Setup did not upgrade the bundled worker and preserve the existing device policy.'
                }
                Write-Host 'PASS elevated Setup synchronized administrator input without re-enrollment'
            }
        } finally {
            if ($fixture) {
                [IO.File]::Delete($worker)
                [IO.File]::Delete($policy)
                $fixture.Delete()
            }
        }

        $updated = Get-Content -Raw -LiteralPath (Join-Path $app '.campuslink-install.json') | ConvertFrom-Json
        if ($updated.version -ne $version -or (Get-ItemPropertyValue -LiteralPath $receipt -Name DisplayVersion) -ne $updated.version -or
            !(Test-Path -LiteralPath $uninstaller) -or (Test-Path -LiteralPath $obsolete) -or
            (Get-Content -Raw -LiteralPath $userFile) -ne 'keep during upgrade' -or !(Test-Path -LiteralPath $workspaceFile) -or
            (StartupCommand) -cne $startBefore -or (Get-Item -LiteralPath $desktopShortcut).LastWriteTimeUtc -ne $desktopBefore) {
            throw 'In-place upgrade did not keep its scope, data, settings, or shortcuts.'
        }
        if ($AllUsers -and (Get-Content -Raw -LiteralPath (Join-Path $sidecar 'maintenance\.campuslink-install.json') | ConvertFrom-Json).version -ne $version) {
            throw 'The protected maintenance helper was not updated.'
        }
        Remove-Item -LiteralPath $userFile
        Write-Host "PASS Setup upgraded the previous installer in place ($scope), preserving data and Windows integration"
    }
    AssertRejected $app 'VersionBlocked' -UiWorker
    Write-Host 'PASS occupied directories, duplicate installs, and matching versions are rejected'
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
    Write-Host "PASS v$($manifest.version) install ($scope), Start menu, desktop icon, ARP registration, updater manifest and launch"

    if (!(Test-Path -LiteralPath $entryPath) -or
        (Get-ItemPropertyValue -LiteralPath "$classPath\Instance\InitPropertyBag" -Name TargetFolderPath) -ne $workspace -or
        !(Test-Path -LiteralPath (Join-Path $profile 'Shell\WorkspaceFolder.ico')) -or
        ((& "$env:SystemRoot\System32\subst.exe") -like "*$workspace")) {
        throw 'The workspace must have a registered custom folder entry and no DOS drive alias.'
    }
    if (!$own.CloseMainWindow() -or !$own.WaitForExit(15000)) { throw 'The test application did not close cleanly.' }
    if ((Test-Path -LiteralPath $entryPath) -or (Test-Path -LiteralPath $classPath) -or !(Test-Path -LiteralPath $workspaceFile)) {
        throw 'Exiting should remove the Shell entry but retain workspace files.'
    }
    Write-Host 'PASS This PC workspace entry, dedicated icon, no drive alias and cleanup without deleting files'
    if ($Maintenance -and $AllUsers) {
        & (Join-Path $PSScriptRoot 'test-protected-update.ps1') -Install $app -Profile $profile
    }
    [IO.File]::WriteAllText($userFile, 'retained user file')
    RemoveTestInstall
    if ((Test-Path -LiteralPath $appExe) -or (Test-Path -LiteralPath $startShortcut) -or (Test-Path -LiteralPath $desktopShortcut) -or
        (Test-Path -LiteralPath $uninstaller) -or ($null -ne (StartupCommand)) -or !(Test-Path -LiteralPath $settings) -or
        (Get-Content -Raw -LiteralPath $userFile) -ne 'retained user file') { throw 'Uninstall cleanup or data preservation failed.' }
    Write-Host 'PASS uninstall removes the application and shortcuts, not the profile or unlisted files'
    if (!$AllUsers) {
        Remove-Item -LiteralPath $userFile
        $p = if ($previousExe) { InvokeTestSetup $app (Join-Path $test 'opt-out.log') -OmitExtras -Package $previousExe }
             else { InvokeTestSetup $app (Join-Path $test 'opt-out.log') -OmitExtras }
        if ($previousExe -and $p.ExitCode -eq 0) {
            $p = InvokeTestSetup $app (Join-Path $test 'opt-out-upgrade.log') -UiWorker -Upgrade
        }
        if ($p.ExitCode -ne 0 -or !(Test-Path -LiteralPath $startShortcut) -or
            (Test-Path -LiteralPath $desktopShortcut) -or ($null -ne (StartupCommand))) {
            throw 'Opting out of desktop and startup changed the Start menu or still added an unwanted entry.'
        }
        RemoveTestInstall
        Write-Host 'PASS desktop icon and sign-in startup can be disabled without losing the Start menu shortcut'
    }
} finally {
    if ($own -and !$own.HasExited -and $own.Path -eq $appExe) { Stop-Process -Id $own.Id; $own.WaitForExit() }
    if (Test-Path -LiteralPath $receipt) { RemoveTestInstall }
}


if ($legacyArchive -and !$AllUsers) {
    $legacyRoot = Join-Path $test 'Legacy'
    $app = Join-Path $legacyRoot 'App'
    $uninstaller = Join-Path $legacyRoot '.App.setup\unins000.exe'
    $oldUninstaller = Join-Path $legacyRoot 'Uninstall.exe'
    $oldShortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'CampusLink\CampusLink.lnk'
    if (Test-Path -LiteralPath $oldShortcut) { throw 'An existing legacy shortcut is not a test fixture.' }
    try {
        # Reproduce the NSIS-installed layout from the original release ZIP. No
        # legacy installer or uninstaller needs to run in the test session.
        [IO.Compression.ZipFile]::ExtractToDirectory($legacyArchive, $app)
        $oldManifest = Get-Content -Raw -LiteralPath (Join-Path $app '.campuslink-install.json') | ConvertFrom-Json
        $oldInventory = @($oldManifest.files | ForEach-Object { $_.Replace('/', '\') }) + '.campuslink-install.json'
        [IO.File]::WriteAllLines((Join-Path $legacyRoot 'payload-files.txt'), $oldInventory, [Text.Encoding]::ASCII)
        [IO.File]::WriteAllText($oldUninstaller, 'Old uninstaller marker: must not be executed')
        New-Item -Path $legacyReceipt | Out-Null
        New-ItemProperty -LiteralPath $legacyReceipt -Name InstallLocation -Value $legacyRoot | Out-Null
        New-ItemProperty -LiteralPath $legacyReceipt -Name UninstallString -Value ('"' + $oldUninstaller + '"') | Out-Null
        [IO.Directory]::CreateDirectory((Split-Path -Parent $oldShortcut)) > $null
        $oldLink = $shell.CreateShortcut($oldShortcut)
        $oldLink.TargetPath = Join-Path $app 'CampusLink.exe'
        $oldLink.Save()
        $note = Join-Path $legacyRoot 'personal-note.txt'
        [IO.File]::WriteAllText($note, 'keep after migration')
        $p = InvokeTestSetup $app (Join-Path $test 'legacy-upgrade.log') -UiWorker -Upgrade -OmitExtras
        if ($p.ExitCode -ne 0 -or (Test-Path -LiteralPath $legacyReceipt) -or (Test-Path -LiteralPath $oldUninstaller) -or
            (Test-Path -LiteralPath $oldShortcut) -or !(Test-Path -LiteralPath $startShortcut) -or
            (Get-ItemPropertyValue -LiteralPath $personalReceipt -Name DisplayVersion) -ne $version -or
            (Get-Content -Raw -LiteralPath $note) -ne 'keep after migration') {
            throw 'Migration did not replace the legacy receipt and shortcut while preserving the original App location and unlisted data.'
        }
        RemoveTestInstall
        if ((Test-Path -LiteralPath (Join-Path $app 'CampusLink.exe')) -or (Test-Path -LiteralPath $startShortcut) -or
            !(Test-Path -LiteralPath $note)) { throw 'Uninstall after legacy migration did not preserve user data.' }
        Write-Host 'PASS original NSIS Setup migrates in place and remains uninstallable'
    } finally {
        if (Test-Path -LiteralPath $personalReceipt) { RemoveTestInstall }
        if (Test-Path -LiteralPath $legacyReceipt) {
            Remove-Item -LiteralPath $legacyReceipt
        }
        if (Test-Path -LiteralPath $oldShortcut) { Remove-Item -LiteralPath $oldShortcut }
    }
}
