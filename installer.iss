; Optional Inno Setup 6 script — automatically invoked by release.ps1 when ISCC.exe is installed.
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "dist\StrongholdLegendsLauncher_v1.0.0_win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "dist"
#endif

[Setup]
AppId={{8D6B8E51-3E67-4D62-9D1C-5E4B94F2A101}
AppName=Stronghold Legends Launcher
AppVersion={#AppVersion}
AppPublisher=Stronghold Legends Definitive Remaster
DefaultDirName={localappdata}\Programs\StrongholdLegendsLauncher
DefaultGroupName=Stronghold Legends Remaster
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir={#OutputDir}
OutputBaseFilename=StrongholdLegendsLauncher_Setup_v{#AppVersion}
SetupIconFile=StrongholdLauncher\Resources\app_icon.ico
UninstallDisplayIcon={app}\StrongholdLegendsLauncher.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Stronghold Legends Launcher"; Filename: "{app}\StrongholdLegendsLauncher.exe"
Name: "{autodesktop}\Stronghold Legends Launcher"; Filename: "{app}\StrongholdLegendsLauncher.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\StrongholdLegendsLauncher.exe"; Description: "Launch Stronghold Legends Launcher"; Flags: nowait postinstall skipifsilent
