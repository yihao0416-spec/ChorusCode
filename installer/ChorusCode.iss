#ifndef AppVersion
  #define AppVersion "0.1.45"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\ChorusCode-win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\publish"
#endif

[Setup]
AppId={{6D2D8A2E-9F5B-4B94-A82E-1C4A7F2D9E10}
AppName=ChorusCode
AppVersion={#AppVersion}
AppVerName=ChorusCode v{#AppVersion}
AppPublisher=ChorusCode
AppPublisherURL=https://github.com/yihao0416-spec/ChorusCode
AppSupportURL=https://github.com/yihao0416-spec/ChorusCode/issues
AppUpdatesURL=https://github.com/yihao0416-spec/ChorusCode/releases
PrivilegesRequired=lowest
DefaultDirName={autopf}\ChorusCode
DefaultGroupName=ChorusCode
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\ChorusCode.Desktop\Assets\choruscode.ico
UninstallDisplayIcon={app}\ChorusCode.exe
CloseApplications=force
RestartApplications=no
OutputDir={#OutputDir}
OutputBaseFilename=ChorusCode-Setup-x64

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\ChorusCode"; Filename: "{app}\ChorusCode.exe"
Name: "{autodesktop}\ChorusCode"; Filename: "{app}\ChorusCode.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ChorusCode.exe"; Description: "{cm:LaunchProgram,ChorusCode}"; Flags: nowait postinstall skipifsilent
