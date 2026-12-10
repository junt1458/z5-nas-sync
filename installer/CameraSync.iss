#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif

[Setup]
AppId={{6EE54736-7669-4879-A7A5-07C0C89A556B}
AppName=Camera Sync
AppVersion={#AppVersion}
AppPublisher=Camera Sync
AppPublisherURL=https://github.com/junt1458/z5-nas-sync
AppUpdatesURL=https://github.com/junt1458/z5-nas-sync/releases/latest
DefaultDirName={localappdata}\Programs\CameraSync
DefaultGroupName=Camera Sync
DisableDirPage=yes
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir=..\dist
OutputBaseFilename=CameraSync-Setup-{#AppVersion}-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\CameraSync\Assets\CameraSync.ico
UninstallDisplayIcon={app}\CameraSync.exe
AppMutex=Local\CameraSync
SetupMutex=Local\CameraSyncSetup
CloseApplications=no
RestartApplications=no
AllowNetworkDrive=no
AllowUNCPath=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Camera Sync"; Filename: "{app}\CameraSync.exe"; WorkingDir: "{app}"
Name: "{userprograms}\Uninstall Camera Sync"; Filename: "{uninstallexe}"

[Run]
Filename: "{app}\CameraSync.exe"; Parameters: "--configure-startup"; Flags: runhidden waituntilterminated
Filename: "{app}\CameraSync.exe"; Description: "{cm:LaunchProgram,Camera Sync}"; Flags: nowait postinstall skipifsilent

[Code]
// Only the app-owned startup value is removed. Never delete settings, photos, SD markers, or NAS files.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'CameraSync');
end;
