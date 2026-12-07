Unicode true
RequestExecutionLevel user
ManifestDPIAware true
SetCompressor /SOLID lzma

!include "MUI2.nsh"
!include "FileFunc.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!include "TextFunc.nsh"

Name "CampusLink ${VERSION}"
OutFile "${OUTPUT}"
InstallDir "$LOCALAPPDATA\Programs\CampusLink"
Icon "${PRODUCT_ICON}"
UninstallIcon "${PRODUCT_ICON}"
VIProductVersion "${VERSION}.0"
VIAddVersionKey /LANG=2052 "ProductName" "CampusLink"
VIAddVersionKey /LANG=2052 "ProductVersion" "${VERSION}"
VIAddVersionKey /LANG=2052 "FileDescription" "CampusLink Windows 安装程序"
VIAddVersionKey /LANG=2052 "FileVersion" "${VERSION}.0"
VIAddVersionKey /LANG=2052 "LegalCopyright" "CampusLink contributors"

!define ARP "Software\Microsoft\Windows\CurrentVersion\Uninstall\CampusLink"
!define RUN "Software\Microsoft\Windows\CurrentVersion\Run"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "安装 CampusLink"
!define MUI_WELCOMEPAGE_TEXT "在两台电脑间直传文件、共享剪贴板。$\r$\n$\r$\n仅为当前 Windows 用户安装，不需要管理员权限或另装 .NET。$\r$\n$\r$\n更新与回撤可在 CampusLink 的「设置 → 软件更新」中操作。"
!define MUI_FINISHPAGE_RUN "$INSTDIR\App\CampusLink.exe"
!define MUI_FINISHPAGE_RUN_TEXT "启动 CampusLink"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!define MUI_UNCONFIRMPAGE_TEXT_TOP "删除本安装的程序和快捷方式。设备配对、个人设置和接收文件仍会保留。"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Var PayloadRoot
Var InventoryHandle
Var RelativePath
Var InstalledLocation

; Reject any existing reparse point in an input path. This is also used while
; walking an uninstall inventory so cleanup never follows a junction.
!macro ChainGuard PREFIX
Function ${PREFIX}ChainSafe
  Exch $0
  Push $1
  Push $2
  Push $3
  StrCpy $2 "1"
  chain_loop:
    System::Call 'kernel32::GetFileAttributesW(w r0)i.r1'
    StrCmp $1 "-1" chain_up
    IntOp $1 $1 & 0x400
    IntCmp $1 0 chain_up
    StrCpy $2 "0"
    Goto chain_done
  chain_up:
    ${GetParent} "$0" $3
    StrCmp $3 "" chain_done
    StrCmp $3 $0 chain_done
    StrCpy $0 $3
    Goto chain_loop
  chain_done:
    StrCpy $0 $2
    Pop $3
    Pop $2
    Pop $1
    Exch $0
FunctionEnd
!macroend
!insertmacro ChainGuard ""
!insertmacro ChainGuard "un."

Function .onInit
  SetShellVarContext current
  SetRegView 64
  ${IfNot} ${RunningX64}
  ${OrIfNot} ${AtLeastWin10}
    IfSilent +2
    MessageBox MB_ICONSTOP "此安装包需要 64 位 Windows 10 或更新版本。"
    SetErrorLevel 2
    Abort
  ${EndIf}
  ReadRegStr $0 HKCU "${ARP}" "InstallLocation"
  StrCmp $0 "" fresh_install
  IfFileExists "$0\Uninstall.exe" 0 fresh_install
    IfSilent +2
    MessageBox MB_ICONINFORMATION "已安装 CampusLink。请从应用内「设置 → 软件更新」升级；需要重装时请先卸载。"
    SetErrorLevel 3
    Abort
  fresh_install:
FunctionEnd

