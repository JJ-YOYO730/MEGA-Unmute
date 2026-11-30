; -*- coding: utf-8 -*-
Unicode true
RequestExecutionLevel user
ManifestDPIAware true
CRCCheck force
SetCompressor /SOLID lzma
SetCompressorDictSize 32
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!include "Sections.nsh"

!ifndef RELEASE_VERSION
  !error "Compile with scripts/publish.ps1."
!endif
!define APP_ID "MeetingAudioAgent.84052ead-cd21-481b-a9e0-9e0df58c80d7"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\MeetingAudioAgent"
!define APP_NAME "Unmute"
; The old display name is used only to find 0.16.0 and earlier shell links.
!define LEGACY_APP_NAME "录音助理"
!define APP_EXE "MeetingAudioAgent.App.exe"
Name "${APP_NAME}"
OutFile "${OUTPUT_FILE}"
SetFont "Segoe UI" 9
!ifdef UPGRADE_FIXTURE_ROOT
  ; The upgrade test compiles its own installer. It uses a private registry hive
  ; and sandbox shell directories. The release has no test switch.
  InstallDir "${UPGRADE_FIXTURE_ROOT}\LocalAppData\Programs\MeetingAudioAgent"
  !define PROGRAMS_DIR "${UPGRADE_FIXTURE_ROOT}\Start Menu\Programs"
  !define DESKTOP_DIR "${UPGRADE_FIXTURE_ROOT}\Desktop"
  !define FIXTURE_HIVE "${UPGRADE_FIXTURE_ROOT}\profile.hiv"
!else
  InstallDir "$LOCALAPPDATA\Programs\MeetingAudioAgent"
  !define PROGRAMS_DIR "$SMPROGRAMS"
  !define DESKTOP_DIR "$DESKTOP"
!endif
BrandingText "${APP_NAME} ${RELEASE_VERSION}"
VIProductVersion "${PRODUCT_VERSION}"
VIAddVersionKey /LANG=2052 "ProductName" "${APP_NAME}"
VIAddVersionKey /LANG=2052 "FileDescription" "${APP_NAME} 安装程序"
VIAddVersionKey /LANG=2052 "FileVersion" "${RELEASE_VERSION}"
VIAddVersionKey /LANG=2052 "ProductVersion" "${RELEASE_VERSION}"
VIAddVersionKey /LANG=2052 "LegalCopyright" "MeetingAudioAgent contributors"
ShowInstDetails show
ShowUninstDetails show
Var ExtractOnly
Var ExistingMode
Var UpgradeDirectory
Var FailedWrites
Var FailedDeletes

!define MUI_ABORTWARNING
!define MUI_ICON "${__FILEDIR__}\..\src\MeetingAudioAgent.App\Resources\AppIcon.ico"
!define MUI_UNICON "${MUI_ICON}"
!define MUI_BGCOLOR "FFFFFF"
!define MUI_TEXTCOLOR "1F2329"
!define MUI_WELCOMEFINISHPAGE_BITMAP "${__FILEDIR__}\branding\welcome.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "${MUI_WELCOMEFINISHPAGE_BITMAP}"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP "${__FILEDIR__}\branding\header.bmp"
!define MUI_WELCOMEPAGE_TITLE "安装 ${APP_NAME}"
!ifdef WEBVIEW2_BOOTSTRAPPER
  !define WEBVIEW2_NOTICE "若系统缺少 WebView2 运行时，安装程序将联网补装。$\r$\n$\r$\n"
!else
  !define WEBVIEW2_NOTICE ""
!endif
!define MUI_WELCOMEPAGE_TEXT "${APP_NAME} 使用您选择的录音文件，将转写和人物声音资料保存在当前 Windows 用户下。$\r$\n$\r$\n安装包包含 .NET 运行环境、音频工具和本地人物模型，无需另行安装 SDK 或 Python。$\r$\n$\r$\n${WEBVIEW2_NOTICE}安装前请从托盘退出已运行的 ${APP_NAME}。"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!define MUI_PAGE_CUSTOMFUNCTION_PRE SkipUpgradeDirectoryPage
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE VerifyInstallDirectory
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "启动 ${APP_NAME}"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!insertmacro MUI_PAGE_FINISH
!define MUI_UNCONFIRMPAGE_TEXT_TOP "卸载只删除本安装包提供的程序文件和快捷方式。原始录音、转写、人物声音资料、设置和个人密钥均保留。$\r$\n$\r$\n请先从托盘退出 ${APP_NAME}。"
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH
!insertmacro MUI_LANGUAGE "SimpChinese"

