#if Ver < EncodeVer(6, 7, 3)
  #error Use Inno Setup 6.7.3 or newer.
#endif
#ifndef PayloadDir
  #error Build this installer with scripts/package-installer.ps1.
#endif

#define SetupId "867FCA6B-31DF-45E5-A079-6A612FE8DD1B"
#define UninstallKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\{" + SetupId + "}_is1"
#define LegacyUninstallKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\CampusLink"

[Setup]
AppId={{{#SetupId}}
AppName=CampusLink
AppVersion={#ReleaseVersion}
VersionInfoVersion={#ReleaseVersion}.0
VersionInfoTextVersion={#ReleaseVersion}
AppPublisher=IcebearHound
AppPublisherURL=https://github.com/IcebearHound/CampusLink
AppSupportURL=https://github.com/IcebearHound/CampusLink/issues
AppUpdatesURL=https://github.com/IcebearHound/CampusLink/releases
DefaultDirName={code:DefaultInstallDir}
UninstallFilesDir={code:MetadataDir}
UninstallDisplayIcon={app}\CampusLink.exe
DisableWelcomePage=yes
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableStartupPrompt=yes
AppendDefaultDirName=no
ShowLanguageDialog=no
UsePreviousAppDir=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.14393
CloseApplications=no
RestartApplications=no
SetupIconFile=..\src\CampusLink.App\Assets\CampusLink.ico
OutputBaseFilename=CampusLink-{#ReleaseVersion}-win-x64-Setup
Compression=lzma2/fast
SolidCompression=yes

[Languages]
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
zh.StartFailed=未能打开 CampusLink 安装界面。
en.StartFailed=Could not open the CampusLink setup window.
zh.SetupActive=CampusLink 安装程序已在运行，请返回已有窗口。
en.SetupActive=CampusLink Setup is already running. Return to the existing installer.
zh.Occupied=请选择新的或空的文件夹。安装程序不会覆盖现有文件或便携版。
en.Occupied=Choose a new or empty folder. Setup will not overwrite existing files or a portable copy.
zh.AlreadyInstalled=已安装 CampusLink。只能在原安装位置更新。
en.AlreadyInstalled=CampusLink is already installed. Updates must use the original installation path.
zh.VersionBlocked=当前版本不低于此安装包，或无法读取当前版本。请使用更新的安装包。
en.VersionBlocked=The installed version is not older than this package, or its version could not be read. Use a newer package.
zh.ScopeMismatch=请以原安装范围更新 CampusLink。所有用户安装需要管理员授权。
en.ScopeMismatch=Update CampusLink in its original install scope. All-users installations need administrator approval.
zh.InstallChanged=已有安装的位置或状态已变化。请关闭安装程序，再打开一次。
en.InstallChanged=The existing installation has changed. Close and reopen Setup.
zh.UnsafeUpgrade=程序文件或更新目录包含链接，或者安装清单不可读。为保护文件，更新已停止。
en.UnsafeUpgrade=Setup stopped because a managed path is linked elsewhere or its file inventory could not be read.
zh.PendingUpdate=另一次更新尚未完成。请先打开现有 CampusLink 并让更新完成，再运行安装包。
en.PendingUpdate=Another update has not finished. Open the installed CampusLink and let it finish before running Setup again.
zh.Permissions=当前账户无法写入该位置。请选择可写的目录。
en.Permissions=This location is not writable. Choose a folder you can write to.
zh.Unwritable=无法写入所选目录。请确认磁盘可写并检查安装路径。
en.Unwritable=The selected location cannot be written to. Check the drive and installation path.
zh.DesktopIcon=创建桌面快捷方式
en.DesktopIcon=Create a desktop shortcut
zh.StartAtLogin=登录 Windows 时在托盘启动
en.StartAtLogin=Start in the tray at Windows sign-in
zh.Running=请从系统托盘退出正在运行的 CampusLink，然后重试。
en.Running=Quit CampusLink from the system tray, then try again.
zh.NoUninstall=请先从系统托盘退出 CampusLink，等待更新结束后再卸载。
en.NoUninstall=Quit CampusLink from the tray and wait for any update to finish before uninstalling.
zh.UnsafeUninstall=卸载目录包含连接、重解析点或缺少清单。为保护文件，卸载已停止。
en.UnsafeUninstall=Uninstall stopped because its file inventory is missing or a managed path is linked elsewhere.

[Files]
Source: "{#UiDir}\CampusLink.SetupUi.exe"; Flags: dontcopy nocompression
Source: "{#UiDir}\CampusLink.SetupUi.exe.config"; Flags: dontcopy nocompression
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
; Keep the privileged updater outside the replaceable program directory.
Source: "{#PayloadDir}\*"; DestDir: "{code:MetadataDir}\maintenance"; Flags: ignoreversion recursesubdirs; Check: IsAdminInstallMode
Source: "{#Inventory}"; DestDir: "{code:MetadataDir}"; DestName: "payload-files.txt"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\CampusLink"; Filename: "{app}\CampusLink.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\CampusLink.ico"; AppUserModelID: "CampusLink.Workbench"
Name: "{autodesktop}\CampusLink"; Filename: "{app}\CampusLink.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\CampusLink.ico"; AppUserModelID: "CampusLink.Workbench"; Tasks: desktopicon; Check: DesktopShortcutAvailable

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopIcon}"
Name: "startup"; Description: "{cm:StartAtLogin}"

[Code]
const
  Product = 'CampusLink';
  ReparsePoint = $400;
  InvalidAttributes = $FFFFFFFF;
  StartupRun = 'Software\Microsoft\Windows\CurrentVersion\Run';

var
  Upgrading: Boolean;
  LegacyRoot: String;
  Incoming, PreviousFiles, PreviousMaintenanceFiles: TStringList;

function FileAttributes(Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function OpenDirectory(Path: String; Access, Share: Cardinal; Security: NativeInt;
  Disposition, Flags: Cardinal; Template: NativeInt): NativeInt;
  external 'CreateFileW@kernel32.dll stdcall';
function CloseHandle(Handle: NativeInt): Integer;
  external 'CloseHandle@kernel32.dll stdcall';
function CreateSetupMutex(Attributes: NativeInt; InitialOwner: Integer; Name: String): NativeInt;
  external 'CreateMutexW@kernel32.dll stdcall';

function DesktopShortcutAvailable: Boolean;
begin
  Result := not Upgrading and not FileExists(ExpandConstant('{autodesktop}\CampusLink.lnk'));
end;

function InteractiveBackend: Boolean;
begin
  Result := ExpandConstant('{param:CLINTERACTIVE|}') = 'yes';
end;

function DefaultParent: String;
begin
  if DirExists('D:\') then Result := 'D:\Program Files'
  else Result := ExpandConstant('{localappdata}\Programs');
end;

function RegisteredAt(const Root: Integer): String;
var Location, Uninstaller: String;
begin
  Result := '';
  if RegQueryStringValue(Root, '{#UninstallKey}', 'InstallLocation', Location) and
    RegQueryStringValue(Root, '{#UninstallKey}', 'UninstallString', Uninstaller) and
    FileExists(RemoveQuotes(Uninstaller)) then
    Result := RemoveBackslashUnlessRoot(Location);
end;

function LegacyLocation: String;
var Location, Uninstaller: String;
begin
  Result := '';
  if RegQueryStringValue(HKCU64, '{#LegacyUninstallKey}', 'InstallLocation', Location) and
    (Location <> '') and RegQueryStringValue(HKCU64, '{#LegacyUninstallKey}', 'UninstallString', Uninstaller) and
    (CompareText(RemoveQuotes(Uninstaller), AddBackslash(Location) + 'Uninstall.exe') = 0) and
    FileExists(RemoveQuotes(Uninstaller)) then Result := RemoveBackslashUnlessRoot(Location);
end;

function RegisteredLocation: String;
var Legacy: String;
begin
  Result := RegisteredAt(HKLM64);
  if Result = '' then Result := RegisteredAt(HKCU);
  if Result = '' then
  begin
    Legacy := LegacyLocation;
    if Legacy <> '' then Result := AddBackslash(Legacy) + 'App';
  end;
end;

function InstalledVersion(const Folder: String): String;
begin
  Result := '';
  if Folder <> '' then GetVersionNumbersString(AddBackslash(Folder) + 'CampusLink.exe', Result);
end;

function ReserveSetup(const Role: String): Boolean;
var Handle: NativeInt; ErrorCode: Integer;
begin
  Handle := CreateSetupMutex(0, 0, 'Local\CampusLink.Setup.{#SetupId}.' + Role);
  ErrorCode := DLLGetLastError;
  Result := (Handle <> 0) and (ErrorCode <> 183);
  if Result then Exit; { The process retains the reservation until exit. }
  if Handle <> 0 then CloseHandle(Handle);
  SuppressibleMsgBox(CustomMessage('SetupActive'), mbError, MB_OK, IDOK);
end;

function QuoteArgument(Value: String): String;
begin
  if (Length(Value) > 0) and (Value[Length(Value)] = '\') then Value := Value + '\';
  Result := '"' + Value + '"';
end;

function InitializeSetup: Boolean;
var Args, TempDir, Location, Scope: String; ExitCode: Integer;
begin
  Result := False;
  { The frontend holds Entry while the separate silent worker holds Install. }
  if not (WizardSilent and InteractiveBackend) then
    if not ReserveSetup('Entry') then Exit;
  if WizardSilent then
  begin
    Result := ReserveSetup('Install');
    Exit;
  end;

  ExtractTemporaryFile('CampusLink.SetupUi.exe');
  ExtractTemporaryFile('CampusLink.SetupUi.exe.config');
  TempDir := ExpandConstant('{tmp}');
  Location := RegisteredLocation;
  if RegisteredAt(HKLM64) <> '' then Scope := 'machine' else Scope := 'user';
  Args := QuoteArgument(ExpandConstant('{srcexe}')) + ' ' + ActiveLanguage + ' ' +
    QuoteArgument(DefaultParent) + ' ' + QuoteArgument(Location) + ' ' +
    QuoteArgument(InstalledVersion(Location)) + ' ' + Scope;
  if not Exec(AddBackslash(TempDir) + 'CampusLink.SetupUi.exe', Args, TempDir,
    SW_SHOWNORMAL, ewWaitUntilTerminated, ExitCode) or (ExitCode <> 0) then
    MsgBox(CustomMessage('StartFailed'), mbError, MB_OK);
end;

function DefaultInstallDir(Param: String): String;
begin
  Result := RegisteredLocation;
  if Result = '' then Result := AddBackslash(DefaultParent) + Product;
end;

function MetadataDir(Param: String): String;
var AppDir: String;
begin
  AppDir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  Result := AddBackslash(ExtractFileDir(AppDir)) + '.' + ExtractFileName(AppDir) + '.setup';
end;

function IsLocalPath(const Path: String): Boolean;
begin
  Result := (Length(Path) >= 3) and (Copy(Path, 2, 2) = ':\') and (Pos('"', Path) = 0);
end;

function ChainSafe(Path: String): Boolean;
var Parent: String; A: Cardinal;
begin
  Result := False;
  if not IsLocalPath(Path) then Exit;
  while Path <> '' do
  begin
    A := FileAttributes(Path);
    if (A <> InvalidAttributes) and ((A and ReparsePoint) <> 0) then Exit;
    Parent := ExtractFileDir(Path);
    if (Parent = '') or (CompareText(Path, Parent) = 0) then Break;
    Path := Parent;
  end;
  Result := True;
end;

function HasEntries(const Folder: String): Boolean;
var F: TFindRec;
begin
  Result := False;
  if not FindFirst(AddBackslash(Folder) + '*', F) then Exit;
  try
    repeat
      if (F.Name <> '.') and (F.Name <> '..') then
      begin
        Result := True;
        Exit;
      end;
    until not FindNext(F);
  finally
    FindClose(F);
  end;
end;

function WriteAccessError(Path: String): Integer;
var Parent: String; Handle: NativeInt; Access: Cardinal;
begin
  Result := 3; { ERROR_PATH_NOT_FOUND }
  Access := 6; { FILE_ADD_FILE | FILE_ADD_SUBDIRECTORY }
  while not DirExists(Path) do
  begin
    Parent := ExtractFileDir(Path);
    if (Parent = '') or (CompareText(Parent, Path) = 0) then Exit;
    Path := Parent;
    Access := 4; { FILE_ADD_SUBDIRECTORY }
  end;
  Handle := OpenDirectory(Path, Access, 7, 0, 3, $02000000, 0);
  Result := DLLGetLastError;
  if Handle <> -1 then
  begin
    CloseHandle(Handle);
    Result := 0;
  end;
end;

function CleanupFile(const Folder, Relative: String): String;
var Candidate: String;
begin
  Result := '';
  if (Relative = '') or (Length(Relative) > 240) or (Copy(Relative, 1, 1) = '\') or
    (Pos(':', Relative) > 0) or (Pos('/', Relative) > 0) or (Pos('*', Relative) > 0) or
    (Pos('?', Relative) > 0) or (Pos('"', Relative) > 0) then Exit;
  Candidate := AddBackslash(Folder) + Relative;
  if (CompareText(ExpandFileName(Candidate), Candidate) = 0) and ChainSafe(Candidate) then
    Result := Candidate;
end;

function Workspace(const AppDir: String): String;
begin
  Result := AddBackslash(ExtractFileDir(AppDir)) + '.' + ExtractFileName(AppDir) + '.campuslink';
end;

function SafeInventory(const Folder: String; Files: TStringList): Boolean;
var I: Integer;
begin
  Result := False;
  if not ChainSafe(Folder) or (Files.Count = 0) or (Files.Count > 5000) then Exit;
  for I := 0 to Files.Count - 1 do
    if CleanupFile(Folder, Files[I]) = '' then Exit;
  Result := True;
end;

function ReadPrevious(const Folder, Baseline: String; Files: TStringList): Boolean;
var List: String;
begin
  List := AddBackslash(Folder) + '.campuslink-files.txt';
  if not FileExists(List) then List := Baseline;
  Result := False;
  if not ChainSafe(List) or not FileExists(List) then Exit;
  try
    Files.LoadFromFile(List);
    Result := SafeInventory(Folder, Files);
  except
    Log('Could not read installed inventory: ' + List);
  end;
end;

function UpgradePreflight(const Destination, Sidecar: String): String;
var Baseline, Broker: String;
begin
  Result := 'UnsafeUpgrade';
  Baseline := AddBackslash(Sidecar) + 'payload-files.txt';
  if LegacyRoot <> '' then
  begin
    Baseline := AddBackslash(LegacyRoot) + 'payload-files.txt';
    if HasEntries(Sidecar) or not ChainSafe(AddBackslash(LegacyRoot) + 'Uninstall.exe') then Exit;
  end;
  if not ChainSafe(AddBackslash(Sidecar) + 'payload-files.txt') or
    not ChainSafe(AddBackslash(Workspace(Destination)) + 'pending.json') then Exit;
  if FileExists(AddBackslash(Workspace(Destination)) + 'pending.json') then
  begin
    Result := 'PendingUpdate';
    Exit;
  end;

  ExtractTemporaryFile('payload-files.txt');
  Incoming.LoadFromFile(ExpandConstant('{tmp}\payload-files.txt'));
  if not SafeInventory(Destination, Incoming) or not ReadPrevious(Destination, Baseline, PreviousFiles) then Exit;
  if IsAdminInstallMode then
  begin
    Broker := AddBackslash(Sidecar) + 'maintenance';
    if not SafeInventory(Broker, Incoming) then Exit;
    if DirExists(Broker) and not ReadPrevious(Broker, Baseline, PreviousMaintenanceFiles) then Exit;
  end;
  Result := '';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var Destination, Sidecar, Existing, Code, VersionText: String;
    AppError, MetadataError: Integer; Current, Target: Int64; Machine: Boolean;
begin
  Result := '';
  Destination := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  Sidecar := MetadataDir('');
  Existing := RegisteredLocation;
  Machine := RegisteredAt(HKLM64) <> '';
  LegacyRoot := '';
  Upgrading := False;
  Code := '';
  if Existing <> '' then
  begin
    if CompareText(Destination, Existing) <> 0 then Code := 'AlreadyInstalled'
    else if Machine <> IsAdminInstallMode then Code := 'ScopeMismatch'
    else
    begin
      VersionText := InstalledVersion(Existing);
      if not StrToVersion(VersionText, Current) or not StrToVersion('{#ReleaseVersion}.0', Target) or
        (ComparePackedVersion(Current, Target) >= 0) then Code := 'VersionBlocked'
      else Upgrading := True;
    end;
  end
  else if ExpandConstant('{param:CLUPGRADE|}') = 'yes' then Code := 'InstallChanged';

  if Code = '' then
  begin
    if CheckForMutexes('Local\CampusLink.Desktop') then Code := 'Running'
    else if not ChainSafe(Destination) or not ChainSafe(Sidecar) or
      (ExtractFileName(Destination) = '') or (CompareText(ExpandFileName(Destination), Destination) <> 0) or
      (not Upgrading and (HasEntries(Destination) or HasEntries(Sidecar))) then Code := 'Occupied'
    else if Upgrading then
    begin
      if not Machine and (RegisteredAt(HKCU) = '') then LegacyRoot := LegacyLocation;
      if not Assigned(Incoming) then Incoming := TStringList.Create;
      if not Assigned(PreviousFiles) then PreviousFiles := TStringList.Create;
      if not Assigned(PreviousMaintenanceFiles) then PreviousMaintenanceFiles := TStringList.Create;
      Code := UpgradePreflight(Destination, Sidecar);
    end;
  end;

  if Code = '' then
  begin
    AppError := WriteAccessError(Destination);
    MetadataError := WriteAccessError(Sidecar);
    if ((AppError <> 0) and (AppError <> 5) and (AppError <> 1314)) or
       ((MetadataError <> 0) and (MetadataError <> 5) and (MetadataError <> 1314)) then Code := 'Unwritable'
    else if (AppError <> 0) or (MetadataError <> 0) then Code := 'Permissions';
  end;
  if Code <> '' then
  begin
    Log('CampusLink setup preflight: ' + Code);
    Result := CustomMessage(Code);
  end;
end;

procedure RemoveSuperseded(const Folder: String; Files: TStringList);
var I: Integer; Candidate, Parent: String;
begin
  { Only remove files listed in the prior inventory but not in the new payload. }
  for I := 0 to Files.Count - 1 do
    if Incoming.IndexOf(Files[I]) < 0 then
    begin
      Candidate := CleanupFile(Folder, Files[I]);
      if (Candidate = '') or not FileExists(Candidate) then Continue;
      if not DeleteFile(Candidate) then
      begin
        Log('Could not remove superseded file: ' + Candidate);
        Continue;
      end;
      Parent := ExtractFileDir(Candidate);
      while (Parent <> '') and (CompareText(Parent, Folder) <> 0) do
      begin
        RemoveDir(Parent);
        Parent := ExtractFileDir(Parent);
      end;
    end;
end;

procedure CurStepChanged(Step: TSetupStep);
var OldShortcut, Broker: String; SyncExit: Integer; PayloadVersion, SyncVersion: Int64;
begin
  if Step <> ssPostInstall then Exit;
  Broker := AddBackslash(MetadataDir('')) + 'maintenance';
  if Upgrading then
  begin
    RemoveSuperseded(ExpandConstant('{app}'), PreviousFiles);
    if IsAdminInstallMode then
      RemoveSuperseded(Broker, PreviousMaintenanceFiles);
    if LegacyRoot <> '' then
    begin
      { The NSIS edition used <root>\App. Keep the same executable path and retire
        its registration only after the new Inno installation is ready. }
      if RegDeleteKeyIncludingSubkeys(HKCU64, '{#LegacyUninstallKey}') then
      begin
        DeleteFile(AddBackslash(LegacyRoot) + 'Uninstall.exe');
        if ChainSafe(AddBackslash(LegacyRoot) + 'payload-files.txt') then
          DeleteFile(AddBackslash(LegacyRoot) + 'payload-files.txt');
        OldShortcut := ExpandConstant('{userprograms}\CampusLink\CampusLink.lnk');
        if ChainSafe(OldShortcut) then
        begin
          DeleteFile(OldShortcut);
          RemoveDir(ExtractFileDir(OldShortcut));
        end;
      end
      else Log('Could not retire the legacy CampusLink registration.');
    end;
  end
  else if not IsAdminInstallMode and not InteractiveBackend and WizardIsTaskSelected('startup') then
    if not RegValueExists(HKCU, StartupRun, Product) then
      if not RegWriteStringValue(HKCU, StartupRun, Product, '"' + ExpandConstant('{app}\CampusLink.exe') + '" --tray') then
        Log('Could not register CampusLink at Windows sign-in for this user.');
  { Only the protected broker knows this role. Repackaged legacy releases
    would otherwise start an elevated desktop for an unknown command. }
  if IsAdminInstallMode and StrToVersion('{#ReleaseVersion}.0', PayloadVersion) and
    StrToVersion('2.1.7.0', SyncVersion) and (ComparePackedVersion(PayloadVersion, SyncVersion) >= 0) then
    if not Exec(AddBackslash(Broker) + 'CampusLink.exe', '--sync-installed-input',
      Broker, SW_HIDE, ewWaitUntilTerminated, SyncExit) or (SyncExit <> 0) then
      Log('Administrator input will retry on the next CampusLink launch.');
end;

procedure DeinitializeSetup;
begin
  if Assigned(Incoming) then Incoming.Free;
  if Assigned(PreviousFiles) then PreviousFiles.Free;
  if Assigned(PreviousMaintenanceFiles) then PreviousMaintenanceFiles.Free;
end;

function InitializeUninstall: Boolean;
var AppDir, BaseList: String; Files: TArrayOfString; I: Integer;
begin
  Result := False;
  AppDir := ExpandConstant('{app}');
  if CheckForMutexes('Local\CampusLink.Desktop') or FileExists(AddBackslash(Workspace(AppDir)) + 'pending.json') then
  begin
    SuppressibleMsgBox(CustomMessage('NoUninstall'), mbError, MB_OK, IDOK);
    Exit;
  end;
  BaseList := AddBackslash(MetadataDir('')) + 'payload-files.txt';
  if not ChainSafe(AppDir) or not ChainSafe(BaseList) or not LoadStringsFromFile(BaseList, Files) then
  begin
    SuppressibleMsgBox(CustomMessage('UnsafeUninstall'), mbError, MB_OK, IDOK);
    Exit;
  end;
  for I := 0 to GetArrayLength(Files) - 1 do
    if (Files[I] <> '') and (CleanupFile(AppDir, Files[I]) = '') then
    begin
      SuppressibleMsgBox(CustomMessage('UnsafeUninstall'), mbError, MB_OK, IDOK);
      Exit;
    end;
  Result := True;
end;

procedure CleanManagedFiles(const Folder, Baseline: String);
var List, Candidate, Parent: String; Files: TArrayOfString; I: Integer;
begin
  if not ChainSafe(Folder) or not FileExists(AddBackslash(Folder) + '.campuslink-install.json') then Exit;
  List := AddBackslash(Folder) + '.campuslink-files.txt';
  if not FileExists(List) then List := Baseline;
  if not ChainSafe(List) or not LoadStringsFromFile(List, Files) or (GetArrayLength(Files) > 5000) then Exit;
  for I := 0 to GetArrayLength(Files) - 1 do
  begin
    Candidate := CleanupFile(Folder, Files[I]);
    if (Candidate = '') or not FileExists(Candidate) then Continue;
    DeleteFile(Candidate);
    Parent := ExtractFileDir(Candidate);
    while (Parent <> '') and (CompareText(Parent, Folder) <> 0) do
    begin
      RemoveDir(Parent);
      Parent := ExtractFileDir(Parent);
    end;
  end;
  RemoveDir(Folder);
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var AppDir, Work, BaseList, Command, ShellHelper: String; Owner: TArrayOfString; ShellExitCode: Integer;
begin
  if Step <> usUninstall then Exit;
  AppDir := ExpandConstant('{app}');
  Work := Workspace(AppDir);
  BaseList := AddBackslash(MetadataDir('')) + 'payload-files.txt';
  { The installed machine helper remains compatible after a rollback. Never
    start the replaced app with the elevated uninstaller's privileges. }
  if IsAdminInstallMode then ShellHelper := AddBackslash(MetadataDir('')) + 'maintenance\CampusLink.exe'
  else ShellHelper := AddBackslash(AppDir) + 'CampusLink.exe';
  if FileExists(ShellHelper) then
    if not Exec(ShellHelper, '--remove-workspace-entry', ExtractFileDir(ShellHelper),
      SW_HIDE, ewWaitUntilTerminated, ShellExitCode) or (ShellExitCode <> 0) then
      Log('CampusLink workspace shortcut could not be removed for this account.');
  CleanManagedFiles(AppDir, BaseList);
  if ChainSafe(AddBackslash(Work) + 'installation.txt') and
    LoadStringsFromFile(AddBackslash(Work) + 'installation.txt', Owner) and
    (GetArrayLength(Owner) = 1) then
    if CompareText(Owner[0], AppDir) = 0 then
    begin
      CleanManagedFiles(AddBackslash(Work) + 'previous', BaseList);
      DeleteFile(AddBackslash(Work) + 'installation.txt');
      DeleteFile(AddBackslash(Work) + 'update.lock');
      RemoveDir(Work);
    end;
  if RegQueryStringValue(HKCU, StartupRun, Product, Command) and
    (CompareText(Command, '"' + AddBackslash(AppDir) + 'CampusLink.exe" --tray') = 0) then
    RegDeleteValue(HKCU, StartupRun, Product);
end;
