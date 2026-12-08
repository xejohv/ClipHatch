Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "FileFunc.nsh"

!define APPNAME "ClipHatch"
!define VERSION "1.3.5"
!define PUBLISHER "ClipHatch"

Name "${APPNAME}"
OutFile "..\out\ClipHatch-${VERSION}-win-x64-setup.exe"
InstallDir "$PROGRAMFILES64\${APPNAME}"
InstallDirRegKey HKLM "Software\${APPNAME}" "InstallDir"
RequestExecutionLevel admin
SetCompressor /SOLID lzma

VIProductVersion "1.3.5.0"
VIAddVersionKey "ProductName" "${APPNAME}"
VIAddVersionKey "CompanyName" "${PUBLISHER}"
VIAddVersionKey "FileDescription" "${APPNAME} - Tailscale 与剪贴板/文件同步一体化客户端"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "Copyright (c) 2026 xejohv"

!define MUI_ICON "..\stage\icon.ico"
!define MUI_UNICON "..\stage\icon.ico"
!define MUI_WELCOMEPAGE_TITLE "ClipHatch 安装"
!define MUI_WELCOMEPAGE_TEXT "本安装包将安装：$\r$\n$\r$\n  • Tailscale 1.104.7 内核组件（虚拟组网）$\r$\n  • ClipHatch ${VERSION}（跨机剪贴板与文件同步）$\r$\n$\r$\n装好后任务栏会出现 ClipHatch 图标，点开即可登录 Tailscale 并查看同步状态。\r\n它的服务名是 ClipHatchNet，不与官方 Tailscale 客户端抢名，两者可以并存。\r\n如果这台机器的网络已由别处提供（例如家里的路由器已经跑着 Tailscale 并通告了子网），\r\n安装时取消勾选「内置组网后端」，程序就只当普通 TCP 应用使用，不再装第二份 tailscaled。"

!define MUI_FINISHPAGE_RUN "$INSTDIR\ClipHatch.exe"
!define MUI_FINISHPAGE_RUN_TEXT "立即启动 ClipHatch"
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



Section "准备" SecPrep
  SectionIn RO
  ; 必须先结束旧进程再覆盖文件，否则正在运行的 exe 无法替换。
  ; 同时杀 ClipboardSync.exe：1.31 及以前主程序叫这个名字，两个进程并存会双监听、双 offer。
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM ClipHatch.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM ClipboardSync.exe'
  Sleep 2500
SectionEnd

Section /o "内置组网后端（Tailscale）" SecBackend
  ; 不勾这一项：本机不跑自己的 tailscaled，网络完全依赖所在环境（例如家里路由器已部署 Tailscale），
  ; 程序退化成普通 TCP 应用，只保留文本同步与投送。
  nsExec::ExecToLog '"$SYSDIR\sc.exe" stop ClipHatchNet'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" delete ClipHatchNet'
  Sleep 1500

  SetOutPath "$INSTDIR\Tailscale"
  File "..\stage\Tailscale\tailscale.exe"
  File "..\stage\Tailscale\tailscaled.exe"
  File "..\stage\Tailscale\wintun.dll"
  File "..\stage\Tailscale\wintun-LICENSE.txt"
  File "..\stage\Tailscale\Tailscale-LICENSE.txt"
  ; ClipHatch 自己当宿主，不再分发官方 GUI 客户端；顺手清理旧版残留
  Delete "$INSTDIR\Tailscale\tailscale-ipn.exe"

  ; 1.3.0/1.3.1 的服务把登录态写在 ClipHatch 目录下，1.3.2 起统一用 Tailscale 默认目录。
  ; 默认目录没有可用状态（不存在或已被写成空壳 {}）时，把旧文件搬过去，避免升级后掉登录。
  IfFileExists "C:\ProgramData\Tailscale\server-state.conf" 0 migrateState
  ClearErrors
  FileOpen $1 "C:\ProgramData\Tailscale\server-state.conf" r
  IfErrors migrateState
  FileRead $1 $2 200
  FileClose $1
  StrLen $3 $2
  IntCmp $3 100 noMigrate migrateState noMigrate