!macro ApplyFixtureProfile
  !ifdef UPGRADE_FIXTURE_ROOT
    System::Call 'advapi32::RegLoadAppKeyW(w "${FIXTURE_HIVE}", *p .r0, i 0xF003F, i 0, i 0) i.r1'
    ${If} $1 != 0
      SetErrorLevel 2
      Abort
    ${EndIf}
    ; Keep the private hive handle alive until the installer process exits.
    System::Call 'advapi32::RegOverridePredefKey(p 0x80000001, p r0) i.r1'
    ${If} $1 != 0
      SetErrorLevel 2
      Abort
    ${EndIf}
  !endif
!macroend

Function SkipUpgradeDirectoryPage
  ${If} $UpgradeDirectory != ""
    Abort
  ${EndIf}
FunctionEnd

; Reject reparse points at the target, each parent and each payload path.
; No recursive deletion is used anywhere in this installer or uninstaller.
!macro DEFINE_PATH_GUARD Prefix
Function ${Prefix}GuardPath
  Pop $0
  ${Do}
    System::Call 'kernel32::GetFileAttributesW(w r0) i.r1'
    ${If} $1 != -1
      IntOp $2 $1 & 0x400
      ${If} $2 != 0
        MessageBox MB_OK|MB_ICONSTOP "安装目录或文件包含目录联接或符号链接，请选择普通本机目录。$\r$\n$0" /SD IDOK
        SetErrorLevel 2
        Abort
      ${EndIf}
    ${EndIf}
    ${GetParent} "$0" $1
    ${If} $1 == $0
      ${ExitDo}
    ${EndIf}
    StrCpy $0 $1
  ${LoopUntil} $0 == ""
FunctionEnd
!macroend
!insertmacro DEFINE_PATH_GUARD ""
!insertmacro DEFINE_PATH_GUARD "un."

Function VerifyInstallDirectory
  ; Win32 canonicalization also handles a not-yet-created destination.
  StrCpy $0 $INSTDIR
  System::Call 'kernel32::GetFullPathNameW(w r0, i ${NSIS_MAX_STRLEN}, w .r1, p 0) i.r2'
  ${If} $2 == 0
  ${OrIf} $2 >= ${NSIS_MAX_STRLEN}
    MessageBox MB_OK|MB_ICONSTOP "无法解析程序目录，请选择有效的本机路径。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  StrCpy $INSTDIR $1
  ${GetFileName} "$INSTDIR" $0
  ${If} $0 != "MeetingAudioAgent"
    MessageBox MB_OK|MB_ICONSTOP "请选择名为 MeetingAudioAgent 的独立程序目录。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  ${If} $INSTDIR == "$LOCALAPPDATA\MeetingAudioAgent"
    MessageBox MB_OK|MB_ICONSTOP "该目录保存用户资料，请选择独立程序目录。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  StrCpy $0 $INSTDIR 2
  ${If} $0 == "\\"
    MessageBox MB_OK|MB_ICONSTOP "请选择本机磁盘上的程序目录。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  Push "$INSTDIR"
  Call GuardPath
  Push "$INSTDIR\.meeting-audio-agent-install"
  Call GuardPath
  Push "$INSTDIR\.meeting-audio-agent-mode"
  Call GuardPath
  Push "$INSTDIR\Uninstall.exe"
  Call GuardPath
  ${If} ${FileExists} "$INSTDIR\.meeting-audio-agent-install"
    FileOpen $0 "$INSTDIR\.meeting-audio-agent-install" r
    FileRead $0 $1
    FileClose $0
    ${If} $1 != "${APP_ID}"
      MessageBox MB_OK|MB_ICONSTOP "该目录的安装标识不正确，请选择新的空目录。" /SD IDOK
      SetErrorLevel 2
      Abort
    ${EndIf}
    StrCpy $ExistingMode ""
    FileOpen $0 "$INSTDIR\.meeting-audio-agent-mode" r
    FileRead $0 $ExistingMode
    FileClose $0
    ${If} $ExistingMode != $ExtractOnly
      MessageBox MB_OK|MB_ICONSTOP "请选择新的空目录；现有目录使用另一种安装模式。" /SD IDOK
      SetErrorLevel 2
      Abort
    ${EndIf}
  ${Else}
    FindFirst $0 $1 "$INSTDIR\*"
    ${DoWhile} $1 != ""
      ${If} $1 != "."
      ${AndIf} $1 != ".."
        FindClose $0
        MessageBox MB_OK|MB_ICONSTOP "该目录已有其他文件。请选择新的空目录。" /SD IDOK
        SetErrorLevel 2
        Abort
      ${EndIf}
      FindNext $0 $1
    ${Loop}
    FindClose $0
  ${EndIf}
  !include "${GENERATED_DIR}\payload-guard.nsh"
