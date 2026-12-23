#define MyAppName "NOVA PC Monitor"
#define MyAppVersion "1.1.0"
#define MyAppPublisher "NOVA"
#define MyAppExeName "NOVA PC Monitor.exe"

[Setup]
AppId={{A7A2C0C9-4B3A-4C6D-9F8E-6D3C9D7E1101}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf64}\NOVA PC Monitor
DefaultGroupName=NOVA PC Monitor
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
OutputDir=.
OutputBaseFilename=NOVA_PC_Monitor_Setup
SetupIconFile=NOVA.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
Uninstallable=yes
UsePreviousAppDir=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
Source: "bin\Release\net8.0-windows\win-x64\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autodesktop}\NOVA PC Monitor"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autoprograms}\NOVA PC Monitor"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Запустить NOVA PC Monitor"; Flags: postinstall nowait skipifsilent