migrateState:
  IfFileExists "C:\ProgramData\ClipHatch\server-state.conf" 0 noMigrate
  ClearErrors
  FileOpen $1 "C:\ProgramData\ClipHatch\server-state.conf" r
  IfErrors noMigrate
  FileRead $1 $2 200
  FileClose $1
  StrLen $3 $2
  IntCmp $3 100 noMigrate 0 0
  CreateDirectory "C:\ProgramData\Tailscale"
  CopyFiles /SILENT "C:\ProgramData\ClipHatch\server-state.conf" "C:\ProgramData\Tailscale\server-state.conf"
noMigrate:

  ; Tailscale 服务：显式关闭状态加密，避免无 TPM 的机器写不进登录态
  nsExec::ExecToLog '"$SYSDIR\sc.exe" create ClipHatchNet binPath= $\"$INSTDIR\Tailscale\tailscaled.exe --encrypt-state=false$\" start= auto'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" description ClipHatchNet "ClipHatch tunnel service"'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" start ClipHatchNet'

  ; 服务被停掉时由 ClipHatch 触发这个 SYSTEM 计划任务把服务重新拉起（界面本身不带 UAC 提权）
  CreateDirectory "C:\ProgramData\ClipHatch"
  FileOpen $0 "C:\ProgramData\ClipHatch\start-backend.cmd" w
  FileWrite $0 "@echo off$\r$\nsc start ClipHatchNet$\r$\n"
  FileClose $0
  FileOpen $0 "C:\ProgramData\ClipHatch\stop-backend.cmd" w
  FileWrite $0 'sc stop ClipHatchNet >nul 2>nul$\r$\n'
  FileClose $0
  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Create /TN "ClipHatch-StartBackend" /TR "C:\ProgramData\ClipHatch\start-backend.cmd" /SC ONSTART /RU SYSTEM /RL HIGHEST /F'
  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Create /TN "ClipHatch-StopBackend" /TR "C:\ProgramData\ClipHatch\stop-backend.cmd" /SC DAILY /ST 03:30 /RU SYSTEM /RL HIGHEST /F'
SectionEnd