FunctionEnd

!ifdef WEBVIEW2_BOOTSTRAPPER
!define WEBVIEW2_CLIENT "Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
Function DetectWebView2
  SetRegView 32
  ReadRegStr $0 HKLM "${WEBVIEW2_CLIENT}" "pv"
  ReadRegStr $1 HKCU "${WEBVIEW2_CLIENT}" "pv"
  SetRegView 64
  StrCpy $2 0
  ${If} $0 != ""
  ${AndIf} $0 != "0.0.0.0"
    StrCpy $2 1
  ${ElseIf} $1 != ""
  ${AndIf} $1 != "0.0.0.0"
    StrCpy $2 1
  ${EndIf}
FunctionEnd

Function EnsureWebView2
  Call DetectWebView2
  ${If} $2 == 1
    Return
  ${EndIf}
  DetailPrint "正在安装 Microsoft WebView2 运行时…"
  InitPluginsDir
  SetOutPath "$PLUGINSDIR"
  ClearErrors
  File /oname=MicrosoftEdgeWebview2Setup.exe "${WEBVIEW2_BOOTSTRAPPER}"
  ${IfNot} ${Errors}
    ExecWait '"$PLUGINSDIR\MicrosoftEdgeWebview2Setup.exe" /silent /install' $0
    Call DetectWebView2
    ${If} $2 == 1
      Return
    ${EndIf}
  ${EndIf}
  MessageBox MB_OK|MB_ICONSTOP "未能安装 Microsoft WebView2 运行时。请检查网络连接后重试。" /SD IDOK
  SetErrorLevel 5
  Abort
FunctionEnd
!endif

Section "${APP_NAME}（必需）" MainSection
  SectionIn RO
  Call VerifyInstallDirectory
  !ifdef WEBVIEW2_BOOTSTRAPPER
    ${If} $ExtractOnly == 0
      Call EnsureWebView2
    ${EndIf}
  !endif
  SetOverwrite on
  StrCpy $FailedWrites 0
  ClearErrors
  !include "${GENERATED_DIR}\payload-install.nsh"
  ${If} $FailedWrites != 0
    MessageBox MB_OK|MB_ICONSTOP "程序文件未能完整写入。请退出正在运行的 ${APP_NAME}，确认目录可写后重新安装。" /SD IDOK
    SetErrorLevel 3
    Abort
  ${EndIf}
  SetOutPath "$INSTDIR"
  FileOpen $0 "$INSTDIR\.meeting-audio-agent-install" w
  FileWrite $0 "${APP_ID}"
  FileClose $0
  FileOpen $0 "$INSTDIR\.meeting-audio-agent-mode" w
  FileWrite $0 "$ExtractOnly"
  FileClose $0
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "安装记录未能保存，请检查目录写入权限后重试。" /SD IDOK
    SetErrorLevel 3
    Abort
  ${EndIf}
SectionEnd

Section "开始菜单快捷方式" StartMenuSection
  ${If} $ExtractOnly == 0
    SetOutPath "$INSTDIR"
    ClearErrors
    CreateDirectory "${PROGRAMS_DIR}\${APP_NAME}"
    CreateShortcut "${PROGRAMS_DIR}\${APP_NAME}\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"
    CreateShortcut "${PROGRAMS_DIR}\${APP_NAME}\卸载 ${APP_NAME}.lnk" "$INSTDIR\Uninstall.exe"
    Call VerifyShortcutWrite
  ${EndIf}
SectionEnd

Section /o "桌面快捷方式" DesktopSection
  ${If} $ExtractOnly == 0
    SetOutPath "$INSTDIR"
    ClearErrors
    CreateShortcut "${DESKTOP_DIR}\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"
    Call VerifyShortcutWrite
  ${EndIf}
SectionEnd

