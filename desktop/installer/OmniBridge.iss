; OmniBridge per-user installer (Inno Setup 6+).
; Build with:  scripts\build-installer.ps1   (or ISCC.exe /DAppVersion=1.0.0 desktop\installer\OmniBridge.iss)
; Per-user install into %LOCALAPPDATA%\Programs\OmniBridge; no administrator rights needed.
; Command-line optional overrides: /DAppVersion=1.0.0 /DSourceDir=<dir with OmniBridge.exe> /DOutputDir=<dir>

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\dist"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\dist"
#endif

[Setup]
AppId={{6F4A2C1E-6D0B-4E55-9C7A-0B5D3E8F1A27}
AppName=OmniBridge
AppVersion={#AppVersion}
AppVerName=OmniBridge {#AppVersion}
AppPublisher=OmniBridge
AppPublisherURL=https://github.com/dhiksjf/omnibridge
AppSupportURL=https://github.com/dhiksjf/omnibridge/issues
AppUpdatesURL=https://github.com/dhiksjf/omnibridge/releases
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName=OmniBridge
VersionInfoDescription=OmniBridge Desktop Agent Setup
DefaultDirName={localappdata}\Programs\OmniBridge
DefaultGroupName=OmniBridge
DisableProgramGroupPage=yes
DisableWelcomePage=no
PrivilegesRequired=lowest
OutputBaseFilename=OmniBridge-Setup-{#AppVersion}
OutputDir={#OutputDir}
SetupIconFile=..\windows\OmniBridge.ico
UninstallDisplayIcon={app}\OmniBridge.exe
UninstallDisplayName=OmniBridge {#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
CloseApplications=yes
RestartApplications=no
AllowNoIcons=yes
#ifdef SignedBuild
SignTool=signtool
SignedUninstaller=yes
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional icons:"; Flags: unchecked
Name: "autostart"; Description: "Start OmniBridge when I sign in (minimized to the notification area)"; GroupDescription: "Startup:"

[Files]
Source: "{#SourceDir}\OmniBridge.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\AI_INSTRUCTIONS.md"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#SourceDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{autoprograms}\OmniBridge"; Filename: "{app}\OmniBridge.exe"; Comment: "OmniBridge Desktop Agent"
Name: "{autoprograms}\Uninstall OmniBridge"; Filename: "{uninstallexe}"
Name: "{autodesktop}\OmniBridge"; Filename: "{app}\OmniBridge.exe"; Comment: "OmniBridge Desktop Agent"; Tasks: desktopicon

[Registry]
; Matches the value written by the app's Settings page (HKCU\...\Run\OmniBridge = "<exe>" --minimized).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "OmniBridge"; ValueData: """{app}\OmniBridge.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\OmniBridge.exe"; Description: "Launch OmniBridge"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Nothing persistent runs outside the install directory except the HKCU Run value removed above.

[UninstallDelete]
Type: filesandordirs; Name: "{app}"
