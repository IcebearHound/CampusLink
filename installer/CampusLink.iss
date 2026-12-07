#if Ver < EncodeVer(6, 7, 3)
  #error Use Inno Setup 6.7.3 or newer.
#endif
#ifndef PayloadDir
  #error Build this installer with scripts/package-installer.ps1.
#endif

#define SetupId "867FCA6B-31DF-45E5-A079-6A612FE8DD1B"
#define UninstallKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\{" + SetupId + "}_is1"

[Setup]
AppId={{{#SetupId}}
AppName=CampusLink
AppVersion={#ReleaseVersion}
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
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
SetupMutex=Local\CampusLink.Setup
AppMutex=Local\CampusLink.Desktop
CloseApplications=no
RestartApplications=no
WizardStyle=modern dynamic windows11
WizardImageFile=sidebar.bmp
SetupIconFile=..\src\CampusLink.App\Assets\CampusLink.ico
OutputBaseFilename=CampusLink-{#ReleaseVersion}-win-x64-Setup
Compression=lzma2/fast
SolidCompression=yes

[Languages]
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
zh.LocationTitle=选择安装位置
en.LocationTitle=Choose where to install
zh.LocationSummary=01 安装位置  ·  02 安装程序  ·  03 开始使用
en.LocationSummary=01 Location  ·  02 Installation  ·  03 Get started
zh.LocationIntro=选择上级目录，安装程序会自动添加 CampusLink 子文件夹。
en.LocationIntro=Choose a parent folder. Setup adds a CampusLink subfolder automatically.
zh.ParentLabel=上级目录
en.ParentLabel=Parent folder
zh.DestinationLabel=最终安装位置
en.DestinationLabel=Final installation path
zh.BadPath=请输入可用的本地磁盘路径。
en.BadPath=Enter a path on an available local drive.
zh.Occupied=请选择新的或空的文件夹。安装程序不会覆盖现有文件或便携版。
en.Occupied=Choose a new or empty folder. Setup will not overwrite existing files or a portable copy.
zh.AlreadyInstalled=已安装 CampusLink。请在应用内检查更新；手动重装前请先从「已安装的应用」卸载。个人设置与接收文件会保留。
en.AlreadyInstalled=CampusLink is already installed. Check updates in the app. Uninstall before a manual reinstall; settings and received files are kept.
zh.Permissions=当前账户无法写入该位置。请选择可写的目录。
en.Permissions=This location is not writable. Choose a folder you can write to.
zh.NoUninstall=请先从系统托盘退出 CampusLink，等待更新结束后再卸载。
en.NoUninstall=Quit CampusLink from the tray and wait for any update to finish before uninstalling.
zh.UnsafeUninstall=卸载目录包含连接、重解析点或缺少清单。为保护文件，卸载已停止。
en.UnsafeUninstall=Uninstall stopped because its file inventory is missing or a managed path is linked elsewhere.
zh.OpenApplication=启动 CampusLink
en.OpenApplication=Launch CampusLink

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "{#Inventory}"; DestDir: "{code:MetadataDir}"; DestName: "payload-files.txt"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\CampusLink"; Filename: "{app}\CampusLink.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\CampusLink.exe"; Description: "{cm:OpenApplication}"; WorkingDir: "{app}"; Flags: postinstall nowait skipifsilent unchecked

[Code]
const
  Product = 'CampusLink';
  ReparsePoint = $400;
  InvalidAttributes = $FFFFFFFF;
  StartupRun = 'Software\Microsoft\Windows\CurrentVersion\Run';

var
  LocationPage: TInputDirWizardPage;
  PreviewPath: TNewStaticText;

function FileAttributes(Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function OpenDirectory(Path: String; Access, Share: Cardinal; Security: NativeInt;
  Disposition, Flags: Cardinal; Template: NativeInt): NativeInt;
  external 'CreateFileW@kernel32.dll stdcall';
function CloseHandle(Handle: NativeInt): Integer;
  external 'CloseHandle@kernel32.dll stdcall';

function DefaultParent: String;
begin
  if DirExists('D:\') then Result := 'D:\Program Files'
  else Result := ExpandConstant('{localappdata}\Programs');
end;

function RegisteredLocation: String;
var Location, Uninstaller: String;
begin
  Result := '';
  if RegQueryStringValue(HKCU, '{#UninstallKey}', 'InstallLocation', Location) and
    RegQueryStringValue(HKCU, '{#UninstallKey}', 'UninstallString', Uninstaller) and
    FileExists(RemoveQuotes(Uninstaller)) then
    Result := RemoveBackslashUnlessRoot(Location);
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

function ResolveLocation(const Parent: String): String;
var Path: String;
begin
  Result := '';
  Path := Trim(Parent);
  if not IsLocalPath(Path) then Exit;
  Path := RemoveBackslashUnlessRoot(ExpandFileName(Path));
  if not DirExists(ExtractFileDrive(Path) + '\') then Exit;
  if CompareText(ExtractFileName(Path), Product) = 0 then Result := Path
  else Result := AddBackslash(Path) + Product;
end;

procedure RefreshPreview(Sender: TObject);
var Path: String;
begin
  Path := ResolveLocation(LocationPage.Values[0]);
  WizardForm.NextButton.Enabled := Path <> '';
  if Path = '' then Path := CustomMessage('BadPath');
  PreviewPath.Caption := Path;
end;

procedure InitializeWizard;
var Caption: TNewStaticText;
begin
  LocationPage := CreateInputDirPage(wpWelcome, CustomMessage('LocationTitle'),
    CustomMessage('LocationSummary'), CustomMessage('LocationIntro'), False, '');
  LocationPage.Add(CustomMessage('ParentLabel'));
  LocationPage.Values[0] := DefaultParent;
  Caption := TNewStaticText.Create(WizardForm);
  Caption.Parent := LocationPage.Surface;
  Caption.Top := LocationPage.Edits[0].Top + LocationPage.Edits[0].Height + ScaleY(18);
  Caption.Width := LocationPage.SurfaceWidth;
  Caption.Caption := CustomMessage('DestinationLabel');
  PreviewPath := TNewStaticText.Create(WizardForm);
  PreviewPath.Parent := LocationPage.Surface;
  PreviewPath.AutoSize := False;
  PreviewPath.WordWrap := True;
  PreviewPath.Left := Caption.Left;
  PreviewPath.Top := Caption.Top + Caption.Height + ScaleY(6);
  PreviewPath.Width := LocationPage.SurfaceWidth;
  PreviewPath.Height := ScaleY(42);
  PreviewPath.Font.Style := [fsBold];
  LocationPage.Edits[0].OnChange := @RefreshPreview;
  RefreshPreview(WizardForm);
end;

function NextButtonClick(PageID: Integer): Boolean;
var Path: String;
begin
  Result := True;
  if (PageID <> LocationPage.ID) or WizardSilent then Exit;
  Path := ResolveLocation(LocationPage.Values[0]);
  Result := Path <> '';
  if Result then WizardForm.DirEdit.Text := Path;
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

function Writable(Path: String): Boolean;
var Parent: String; Handle: NativeInt; Access: Cardinal;
begin
  Result := False;
  Access := 2; { FILE_ADD_FILE }
  while not DirExists(Path) do
  begin
    Parent := ExtractFileDir(Path);
    if (Parent = '') or (CompareText(Parent, Path) = 0) then Exit;
    Path := Parent;
    Access := 4; { FILE_ADD_SUBDIRECTORY }
  end;
  Handle := OpenDirectory(Path, Access, 7, 0, 3, $02000000, 0);
  if Handle <> -1 then
  begin
    CloseHandle(Handle);
    Result := True;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var Destination, Sidecar: String;
begin
  Result := '';
  Destination := ExpandConstant('{app}');
  Sidecar := MetadataDir('');
  if RegisteredLocation <> '' then Result := CustomMessage('AlreadyInstalled')
  else if not ChainSafe(Destination) or not ChainSafe(Sidecar) or HasEntries(Destination) or HasEntries(Sidecar) then
    Result := CustomMessage('Occupied')
  else if not Writable(Destination) or not Writable(Sidecar) then Result := CustomMessage('Permissions');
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
var AppDir, Work, BaseList, Command: String; Owner: TArrayOfString;
begin
  if Step <> usUninstall then Exit;
  AppDir := ExpandConstant('{app}');
  Work := Workspace(AppDir);
  BaseList := AddBackslash(MetadataDir('')) + 'payload-files.txt';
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