Function CheckDestination
  StrCpy $0 $INSTDIR
  System::Call 'kernel32::GetFullPathNameW(w r0,i 1024,w .r1,p 0)i.r2'
  IntCmp $2 0 target_bad target_bad
  IntCmp $2 1024 target_bad +1 target_bad
  StrCpy $INSTDIR $1
  ${GetParent} "$INSTDIR" $0
  StrCmp $0 "" target_bad
  Push "$INSTDIR"
  Call ChainSafe
  Pop $0
  StrCmp $0 "1" 0 target_bad
  ClearErrors
  FindFirst $0 $1 "$INSTDIR\*"
  IfErrors target_ok
  target_loop:
    StrCmp $1 "." target_continue
    StrCmp $1 ".." target_continue
    StrCmp $1 "" target_close
    FindClose $0
    Goto target_bad
  target_continue:
    ClearErrors
    FindNext $0 $1
    IfErrors target_close
    Goto target_loop
  target_close:
    FindClose $0
  target_ok:
    Push "1"
    Return
  target_bad:
    Push "0"
FunctionEnd

Section "CampusLink"
  Call CheckDestination
  Pop $0
  StrCmp $0 "1" ready
    IfSilent +2
    MessageBox MB_ICONSTOP "请选择一个新的或空的独立安装文件夹。安装程序不会覆盖那里已有的文件。"
    SetErrorLevel 4
    Abort
  ready:
  SetOutPath "$INSTDIR\App"
  File /r "${PAYLOAD}\*"
  SetOutPath "$INSTDIR"
  File /oname=payload-files.txt "${INVENTORY}"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateDirectory "$SMPROGRAMS\CampusLink"
  CreateShortcut "$SMPROGRAMS\CampusLink\CampusLink.lnk" "$INSTDIR\App\CampusLink.exe" "" "$INSTDIR\App\CampusLink.exe" 0
  WriteRegStr HKCU "${ARP}" "DisplayName" "CampusLink"
  WriteRegStr HKCU "${ARP}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${ARP}" "Publisher" "CampusLink"
  WriteRegStr HKCU "${ARP}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${ARP}" "DisplayIcon" "$INSTDIR\App\CampusLink.exe"
  WriteRegStr HKCU "${ARP}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${ARP}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegStr HKCU "${ARP}" "URLInfoAbout" "https://github.com/IcebearHound/CampusLink"
  WriteRegDWORD HKCU "${ARP}" "NoModify" 1
  WriteRegDWORD HKCU "${ARP}" "NoRepair" 1
SectionEnd

Function un.onInit
  SetShellVarContext current
  SetRegView 64
  ReadRegStr $InstalledLocation HKCU "${ARP}" "InstallLocation"
  GetFullPathName $INSTDIR "$INSTDIR"
  StrCmp $InstalledLocation $INSTDIR 0 cannot_uninstall
  Push "$INSTDIR"
  Call un.ChainSafe
  Pop $0
  StrCmp $0 "1" 0 cannot_uninstall
  IfFileExists "$INSTDIR\.App.campuslink\pending.json" cannot_uninstall
  System::Call 'kernel32::OpenMutexW(i 0x100000,i 0,w "Local\CampusLink.Desktop")p.r0'
  StrCmp $0 "0" un_ready
    System::Call 'kernel32::CloseHandle(p r0)i.r1'
  cannot_uninstall:
    IfSilent +2
    MessageBox MB_ICONSTOP "请先从系统托盘退出 CampusLink，等待正在进行的更新结束，再从 Windows「已安装的应用」卸载。"
    SetErrorLevel 5
    Abort
  un_ready:
FunctionEnd