Section -RegisterInstallation
  ${If} $ExtractOnly == 0
    ClearErrors
    WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "${APP_NAME}"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${RELEASE_VERSION}"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "Publisher" "MeetingAudioAgent"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" "$INSTDIR\${APP_EXE}"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
    WriteRegStr HKCU "${UNINSTALL_KEY}" "QuietUninstallString" '$\"$INSTDIR\Uninstall.exe$\" /S'
    WriteRegDWORD HKCU "${UNINSTALL_KEY}" "EstimatedSize" ${ESTIMATED_KB}
    WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
    ${If} ${Errors}
      MessageBox MB_OK|MB_ICONSTOP "无法更新卸载列表，请重新运行安装程序。" /SD IDOK
      SetErrorLevel 3
      Abort
    ${EndIf}
    ${If} $UpgradeDirectory != ""
      Call RemoveLegacyShortcuts
      Call MigrateLegacyRunEntry
    ${EndIf}
  ${EndIf}
SectionEnd

Function VerifyShortcutWrite
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "无法创建快捷方式，请检查目录写入权限后重试。" /SD IDOK
    SetErrorLevel 3
    Abort
  ${EndIf}
FunctionEnd

!macro RemoveShortcut Path
  ${If} ${FileExists} "${Path}"
    ClearErrors
    Delete "${Path}"
    ${If} ${Errors}
      MessageBox MB_OK|MB_ICONSTOP "无法删除旧快捷方式，请检查目录写入权限后重试。" /SD IDOK
      SetErrorLevel 3
      Abort
    ${EndIf}
  ${EndIf}
!macroend

; Read the raw target without resolving or launching the shortcut.
Function ReadShortcutTarget
  StrCpy $1 ""
  ${IfNot} ${FileExists} "$0"
    Return
  ${EndIf}
  System::Call 'ole32::CoInitialize(p 0) i.r6'
  System::Call 'ole32::CoCreateInstance(g "{00021401-0000-0000-C000-000000000046}", p 0, i 1, g "{000214F9-0000-0000-C000-000000000046}", *p .r2) i.r3'
  ${If} $3 == 0
    System::Call '$2->0(g "{0000010B-0000-0000-C000-000000000046}", *p .r4) i.r3'
    ${If} $3 == 0
      System::Call '$4->5(w r0, i 0) i.r3'
      ${If} $3 == 0
        System::Call '$2->3(w .r1, i ${NSIS_MAX_STRLEN}, p 0, i 4) i.r3'
        ${If} $3 != 0
          StrCpy $1 ""
        ${EndIf}
      ${EndIf}
      System::Call '$4->2()'
    ${EndIf}
    System::Call '$2->2()'
  ${EndIf}
  ${If} $6 >= 0
    System::Call 'ole32::CoUninitialize()'
  ${EndIf}
FunctionEnd

!macro RemoveShortcutForTarget Path Target
  StrCpy $0 "${Path}"
  Call ReadShortcutTarget
  ${If} $1 == "${Target}"
    !insertmacro RemoveShortcut "${Path}"
  ${EndIf}
!macroend

Function RemoveLegacyShortcuts
  !insertmacro RemoveShortcutForTarget "${DESKTOP_DIR}\${LEGACY_APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"
  !insertmacro RemoveShortcutForTarget "${PROGRAMS_DIR}\${LEGACY_APP_NAME}\${LEGACY_APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"
  !insertmacro RemoveShortcutForTarget "${PROGRAMS_DIR}\${LEGACY_APP_NAME}\卸载${LEGACY_APP_NAME}.lnk" "$INSTDIR\Uninstall.exe"
  RMDir "${PROGRAMS_DIR}\${LEGACY_APP_NAME}"
  ${IfNot} ${SectionIsSelected} ${StartMenuSection}
    !insertmacro RemoveShortcutForTarget "${PROGRAMS_DIR}\${APP_NAME}\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"
    !insertmacro RemoveShortcutForTarget "${PROGRAMS_DIR}\${APP_NAME}\卸载 ${APP_NAME}.lnk" "$INSTDIR\Uninstall.exe"
    RMDir "${PROGRAMS_DIR}\${APP_NAME}"
  ${EndIf}
  ${IfNot} ${SectionIsSelected} ${DesktopSection}
    !insertmacro RemoveShortcutForTarget "${DESKTOP_DIR}\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"
  ${EndIf}
FunctionEnd

!define RUN_KEY "Software\Microsoft\Windows\CurrentVersion\Run"
!define RUN_APPROVAL_KEY "Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"

