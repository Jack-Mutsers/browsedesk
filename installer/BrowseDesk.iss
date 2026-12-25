; Inno Setup script for BrowseDesk. Built by build.ps1 (it passes /DAppVersion and /DPublishDir).
; Per-user install without administrator rights, so BrowseDesk can update itself: it runs this setup silently with
; /RELAUNCH=1 ("Restart now") or /RELAUNCH=0 (when BrowseDesk closes).

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\win-x64"
#endif
; VersionInfoVersion takes only numbers: a local test build (0.1.5-local) stamps 0.1.5 there.
#if Pos("-", AppVersion) > 0
  #define NumericVersion Copy(AppVersion, 1, Pos("-", AppVersion) - 1)
#else
  #define NumericVersion AppVersion
#endif

[Setup]
AppId={{C06675E8-2EC0-4061-AE7B-0FA4AF0693E7}
AppName=BrowseDesk
AppVersion={#AppVersion}
AppVerName=BrowseDesk {#AppVersion}
AppPublisher=Jack Mutsers
AppPublisherURL=https://github.com/Jack-Mutsers/browsedesk
AppUpdatesURL=https://github.com/Jack-Mutsers/browsedesk/releases
VersionInfoVersion={#NumericVersion}
VersionInfoDescription=BrowseDesk browser setup
DefaultDirName={autopf}\BrowseDesk
DefaultGroupName=BrowseDesk
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=..\artifacts\installer
OutputBaseFilename=BrowseDesk-{#AppVersion}-win-x64-setup
SetupIconFile=..\src\BrowseDesk.App\Assets\browsedesk.ico
UninstallDisplayIcon={app}\BrowseDesk.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; Files of an older version that the new one no longer has.
Type: filesandordirs; Name: "{app}\runtimes"

[Icons]
Name: "{autoprograms}\BrowseDesk"; Filename: "{app}\BrowseDesk.exe"
Name: "{autodesktop}\BrowseDesk"; Filename: "{app}\BrowseDesk.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\BrowseDesk.exe"; Description: "{cm:LaunchProgram,BrowseDesk}"; Flags: nowait postinstall skipifsilent
; A silent update from "Restart now" opens BrowseDesk again (its tabs come back).
Filename: "{app}\BrowseDesk.exe"; Flags: nowait; Check: ShouldRelaunch

[Code]
function ShouldRelaunch: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;
