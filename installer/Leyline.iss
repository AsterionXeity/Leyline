; Leyline installer (Inno Setup 6).
;
; Packs the published app (including its Redist\ folder with the usbip-win2 installer) into a single
; Leyline-Setup.exe. After copying the files, Setup runs "Leyline.exe --setup-audio": it removes Leyline's former
; test-signed kernel driver if present and installs usbip-win2 silently when it is missing. usbip-win2's
; Microsoft-signed driver runs Leyline Virtual Audio, the virtual sound card Leyline plugs in while it runs.
;
; Build (CI does this):
;   ISCC.exe /DAppVersion=1.2.3 /DSourceDir=<publish folder> /DOutputDir=<output folder> installer\Leyline.iss

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\Leyline\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

[Setup]
; Keep AppId fixed: it makes new versions install over (upgrade) the existing one.
AppId={{6F7A0C3E-5B1D-4E2A-9C8F-1D4B7E9A2C51}
AppName=Leyline
AppVersion={#AppVersion}
AppVerName=Leyline {#AppVersion}
AppPublisher=Leyline
AppPublisherURL=https://github.com/AsterionXeity/Leyline
AppSupportURL=https://github.com/AsterionXeity/Leyline/issues
DefaultDirName={autopf}\Leyline
DefaultGroupName=Leyline
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir={#OutputDir}
OutputBaseFilename=Leyline-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\Leyline.exe
SetupIconFile=..\src\Leyline\Assets\Leyline.ico
CloseApplications=force
RestartApplications=no
; The startup entry below is per user (HKCU): the account that runs Setup gets it
UsedUserAreasWarning=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Start Leyline when Windows starts"; GroupDescription: "Startup:"

[Registry]
; Same entry Leyline's own "Start Leyline automatically" setting writes (StartupService); it points at this install,
; replacing one left by a copy elsewhere, and is removed on uninstall either way.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Leyline"; ValueData: """{app}\Leyline.exe"""; Tasks: autostart
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "Leyline"; Flags: uninsdeletevalue

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; AppUserModelID matches NotificationService.AppUserModelId, so Windows ties the taskbar button and notifications
; to these shortcuts (name and icon).
Name: "{group}\Leyline"; Filename: "{app}\Leyline.exe"; AppUserModelID: "AsterionXeity.Leyline"
Name: "{group}\Uninstall Leyline"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Leyline"; Filename: "{app}\Leyline.exe"; AppUserModelID: "AsterionXeity.Leyline"; Tasks: desktopicon

[Run]
; Leyline Virtual Audio: remove the old kernel driver, install usbip-win2 if missing (Setup already runs elevated)
Filename: "{app}\Leyline.exe"; Parameters: "--setup-audio"; StatusMsg: "Setting up Leyline Virtual Audio..."; Flags: runhidden waituntilterminated
Filename: "{app}\Leyline.exe"; Description: "{cm:LaunchProgram,Leyline}"; Flags: nowait postinstall skipifsilent

; usbip-win2 stays installed on uninstall: it is its own program (Apps & features), and other software may use it.
; Leyline's sound card disappears with Leyline, since Leyline is what plugs it in.