Function MigrateLegacyRunEntry
  ; The 0.16.0 installer never enabled auto-start. Rename only an existing
  ; entry labeled with the previous display name that launches this program.
  ClearErrors
  ReadRegStr $0 HKCU "${RUN_KEY}" "${APP_NAME}"
  ${IfNot} ${Errors}
    Return
  ${EndIf}
  IntOp $R1 ${NSIS_MAX_STRLEN} * 2
  System::Alloc $R1
  Pop $R0
  ${If} $R0 == 0
    Return
  ${EndIf}
  ; REG_SZ or REG_EXPAND_SZ, with the raw original command. Compare the
  ; expanded executable path, then write back the original bytes and type.
  System::Call 'advapi32::RegGetValueW(p 0x80000001, w "${RUN_KEY}", w "${LEGACY_APP_NAME}", i 0x10000006, *i .r2, p R0, *i R1 R1) i.r3'
  ${If} $3 != 0
    Goto done
  ${EndIf}
  System::Call '*$R0(&w${NSIS_MAX_STRLEN} .r4)'
  ${If} $2 == 2
    System::Call 'kernel32::ExpandEnvironmentStringsW(w r4, w .r4, i ${NSIS_MAX_STRLEN}) i.r3'
    ${If} $3 == 0
    ${OrIf} $3 > ${NSIS_MAX_STRLEN}
      Goto done
    ${EndIf}
  ${EndIf}
  System::Call 'shell32::CommandLineToArgvW(w r4, *i .r3) p.r5'
  ${If} $5 == 0
    Goto done
  ${EndIf}
  System::Call '*$5(w .r4)'
  System::Call 'kernel32::LocalFree(p r5)'
  ${If} $4 != "$INSTDIR\${APP_EXE}"
    Goto done
  ${EndIf}

  ; Move the opaque startup approval record first. Its absence is also
  ; preserved. This prevents an upgrade from re-enabling a disabled entry.
  StrCpy $R7 1024
  System::Alloc $R7
  Pop $R6
  ${If} $R6 == 0
    Goto done
  ${EndIf}
  System::Call 'advapi32::RegGetValueW(p 0x80000001, w "${RUN_APPROVAL_KEY}", w "${LEGACY_APP_NAME}", i 8, p 0, p R6, *i R7 R7) i.r8'
  ${If} $8 == 0
    System::Call 'advapi32::RegSetKeyValueW(p 0x80000001, w "${RUN_APPROVAL_KEY}", w "${APP_NAME}", i 3, p R6, i R7) i.r3'
  ${ElseIf} $8 != 2
    StrCpy $3 $8
  ${Else}
    DeleteRegValue HKCU "${RUN_APPROVAL_KEY}" "${APP_NAME}"
    StrCpy $3 0
  ${EndIf}
  System::Free $R6
  ${If} $3 != 0
    Goto done
  ${EndIf}
  System::Call 'advapi32::RegSetKeyValueW(p 0x80000001, w "${RUN_KEY}", w "${APP_NAME}", i r2, p R0, i R1) i.r3'
  ${If} $3 == 0
    ClearErrors
    DeleteRegValue HKCU "${RUN_KEY}" "${LEGACY_APP_NAME}"
    ${If} ${Errors}
      DeleteRegValue HKCU "${RUN_KEY}" "${APP_NAME}"
      DeleteRegValue HKCU "${RUN_APPROVAL_KEY}" "${APP_NAME}"
    ${Else}
      DeleteRegValue HKCU "${RUN_APPROVAL_KEY}" "${LEGACY_APP_NAME}"
    ${EndIf}
  ${EndIf}
done:
  System::Free $R0
FunctionEnd

