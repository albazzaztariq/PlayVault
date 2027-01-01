; PlayVault installer script (Inno Setup 6).
; Method: packs the self-contained publish in "Staging" (the app plus the .NET runtime it needs, so nothing else has to be installed) into one
;         "PlayVault Setup.exe". It installs for the current user only (no administrator prompt), adds a Start menu entry (and, if ticked, a
;         desktop icon), and lists PlayVault in Apps & features so it can be uninstalled. Uninstalling leaves the library and settings in
;         %APPDATA%\PlayVault alone.
; Build: run "Build Installer.ps1" in this folder (it publishes first, then compiles this script). The installer is only rebuilt when asked to.

#define MyAppName "PlayVault"
#define MyAppVersion "1.0.0"
#define MyAppExe "PlayVault.exe"

[Setup]
AppId={{6B2E0C1E-5D35-4F57-9F0B-3C6C2B8E7A41}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher=albazzaztariq
AppPublisherURL=https://github.com/albazzaztariq/PlayVault
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\Source Code\App Icon.ico
UninstallDisplayIcon={app}\{#MyAppExe}
UninstallDisplayName={#MyAppName}
OutputDir=Output
OutputBaseFilename=PlayVault Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Tasks]
Name: "desktopicon"; Description: "Create a desktop icon"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "Staging\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExe}"; Description: "Start {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
// PlayVault shows youtube.com in the Microsoft Edge WebView2 Runtime. It is part of Windows 11 and of current Edge; on a machine without it the
// installer says so and lets the user carry on (the runtime can be installed afterwards).
function WebView2Installed(): Boolean;
var
  Version: String;
begin
  Result :=
    RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) or
    RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version);
  if Result then Result := (Version <> '') and (Version <> '0.0.0.0');
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  if not WebView2Installed() then
    Result := MsgBox('PlayVault needs the Microsoft Edge WebView2 Runtime to show YouTube, and it was not found on this computer.' + #13#10 + #13#10 +
      'It is included with Windows 11. For Windows 10, install it from https://go.microsoft.com/fwlink/p/?LinkId=2124703 after this setup.' + #13#10 + #13#10 +
      'Continue installing PlayVault anyway?', mbConfirmation, MB_YESNO) = IDYES;
end;
