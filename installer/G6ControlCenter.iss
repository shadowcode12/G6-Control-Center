; Inno Setup 6 installer script for G6 Control Center
; Build via: scripts\build-installer.ps1
; Preprocessor defines (optional overrides):
;   /DAppVersion=3.3.0
;   /DPublishDir=D:\path\to\publish\win-x64

#ifndef AppVersion
  #define AppVersion "3.3.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\publish\win-x64"
#endif

#define MyAppName "G6 Control Center"
#define MyAppVersion AppVersion
#define MyAppPublisher "G6 Control Center"
#define MyAppURL "https://github.com/shadowcode12/G6-Control-Center"
#define MyAppExeName "G6ControlCenter.exe"
; Exact Scheduled Task name verified from WindowsStartupRegistration.TaskName
#define MyStartupTaskName "G6ControlCenter"
#define MyIconPath "..\src\G6ControlCenter\app.ico"

[Setup]
; Fixed stable GUID so future builds upgrade in-place cleanly without duplicate Installed Apps entries
AppId={{7D8E4A21-6C53-4B8F-9A1E-2C3D4E5F6A7B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
; Required by WindowsStartupRegistration (elevated startup tasks are only permitted under Program Files)
DefaultDirName={autopf}\G6ControlCenter
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no
OutputDir=Output
OutputBaseFilename=G6ControlCenter-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
#if FileExists(MyIconPath)
SetupIconFile={#MyIconPath}
#endif
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[UninstallRun]
; Remove any logon scheduled task registered by WindowsStartupRegistration so uninstall leaves no orphan task
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""{#MyStartupTaskName}"" /F"; Flags: runhidden; RunOnceId: "DeleteStartupTask"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent shellexec