Function .onInit
  !insertmacro ApplyFixtureProfile
  ${IfNot} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "${APP_NAME} 需要 64 位 Windows。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  ${IfNot} ${AtLeastWin10}
    MessageBox MB_OK|MB_ICONSTOP "${APP_NAME} 需要 Windows 10 或更新版本。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  SetShellVarContext current
  SetRegView 64
  StrCpy $ExtractOnly 0
  StrCpy $UpgradeDirectory ""
  ${GetParameters} $0
  ClearErrors
  ${GetOptions} $0 "/EXTRACTONLY" $1
  ${IfNot} ${Errors}
    StrCpy $ExtractOnly 1
    SetSilent silent
    Return
  ${EndIf}
  ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "InstallLocation"
  ${If} $0 != ""
  ${AndIf} ${FileExists} "$0\*.*"
    ; Pin the registered path, even with an explicit /D argument.
    StrCpy $INSTDIR $0
    StrCpy $UpgradeDirectory $0
  ${ElseIf} ${FileExists} "$INSTDIR\.meeting-audio-agent-install"
    StrCpy $UpgradeDirectory $INSTDIR
  ${EndIf}
  ${If} $UpgradeDirectory != ""
    ; Keep the user's start menu and desktop choices, also in silent upgrades.
    StrCpy $0 "${PROGRAMS_DIR}\${LEGACY_APP_NAME}\${LEGACY_APP_NAME}.lnk"
    Call ReadShortcutTarget
    ${If} $1 != "$INSTDIR\${APP_EXE}"
      StrCpy $0 "${PROGRAMS_DIR}\${APP_NAME}\${APP_NAME}.lnk"
      Call ReadShortcutTarget
      ${If} $1 != "$INSTDIR\${APP_EXE}"
        !insertmacro UnselectSection ${StartMenuSection}
      ${EndIf}
    ${EndIf}
    StrCpy $0 "${DESKTOP_DIR}\${LEGACY_APP_NAME}.lnk"
    Call ReadShortcutTarget
    ${If} $1 != "$INSTDIR\${APP_EXE}"
      StrCpy $0 "${DESKTOP_DIR}\${APP_NAME}.lnk"
      Call ReadShortcutTarget
    ${EndIf}
    ${If} $1 == "$INSTDIR\${APP_EXE}"
      !insertmacro SelectSection ${DesktopSection}
    ${EndIf}
  ${EndIf}
FunctionEnd

Function un.onInit
  !insertmacro ApplyFixtureProfile
  SetShellVarContext current
  SetRegView 64
  StrCpy $ExtractOnly 0
  Push "$INSTDIR"
  Call un.GuardPath
  Push "$INSTDIR\.meeting-audio-agent-install"
  Call un.GuardPath
  Push "$INSTDIR\.meeting-audio-agent-mode"
  Call un.GuardPath
  FileOpen $0 "$INSTDIR\.meeting-audio-agent-install" r
  FileRead $0 $1
  FileClose $0
  ${If} $1 != "${APP_ID}"
    MessageBox MB_OK|MB_ICONSTOP "未找到有效的 ${APP_NAME} 安装标识，卸载已停止。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  FileOpen $0 "$INSTDIR\.meeting-audio-agent-mode" r
  FileRead $0 $ExtractOnly
  FileClose $0
  !include "${GENERATED_DIR}\payload-uninstall-guard.nsh"
FunctionEnd

Section "Uninstall"
  !ifndef UPGRADE_FIXTURE_ROOT
    ${If} $ExtractOnly == 0
    ${AndIf} ${FileExists} "$INSTDIR\${APP_EXE}"
      ExecWait '"$INSTDIR\${APP_EXE}" --calendar-unschedule' $0
    ${EndIf}
  !endif
  StrCpy $FailedDeletes 0
  !include "${GENERATED_DIR}\payload-uninstall.nsh"
  ${If} $FailedDeletes != 0
    MessageBox MB_OK|MB_ICONSTOP "部分程序文件正在使用中。请从托盘退出 ${APP_NAME} 后，再次卸载。用户资料已保留。" /SD IDOK
    SetErrorLevel 3
    Abort
  ${EndIf}
  ${If} $ExtractOnly == 0
    ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "InstallLocation"
    ${If} $0 == $INSTDIR
      Delete "${DESKTOP_DIR}\${APP_NAME}.lnk"
      Delete "${PROGRAMS_DIR}\${APP_NAME}\${APP_NAME}.lnk"
      Delete "${PROGRAMS_DIR}\${APP_NAME}\卸载 ${APP_NAME}.lnk"
      RMDir "${PROGRAMS_DIR}\${APP_NAME}"
      DeleteRegKey HKCU "${UNINSTALL_KEY}"
    ${EndIf}
  ${EndIf}
  Delete "$INSTDIR\.meeting-audio-agent-mode"
  Delete "$INSTDIR\.meeting-audio-agent-install"
  ; In extraction tests the uninstaller runs in place; the test runner removes
  ; its known executable after it exits. Normal uninstall runs a temporary copy.
  ${If} $ExtractOnly == 0
    Delete "$INSTDIR\Uninstall.exe"
  ${EndIf}
  RMDir "$INSTDIR"
SectionEnd
