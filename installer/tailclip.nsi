Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"

!define APPNAME "TailClip"
!define VERSION "1.2.1"
!define PUBLISHER "TailClip"

Name "${APPNAME}"
OutFile "..\out\TailClip-${VERSION}-win-x64-setup.exe"
InstallDir "$PROGRAMFILES64\${APPNAME}"
InstallDirRegKey HKLM "Software\${APPNAME}" "InstallDir"
RequestExecutionLevel admin
SetCompressor /SOLID lzma

VIProductVersion "1.2.1.0"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "CompanyName" "${PUBLISHER}"
VIAddVersionKey "FileDescription" "${APPNAME} - Tailscale 与剪贴板/文件同步一体化客户端"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Copyright (c) 2026 xejohv"

!define MUI_ICON "..\stage\icon.ico"
!define MUI_UNICON "..\stage\icon.ico"
!define MUI_WELCOMEPAGE_TITLE "TailClip 安装"
!define MUI_WELCOMEPAGE_TEXT "本安装包将安装：$\r$\n$\r$\n  • Tailscale 1.104.7（虚拟组网，服务 + 客户端组件）$\r$\n  • TailClip 1.2.1（跨机剪贴板与文件同步）$\r$\n$\r$\n装好后任务栏会出现 TailClip 图标，点开即可登录 Tailscale 并查看同步状态。"

!define MUI_FINISHPAGE_RUN "$INSTDIR\TailClip.exe"
!define MUI_FINISHPAGE_RUN_TEXT "立即启动 TailClip"
!define MUI_FINISHPAGE_SHOWREADME "$INSTDIR\使用说明.txt"
!define MUI_FINISHPAGE_SHOWREADME_TEXT "查看使用说明"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "..\LICENSE"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "本安装包仅支持 64 位 Windows。"
    Abort
  ${EndIf}
FunctionEnd

