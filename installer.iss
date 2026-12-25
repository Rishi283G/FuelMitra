#define MyAppName "PyroSync"
#define MyAppVersion "1.3.100"
#define MyAppPublisher "PyroSync"
#define MyAppExeName "FuelPro.UI.exe"
#ifndef PublishDir
  #define PublishDir ".\publish_output"
#endif

[Setup]
; App Metadata
AppId={{5B24A61B-3914-4CC7-B9C0-8D3A8E0FF6A2}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}.0
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes

; Installer Output
OutputDir=.\installer_output
OutputBaseFilename=PyroSync_Setup_v{#MyAppVersion}
Compression=lzma2
SolidCompression=yes

; Cosmetics
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64
SetupIconFile=src\FuelPro.UI\Resources\fuel-pump-icon.ico

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; The publish folder must contain the built application
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,*.db,*.sqlite,*.db-wal,*.db-shm"
; Exclude PDB files from the final installer
Source: "{#PublishDir}\*.pdb"; DestDir: "{app}"; Flags: dontcopy

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
