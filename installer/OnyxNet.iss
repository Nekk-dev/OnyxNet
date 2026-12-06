; ONYXNET installer (Inno Setup 6).
; Build:  ISCC.exe installer\OnyxNet.iss /DAppVersion=1.0.0 /DSourceDir=..\publish-standalone
; Optional signing: add /DSignToolName=onyxsign and define the tool in ISCC with /Sonyxsign="..." (see scripts\sign.ps1).

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish-standalone"
#endif

[Setup]
AppId={{B6E1D4B0-7C1E-4E5B-9B1B-0D1F6C2A7E11}
AppName=ONYXNET
AppVersion={#AppVersion}
AppVerName=ONYXNET {#AppVersion}
AppPublisher=ONYX
DefaultDirName={autopf}\ONYXNET
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\OnyxNet.exe
SetupIconFile=..\src\OnyxNet.App\Assets\onyx.ico
UninstallDisplayName=ONYXNET
OutputDir=..\installer-output
OutputBaseFilename=OnyxNet-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Installs for the current user without administrator rights by default; the user can choose "for all users" in the first dialog.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
CloseApplications=yes
#ifdef SignToolName
SignTool={#SignToolName}
SignedUninstaller=yes
#endif

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{autoprograms}\ONYXNET"; Filename: "{app}\OnyxNet.exe"
Name: "{autodesktop}\ONYXNET"; Filename: "{app}\OnyxNet.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\OnyxNet.exe"; Description: "Start ONYXNET"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Messages]
FinishedLabel=ONYXNET is installed. It runs as a standard user and asks for administrator rights only when you choose a feature that needs them.%n%nYour monitoring history stays on this computer in %LOCALAPPDATA%\ONYX\OnyxNet. Uninstalling does not delete it.