Section "ClipHatch 核心" SecCore
  SectionIn RO
  SetOutPath "$INSTDIR"
  SetOverwrite on
  File "..\stage\ClipHatch\ClipHatch.exe"
  SetOutPath "$INSTDIR\Assets"
  File "..\stage\ClipHatch\Assets\cliphatch.ico"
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

  ; 外部组网形态下的"自检能自己修"：安装时以管理员身份把动作写进一个 SYSTEM 任务，
  ; 程序运行时只是 schtasks /Run 它，所以普通权限也能改 accept-routes、补防火墙，不弹 UAC。
  CreateDirectory "C:\ProgramData\ClipHatch"
  FileOpen $0 "C:\ProgramData\ClipHatch\net-repair.cmd" w
  FileWrite $0 '@echo off$\r$\n'
  FileWrite $0 'sc start ClipHatchNet >nul 2>nul$\r$\n'
  FileWrite $0 'netsh advfirewall firewall add rule name=$\"ClipHatch$\" dir=in action=allow program=$\"%ProgramFiles%\ClipHatch\ClipHatch.exe$\" enable=yes profile=any >nul$\r$\n'
  FileWrite $0 'set TS=$\r$\n'
  FileWrite $0 'if exist $\"%ProgramFiles%\ClipHatch\Tailscale\tailscale.exe$\" set TS=%ProgramFiles%\ClipHatch\Tailscale\tailscale.exe$\r$\n'
  FileWrite $0 'if not defined TS if exist $\"%ProgramFiles%\Tailscale\tailscale.exe$\" set TS=%ProgramFiles%\Tailscale\tailscale.exe$\r$\n'
  FileWrite $0 'if defined TS $\"%TS%$\" set --accept-routes=true >nul 2>nul$\r$\n'
  FileClose $0
  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Create /TN "ClipHatch-NetRepair" /TR "C:\ProgramData\ClipHatch\net-repair.cmd" /SC DAILY /ST 03:00 /RU SYSTEM /RL HIGHEST /F'
  ; 入站放行按程序走，端口改了也不用再动防火墙
  nsExec::ExecToLog '"$SYSDIR\netsh.exe" advfirewall firewall add rule name="ClipHatch" dir=in action=allow program="$INSTDIR\ClipHatch.exe" enable=yes profile=any'

  ; 这次没勾后端：把上一版留下的后端文件、服务与计划任务一并清掉，别让程序误判成内置模式
  SectionGetFlags ${SecBackend} $0
  IntCmp $0 ${SF_SELECTED} backendKept
  nsExec::ExecToLog '"$SYSDIR\sc.exe" stop ClipHatchNet'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" delete ClipHatchNet'
  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Delete /TN "ClipHatch-StartBackend" /F'
  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Delete /TN "ClipHatch-NetRepair" /F'
  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Delete /TN "ClipHatch-StopBackend" /F'
  ExecWait '"$INSTDIR\ClipHatch.exe" --exit'
  nsExec::ExecToLog '"$SYSDIR\netsh.exe" advfirewall firewall delete rule name="ClipHatch"'
  RMDir /r "$INSTDIR\Tailscale"
  backendKept:

  ; 清理上一版遗留的入口，避免新旧快捷方式并存
  Delete "$SMSTARTUP\ClipHatch 守护.lnk"
  Delete "$DESKTOP\Clipboard Sync.lnk"
  Delete "$DESKTOP\ClipHatch 守护.lnk"

  WriteRegStr HKLM "Software\${APPNAME}" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayName" "${APPNAME}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayIcon" "$INSTDIR\icon.ico"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "UninstallString" "$INSTDIR\uninstall.exe"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "Publisher" "${PUBLISHER}"
  WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}" "DisplayVersion" "${VERSION}"
  WriteUninstaller "$INSTDIR\uninstall.exe"

  CreateDirectory "$SMPROGRAMS\${APPNAME}"
  CreateShortCut "$SMPROGRAMS\${APPNAME}\ClipHatch.lnk" "$INSTDIR\ClipHatch.exe" "" "$INSTDIR\Assets\cliphatch.ico" 0
  CreateShortCut "$SMPROGRAMS\${APPNAME}\卸载 ${APPNAME}.lnk" "$INSTDIR\uninstall.exe"
  CreateShortCut "$SMSTARTUP\ClipHatch.lnk" "$INSTDIR\ClipHatch.exe" "" "$INSTDIR\Assets\cliphatch.ico" 0
  CreateShortCut "$DESKTOP\ClipHatch.lnk" "$INSTDIR\ClipHatch.exe" "" "$INSTDIR\Assets\cliphatch.ico" 0

  ; 服务起来后由 ClipHatch 打开 unattended 并拉起后端，不需要官方 GUI 客户端
  IfFileExists "$INSTDIR\Tailscale\tailscale.exe" 0 +2
  nsExec::ExecToLog '"$INSTDIR\Tailscale\tailscale.exe" set --unattended=true'

  ; 安装器是提权进程，Exec 拉起的子进程会跟着安装器退出；走 shell 才是正常用户态启动
  ExecShell "open" "$INSTDIR\ClipHatch.exe"
  ExecWait 'ie4uinit.exe -show'
SectionEnd

Section "Uninstall"
  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Delete /TN "ClipHatch-StartBackend" /F'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM ClipHatch.exe'
  nsExec::ExecToLog '"$SYSDIR\taskkill.exe" /F /IM ClipboardSync.exe'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" stop ClipHatchNet'
  nsExec::ExecToLog '"$SYSDIR\sc.exe" delete ClipHatchNet'
  Delete "$SMSTARTUP\ClipHatch.lnk"
  Delete "$SMSTARTUP\ClipHatch 守护.lnk"
  Delete "$DESKTOP\ClipHatch.lnk"
  Delete "$DESKTOP\Clipboard Sync.lnk"
  RMDir /r "$SMPROGRAMS\${APPNAME}"
  DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\${APPNAME}"
  DeleteRegKey HKLM "Software\${APPNAME}"
  RMDir /r "C:\ProgramData\ClipHatch"
  RMDir /r "$INSTDIR"
  ReadEnvStr $0 PROGRAMDATA
  RMDir /r "$0\ClipHatch"
SectionEnd

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "本安装包仅支持 64 位 Windows。"
    Abort
  ${EndIf}

  ; 可选段在静默安装(/S)下默认不执行，这里显式选中，保证 /S 装出来的还是完整形态。
  ; 需要「外部组网」部署时用 /S /NOBACKEND，程序只当普通 TCP 应用。
  StrCpy $R1 "0"
  ${GetParameters} $R2
  ClearErrors
  ${GetOptions} $R2 "/NOBACKEND" $R1
  ${If} ${Errors}
    SectionSetFlags ${SecBackend} ${SF_SELECTED}
  ${Else}
    SectionSetFlags ${SecBackend} 0
  ${EndIf}
FunctionEnd