; Remove only listed files; never delete an arbitrary directory tree.
Function un.RemoveRelative
  StrLen $0 $RelativePath
  IntCmp $0 0 rel_end
  IntCmp $0 240 rel_chars rel_chars rel_end
  rel_chars:
    StrCpy $1 $RelativePath 1
    StrCmp $1 "\" rel_end
    StrCpy $2 0
  rel_loop:
    StrCpy $1 $RelativePath 1 $2
    StrCmp $1 "" rel_resolve
    StrCmp $1 "*" rel_end
    StrCmp $1 "?" rel_end
    StrCmp $1 ":" rel_end
    StrCmp $1 "/" rel_end
    StrCmp $1 "$\"" rel_end
    IntOp $2 $2 + 1
    Goto rel_loop
  rel_resolve:
    StrCmp $RelativePath ".campuslink-files.txt" rel_end
    StrCpy $0 "$PayloadRoot\$RelativePath"
    GetFullPathName $1 "$0"
    StrCmp $1 $0 0 rel_end
    Push "$0"
    Call un.ChainSafe
    Pop $1
    StrCmp $1 "1" 0 rel_end
    Delete "$0"
    ${GetParent} "$0" $1
  rel_prune:
    StrCmp $1 $PayloadRoot rel_end
    StrCmp $1 "" rel_end
    RMDir "$1"
    ${GetParent} "$1" $2
    StrCpy $1 $2
    Goto rel_prune
  rel_end:
FunctionEnd

Function un.RemovePayload
  Push "$PayloadRoot"
  Call un.ChainSafe
  Pop $0
  StrCmp $0 "1" 0 payload_done
  IfFileExists "$PayloadRoot\.campuslink-install.json" 0 payload_done
  StrCpy $3 "$PayloadRoot\.campuslink-files.txt"
  IfFileExists "$3" payload_list_selected
  StrCpy $3 "$INSTDIR\payload-files.txt"
  payload_list_selected:
    Push "$3"
    Call un.ChainSafe
    Pop $0
    StrCmp $0 "1" 0 payload_done
    ClearErrors
    FileOpen $InventoryHandle "$3" r
    IfErrors payload_done
    StrCpy $4 "0"
  payload_read:
    ClearErrors
    FileRead $InventoryHandle $RelativePath
    IfErrors payload_close
    ${un.TrimNewLines} "$RelativePath" $RelativePath
    Call un.RemoveRelative
    IntOp $4 $4 + 1
    IntCmp $4 5000 payload_close payload_read payload_close
  payload_close:
    FileClose $InventoryHandle
    Push "$PayloadRoot\.campuslink-files.txt"
    Call un.ChainSafe
    Pop $0
    StrCmp $0 "1" 0 payload_prune
    Delete "$PayloadRoot\.campuslink-files.txt"
  payload_prune:
    RMDir "$PayloadRoot"
  payload_done:
FunctionEnd

Section "Uninstall"
  StrCpy $PayloadRoot "$INSTDIR\App"
  Call un.RemovePayload
  Push "$INSTDIR\.App.campuslink\installation.txt"
  Call un.ChainSafe
  Pop $0
  StrCmp $0 "1" 0 remove_integration
  ClearErrors
  FileOpen $0 "$INSTDIR\.App.campuslink\installation.txt" r
  IfErrors remove_integration
  FileRead $0 $1
  FileClose $0
  StrCmp $1 "$INSTDIR\App" 0 remove_integration
  StrCpy $PayloadRoot "$INSTDIR\.App.campuslink\previous"
  Call un.RemovePayload
  Delete "$INSTDIR\.App.campuslink\installation.txt"
  Delete "$INSTDIR\.App.campuslink\update.lock"
  RMDir "$INSTDIR\.App.campuslink"
  remove_integration:
  ReadRegStr $0 HKCU "${RUN}" "CampusLink"
  StrCmp $0 '"$INSTDIR\App\CampusLink.exe" --tray' 0 remove_shortcuts
  DeleteRegValue HKCU "${RUN}" "CampusLink"
  remove_shortcuts:
  Delete "$SMPROGRAMS\CampusLink\CampusLink.lnk"
  RMDir "$SMPROGRAMS\CampusLink"
  DeleteRegKey HKCU "${ARP}"
  Delete "$INSTDIR\payload-files.txt"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
