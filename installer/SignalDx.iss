; Signal DX — Inno Setup script
; Built by scripts\build-installer.ps1 (defines MyAppVersion / PublishDir)

#ifndef MyAppVersion
  #define MyAppVersion "1.27.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\win-x64"
#endif

#define MyAppName "Signal DX"
#define MyAppFullName "Signal DX Digi Decoder"
#define MyAppPublisher "K9CJS"
#define MyAppURL "https://github.com/cjk9cjs-cyber/signal-dx"
#define MyAppExeName "SignalDx.exe"
; Stable uninstall identity — do not change once released.
#define MyAppId "{{A7C3E91B-4F2D-4B8A-9E16-5D2C8F0A1B73}"

[Setup]
AppId={#MyAppId}
AppName={#MyAppFullName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppFullName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppFullName}
AllowNoIcons=yes
LicenseFile=
InfoBeforeFile=
OutputDir=..\artifacts\installer
OutputBaseFilename=SignalDx-{#MyAppVersion}-Setup
SetupIconFile=..\src\SignalDx\Assets\SignalDx.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
DisableProgramGroupPage=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
Type: files; Name: "{group}\Signal DX.lnk"
Type: files; Name: "{group}\Signal DX Digital Decoder.lnk"
Type: files; Name: "{group}\Uninstall Signal DX.lnk"
Type: files; Name: "{group}\Uninstall Signal DX Digital Decoder.lnk"
Type: files; Name: "{autodesktop}\Signal DX.lnk"; Tasks: desktopicon
Type: files; Name: "{autodesktop}\Signal DX Digital Decoder.lnk"; Tasks: desktopicon

[Icons]
Name: "{group}\{#MyAppFullName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppFullName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppFullName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppFullName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
function InitializeSetup(): Boolean;
begin
  Result := True;
end;
