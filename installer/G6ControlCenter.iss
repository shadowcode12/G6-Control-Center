; Inno Setup 6 installer script for G6 Control Center
; Build via: scripts\build-installer.ps1
; Preprocessor defines (optional overrides):
;   /DAppVersion=3.5.4
;   /DPublishDir=D:\path\to\publish\win-x64

#ifndef AppVersion
  #define AppVersion "3.5.4"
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

[Dirs]
; Pre-create Admin-only writable ProgramData directory to eliminate first-run pre-creation races (L2)
Name: "{commonappdata}\G6ControlCenter"; Permissions: system-full admins-full users-readexec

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

[Code]
function InitializeUninstall(): Boolean;
var
  DgpuOffFlag: String;
begin
  Result := True;
  DgpuOffFlag := ExpandConstant('{commonappdata}\G6ControlCenter\dgpu-off-state.flag');
  if FileExists(DgpuOffFlag) then
  begin
    Result := MsgBox(
      'G6 Control Center recorded that the dedicated GPU (RTX 4060) is currently turned OFF.' + #13#10 + #13#10 +
      'Please open G6 Control Center and turn dGPU ON before uninstalling so the GPU helper device (NVPCF) and hardware power state are restored.' + #13#10 + #13#10 +
      'Continue uninstalling anyway?',
      mbConfirmation, MB_YESNO) = IDYES;
  end;
end;
