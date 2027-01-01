; GameDrop installer script for Inno Setup 6.
;
; Build the app first with scripts\build-release.ps1. That script runs
; ISCC.exe on this file when Inno Setup 6 is installed and otherwise produces
; the portable zip only. To compile by hand:
;
;     ISCC.exe installer\GameDrop.iss
;
; The AppId must never change between versions, so a newer setup upgrades the
; previous installation instead of installing side by side.

#ifndef MyAppVersion
  #define MyAppVersion "0.2.1"
#endif

#define MyAppName "GameDrop"
#define MyAppPublisher "GameDrop"
#define MyAppExeName "GameDrop.exe"

[Setup]
AppId={{E953DD10-D727-4092-AB9A-D13B9BB46A66}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#MyAppVersion}.0
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=GameDrop Setup
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes
; GameDrop is a per-user app: it registers magnet links under HKCU and stores
; data in %LOCALAPPDATA%\GameDrop, so no administrator rights are needed.
; The user may still choose an all-users install in the dialog.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\artifacts\installer
OutputBaseFilename=GameDrop-Setup-{#MyAppVersion}
SetupIconFile=..\src\GameDrop.App\Assets\GameDrop.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
MinVersion=6.1sp1

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
; Checked by default so a normal install always leaves a GameDrop icon on
; the desktop. The app also creates the same per-user shortcut on first run
; when it is missing, so portable copies get the icon too.
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"

[Files]
; scripts\build-release.ps1 publishes the app here, drops *.pdb files and adds
; packaging\README.txt and THIRD-PARTY-NOTICES.txt. Both are installed next
; to GameDrop.exe.
Source: "..\artifacts\publish\GameDrop\*"; DestDir: "{app}"; Excludes: "*.pdb,*.xml"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
const
  SHCNE_ASSOCCHANGED = $08000000;
  SHCNF_IDLIST = $0000;

procedure SHChangeNotify(wEventId: Integer; uFlags: Cardinal; dwItem1, dwItem2: Cardinal);
  external 'SHChangeNotify@shell32.dll stdcall';

function CommandPointsToGameDrop(const KeyPath: String): Boolean;
var
  Command: String;
begin
  Result := RegQueryStringValue(HKCU, KeyPath, '', Command)
    and (Pos('gamedrop.exe', Lowercase(Command)) > 0);
end;

{ Removes the per-user magnet default choice, but only while it names
  GameDrop.Magnet. UserChoiceLatest and UserChoice are shared per-user keys:
  a choice owned by another torrent client is never touched (this mirrors
  UserChoiceAssociation.ClearDefault in UserChoiceAssociation.cs). }
function RemoveGameDropMagnetChoice: Boolean;
var
  AssocPath: String;
  IsOurs: Boolean;
  ProgId: String;
begin
  Result := False;
  AssocPath := 'Software\Microsoft\Windows\Shell\Associations\UrlAssociations\magnet';

  IsOurs := False;
  if RegQueryStringValue(HKCU, AssocPath + '\UserChoiceLatest\ProgId', 'ProgId', ProgId) then
    IsOurs := Lowercase(ProgId) = 'gamedrop.magnet';
  if (not IsOurs)
    and RegQueryStringValue(HKCU, AssocPath + '\UserChoiceLatest', 'ProgId', ProgId) then
    IsOurs := Lowercase(ProgId) = 'gamedrop.magnet';
  if IsOurs then
  begin
    if RegKeyExists(HKCU, AssocPath + '\UserChoiceLatest\ProgId') then
      RegDeleteKeyIncludingSubkeys(HKCU, AssocPath + '\UserChoiceLatest\ProgId');
    if RegKeyExists(HKCU, AssocPath + '\UserChoiceLatest') then
      RegDeleteKeyIncludingSubkeys(HKCU, AssocPath + '\UserChoiceLatest');
    Result := True;
  end;

  if RegQueryStringValue(HKCU, AssocPath + '\UserChoice', 'ProgId', ProgId) then
  begin
    if Lowercase(ProgId) = 'gamedrop.magnet' then
    begin
      if RegKeyExists(HKCU, AssocPath + '\UserChoice') then
        RegDeleteKeyIncludingSubkeys(HKCU, AssocPath + '\UserChoice');
      Result := True;
    end;
  end;

  if RegValueExists(
    HKCU,
    'Software\Microsoft\Windows\CurrentVersion\ApplicationAssociationToasts',
    'GameDrop.Magnet_magnet') then
  begin
    RegDeleteValue(
      HKCU,
      'Software\Microsoft\Windows\CurrentVersion\ApplicationAssociationToasts',
      'GameDrop.Magnet_magnet');
    Result := True;
  end;
end;

{ Removes only the per-user registrations GameDrop itself writes (see
  MagnetProtocolRegistrar.cs and UserChoiceAssociation.cs). Another torrent
  client's ProgId and magnet choice are never touched; shared keys (the
  magnet class and the UserChoice keys) are removed only while they still
  point at GameDrop. }
procedure RemoveGameDropRegistryEntries;
var
  Changed: Boolean;
begin
  Changed := False;

  if RemoveGameDropMagnetChoice then
    Changed := True;

  if RegKeyExists(HKCU, 'Software\Classes\GameDrop.Magnet') then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\GameDrop.Magnet');
    Changed := True;
  end;

  if RegKeyExists(HKCU, 'Software\Classes\Applications\GameDrop.exe') then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Applications\GameDrop.exe');
    Changed := True;
  end;

  if RegKeyExists(HKCU, 'Software\GameDrop') then
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\GameDrop');
    Changed := True;
  end;

  if RegValueExists(HKCU, 'Software\RegisteredApplications', 'GameDrop') then
  begin
    RegDeleteValue(HKCU, 'Software\RegisteredApplications', 'GameDrop');
    Changed := True;
  end;

  if CommandPointsToGameDrop('Software\Classes\magnet\shell\open\command') then
  begin
    if RegKeyExists(HKCU, 'Software\Classes\magnet') then
    begin
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\magnet');
      Changed := True;
    end;
  end
  else if RegValueExists(HKCU, 'Software\Classes\magnet\OpenWithProgids', 'GameDrop.Magnet') then
  begin
    RegDeleteValue(HKCU, 'Software\Classes\magnet\OpenWithProgids', 'GameDrop.Magnet');
    Changed := True;
  end;

  if Changed then
    SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, 0, 0);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    RemoveGameDropRegistryEntries;

    { Saved games, settings, cache and logs live outside the install folder.
      Keep them unless the user explicitly asks to delete them. Silent
      uninstalls never touch the data folder. }
    if not UninstallSilent then
    begin
      DataDir := ExpandConstant('{localappdata}\GameDrop');
      if DirExists(DataDir) then
      begin
        if MsgBox(
          'Also delete GameDrop''s local data?' + #13#10 + #13#10 +
          DataDir + #13#10 + #13#10 +
          'This removes saved settings, the transfer list, cached torrent data and logs.' + #13#10 +
          'Choose No to keep them for a future installation.',
          mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        begin
          DelTree(DataDir, True, True, True);
        end;
      end;
    end;
  end;
end;