Section "TailClip 核心" SecCore
  SectionIn RO
  ; 必须先结束旧进程再覆盖文件，否则正在运行的 exe 无法替换。
  ; 同时杀 ClipboardSync.exe：1.31 及以前主程序叫这个名字，两个进程并存会双监听、双 offer。
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM TailClip.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM ClipboardSync.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM tailscale-ipn.exe'
  Sleep 2500
  SetOutPath "$INSTDIR"
  SetOverwrite on

  SetOutPath "$INSTDIR\Tailscale"
  File "..\stage\Tailscale\tailscale.exe"
  File "..\stage\Tailscale\tailscaled.exe"
  File "..\stage\Tailscale\wintun.dll"
  File "..\stage\Tailscale\wintun-LICENSE.txt"
  File "..\stage\Tailscale\Tailscale-LICENSE.txt"
  ; TailClip 自己当宿主，不再分发官方 GUI 客户端；顺手清理旧版残留
  Delete "$INSTDIR\Tailscale\tailscale-ipn.exe"

  SetOutPath "$INSTDIR"
  File "..\stage\TailClip\TailClip.exe"
  SetOutPath "$INSTDIR\Assets"
  File "..\stage\TailClip\Assets\tailclip.ico"
  SetOutPath "$INSTDIR"
  ; 旧版把主程序塞在 ClipboardSync 子目录里，改名后必须清掉，否则会留下两个入口
  RMDir /r "$INSTDIR\ClipboardSync"
  ; 旧版在 HKCU Run 里留过一条 "Clipboard Sync" 自启动，指向上面这个已经不存在的目录，
  ; 开机只会静默失败。换版时顺手删掉，别让它继续挂在启动项里。
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "Clipboard Sync"

  SetOutPath "$INSTDIR"
  File "..\stage\icon.ico"
  File "..\installer\使用说明.txt"
  File "..\LICENSE"

  ; 清理上一版遗留的入口，避免新旧快捷方式并存
  Delete "$SMSTARTUP\TailClip 守护.lnk"
  Delete "$DESKTOP\Clipboard Sync.lnk"
  Delete "$DESKTOP\TailClip 守护.lnk"

  WriteRegStr HKLM "Software\${APPNAME}" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayName" "${APPNAME}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayIcon" "$INSTDIR\icon.ico"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "UninstallString" "$INSTDIR\uninstall.exe"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayVersion" "${VERSION}"
  WriteUninstaller "$INSTDIR\uninstall.exe"

  ; Tailscale 服务：显式关闭状态加密，避免无 TPM 的机器写不进登录态
  nsExec::ExecToLog '"$SYSDIR\sc.exe" stop Tailscale'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM tailscale-ipn.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM TailClip.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM ClipboardSync.exe'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" delete Tailscale'
  Sleep 2000
  nsExec::ExecToLog '"$SYSDIR\sc.exe" create Tailscale binPath= $\"$INSTDIR\Tailscale\tailscaled.exe --state=C:\ProgramData\Tailscale\server-state.conf --encrypt-state=false$\" start= auto'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" description Tailscale "Tailscale tunnel service"'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" start Tailscale'

  ; 服务被停掉时由 TailClip 触发这个 SYSTEM 计划任务把服务重新拉起（界面本身不带 UAC 提权）
  CreateDirectory "C:\ProgramData\TailClip"
  FileOpen $0 "C:\ProgramData\TailClip\start-tailscale.cmd" w
  FileWrite $0 "@echo off$\r$\nsc start Tailscale$\r$\n"
  FileClose $0
  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Create /TN "TailClip-StartTailscale" /TR "C:\ProgramData\TailClip\start-tailscale.cmd" /SC ONSTART /RU SYSTEM /RL HIGHEST /F'

  CreateDirectory "$SMPROGRAMS\${APPNAME}"
  CreateShortCut "$SMPROGRAMS\${APPNAME}\TailClip.lnk" "$INSTDIR\TailClip.exe" "" "$INSTDIR\Assets\tailclip.ico" 0
  CreateShortCut "$SMPROGRAMS\${APPNAME}\卸载 ${APPNAME}.lnk" "$INSTDIR\uninstall.exe"
  Delete "$SMSTARTUP\Tailscale 客户端.lnk"
  CreateShortCut "$SMSTARTUP\TailClip.lnk" "$INSTDIR\TailClip.exe" "" "$INSTDIR\Assets\tailclip.ico" 0
  CreateShortCut "$DESKTOP\TailClip.lnk" "$INSTDIR\TailClip.exe" "" "$INSTDIR\Assets\tailclip.ico" 0
  ; 服务起来后由 TailClip 打开 unattended 并拉起后端，不需要官方 GUI 客户端
  nsExec::ExecToLog '"$INSTDIR\Tailscale\tailscale.exe" set --unattended=true'
  ; 安装器是提权进程，Exec 拉起的子进程会跟着安装器退出；走 shell 才是正常用户态启动
  ExecShell "open" "$INSTDIR\TailClip.exe"
  ExecWait 'ie4uinit.exe -show'
SectionEnd

Section "Uninstall"
  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Delete /TN "TailClip-StartTailscale" /F'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM TailClip.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM ClipboardSync.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM tailscale-ipn.exe'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" stop Tailscale'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" delete Tailscale'
  Delete "$SMSTARTUP\TailClip.lnk"
  Delete "$SMSTARTUP\Tailscale 客户端.lnk"
  Delete "$SMSTARTUP\TailClip 守护.lnk"
  Delete "$DESKTOP\TailClip.lnk"
  Delete "$DESKTOP\Clipboard Sync.lnk"
  RMDir /r "$SMPROGRAMS\${APPNAME}"
  DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}"
  DeleteRegKey HKLM "Software\${APPNAME}"
  RMDir /r "C:\ProgramData\TailClip"
  RMDir /r "$INSTDIR"
  ReadEnvStr $0 PROGRAMDATA
  RMDir /r "$0\TailClip"
SectionEnd
