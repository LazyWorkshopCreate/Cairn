Unicode True
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "Sections.nsh"

!ifndef VERSION
!error "Define VERSION"
!endif
!ifndef SERVER_DIR
!error "Define SERVER_DIR"
!endif
!ifndef DESKTOP_EXE
!error "Define DESKTOP_EXE"
!endif
!ifndef LAUNCHER_EXE
!error "Define LAUNCHER_EXE"
!endif
!ifndef OUTPUT_EXE
!error "Define OUTPUT_EXE"
!endif

Name "Cairn ${VERSION}"
OutFile "${OUTPUT_EXE}"
InstallDir "$LOCALAPPDATA\Cairn\Programs"
RequestExecutionLevel user

InstType "Full (Cairn Server + Cairn Desktop)"
InstType "Server Only"
InstType "Desktop Only"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

!macro CheckLiveService
    InitPluginsDir
    SetOutPath "$PLUGINSDIR"
    File /oname=ManageCairn.ps1 "ManageCairn.ps1"
    nsExec::Exec '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$PLUGINSDIR\ManageCairn.ps1" -Mode CheckService'
    Pop $1
!macroend

!macro RemoveLiveService
    ClearErrors
    nsExec::Exec '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$PLUGINSDIR\ManageCairn.ps1" -Mode RemoveService -InstallDir "$INSTDIR\Server" -Elevate'
    Pop $0
    ${If} ${Errors}
    ${OrIf} $0 != 0
        MessageBox MB_ICONSTOP "Could not remove the previous Cairn Server service."
        Abort
    ${EndIf}
!macroend

Section "Cairn Server (user tray)" Server
    SectionIn 1 2
    ${If} ${FileExists} "$INSTDIR\Server\CairnLauncher.exe"
        ExecWait '"$INSTDIR\Server\CairnLauncher.exe" --stop' $0
        ${If} $0 != 0
            MessageBox MB_ICONSTOP "Could not stop the Cairn Server tray."
            Abort
        ${EndIf}
    ${EndIf}
    Call RemovePreviousService
    SetOutPath "$INSTDIR\Server"
    File /r "${SERVER_DIR}\*"
    File /oname=CairnLauncher.exe "${LAUNCHER_EXE}"
    File "ManageCairn.ps1"
SectionEnd

Section "Cairn Desktop" Desktop
    SectionIn 1 3
    SetOutPath "$INSTDIR\Desktop"
    File /oname=Cairn.exe "${DESKTOP_EXE}"
    CreateDirectory "$SMPROGRAMS\Cairn"
    CreateShortcut "$SMPROGRAMS\Cairn\Cairn Desktop.lnk" "$INSTDIR\Desktop\Cairn.exe"
    WriteRegStr HKCU "Software\Classes\cairn" "" "URL:Cairn"
    WriteRegStr HKCU "Software\Classes\cairn" "URL Protocol" ""
    WriteRegStr HKCU "Software\Classes\cairn\shell\open\command" "" '$\"$INSTDIR\Desktop\Cairn.exe$\" $\"%1$\"'
SectionEnd

Section /o "Run Cairn Server as a Windows service (requires elevation)" Service
    ClearErrors
    nsExec::Exec '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$INSTDIR\Server\ManageCairn.ps1" -Mode InstallService -InstallDir "$INSTDIR\Server" -Elevate'
    Pop $0
    ${If} ${Errors}
    ${OrIf} $0 != 0
        MessageBox MB_ICONSTOP "Cairn Server service installation failed."
        Abort
    ${EndIf}
    Delete "$SMSTARTUP\Cairn Server.lnk"
    Delete "$SMPROGRAMS\Cairn\Cairn Server.lnk"
    WriteRegDWORD HKCU "Software\Cairn" "Service" 1
SectionEnd

Section -Finish
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Cairn" "DisplayName" "Cairn"
    WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Cairn" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
    ${If} ${SectionIsSelected} ${Server}
    ${AndIfNot} ${SectionIsSelected} ${Service}
        CreateDirectory "$SMPROGRAMS\Cairn"
        CreateShortcut "$SMPROGRAMS\Cairn\Cairn Server.lnk" "$INSTDIR\Server\CairnLauncher.exe"
        CreateShortcut "$SMSTARTUP\Cairn Server.lnk" "$INSTDIR\Server\CairnLauncher.exe"
        Exec '"$INSTDIR\Server\CairnLauncher.exe"'
    ${EndIf}
SectionEnd

Function RemovePreviousService
    ${IfNot} ${SectionIsSelected} ${Service}
        !insertmacro CheckLiveService
        ${If} $1 != "0"
            !insertmacro RemoveLiveService
        ${EndIf}
        DeleteRegValue HKCU "Software\Cairn" "Service"
    ${EndIf}
FunctionEnd

Function .onInit
    ReadRegDWORD $1 HKCU "Software\Cairn" "Service"
    ${If} $1 == 1
        !insertmacro SelectSection ${Service}
    ${EndIf}
FunctionEnd

Function .onSelChange
    ${If} ${SectionIsSelected} ${Service}
        !insertmacro SelectSection ${Server}
    ${EndIf}
FunctionEnd

Section "Uninstall"
    ${If} ${FileExists} "$INSTDIR\Server\CairnLauncher.exe"
        ExecWait '"$INSTDIR\Server\CairnLauncher.exe" --stop' $0
        ${If} $0 != 0
            Abort
        ${EndIf}
    ${EndIf}
    !insertmacro CheckLiveService
    ${If} $1 != "0"
        !insertmacro RemoveLiveService
    ${ElseIf} ${FileExists} "$INSTDIR\Server\CairnLauncher.exe"
        ClearErrors
        ExecWait '"$INSTDIR\Server\CairnLauncher.exe" --has-firewall' $0
        ${If} ${Errors}
        ${OrIf} $0 != 1
        ${OrIf} ${FileExists} "$INSTDIR\Server\firewall-managed"
            ClearErrors
            nsExec::Exec '"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "$INSTDIR\Server\ManageCairn.ps1" -Mode RemoveTrayFirewall -InstallDir "$INSTDIR\Server" -Elevate'
            Pop $0
            ${If} ${Errors}
            ${OrIf} $0 != 0
                Abort
            ${EndIf}
        ${EndIf}
    ${EndIf}
    DeleteRegKey HKCU "Software\Cairn"
    DeleteRegKey HKCU "Software\Classes\cairn"
    DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\Cairn"
    Delete "$SMSTARTUP\Cairn Server.lnk"
    RMDir /r "$SMPROGRAMS\Cairn"
    RMDir /r "$INSTDIR\Server"
    RMDir /r "$INSTDIR\Desktop"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"
SectionEnd
