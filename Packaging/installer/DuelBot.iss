; Duel Bot one-click installer (Inno Setup 6). Build-Installer.ps1 compiles it:
;   ISCC.exe /DPackageDir=<dist\DuelBot> /DAppVersion=<name> /DOutputName=<file name> DuelBot.iss
; It installs the package folder to %LOCALAPPDATA%\Programs\DuelBot (no admin needed) and does what Setup.ps1 does for a
; zip install, without running any script: the Visual C++ runtime, YGO Omega's location, a name for log exports
; (settings.json) and the desktop shortcuts. An update (settings.json already there) skips the questions and keeps
; settings, duel logs and comments: they aren't in the package, so nothing overwrites them.

#ifndef PackageDir
  #error Pass /DPackageDir=<the unzipped package folder>
#endif
#ifndef AppVersion
  #define AppVersion "dev build"
#endif
#ifndef OutputName
  #define OutputName "DuelBot-Setup"
#endif

[Setup]
AppId={{6F2A4C1E-9B7D-4E35-8C21-D0E5B3A7F914}
AppName=Duel Bot
AppVersion={#AppVersion}
AppVerName=Duel Bot {#AppVersion}
AppPublisher=Omega Edison Duelbot
DefaultDirName={localappdata}\Programs\DuelBot
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableWelcomePage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename={#OutputName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; A running bot locks its files: Windows' Restart Manager offers to close it.
CloseApplications=yes
RestartApplications=no
UninstallDisplayName=Duel Bot
UninstallDisplayIcon={app}\bot\BotTest.exe

[Files]
Source: "{#PackageDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{userdesktop}\Duel Bot"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\Start-DuelBot.ps1"""; \
  WorkingDir: "{app}"; IconFilename: "{code:ShortcutIcon}"; Comment: "Start YGO Omega, the duel bot and the AI Room page"
Name: "{userdesktop}\Duel Bot - Export Logs"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\Export-Logs.ps1"""; \
  WorkingDir: "{app}"; IconFilename: "{code:ShortcutIcon}"; Comment: "Zip the duel logs and comments to send back"

[Run]
; The Visual C++ runtime needs admin: Windows asks for permission (only when it's missing).
Filename: "{tmp}\vc_redist.x64.exe"; Parameters: "/install /quiet /norestart"; Verb: "runas"; \
  Flags: shellexec waituntilterminated; StatusMsg: "Installing the Microsoft Visual C++ runtime..."; Check: VcRuntimeDownloaded
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\Start-DuelBot.ps1"""; \
  WorkingDir: "{app}"; Description: "Start the Duel Bot now"; Flags: postinstall nowait skipifsilent runhidden

[Code]
var
  OmegaPage: TInputFileWizardPage;
  NamePage: TInputQueryWizardPage;
  DownloadPage: TDownloadWizardPage;
  Updating: Boolean;

function SettingsPath: String;
begin
  Result := ExpandConstant('{app}\settings.json');
end;

function NeedsVcRuntime: Boolean;
begin
  Result := not FileExists(ExpandConstant('{sys}\vcruntime140.dll'));
end;

function VcRuntimeDownloaded: Boolean;
begin
  Result := NeedsVcRuntime and FileExists(ExpandConstant('{tmp}c_redist.x64.exe'));
end;

function FindOmega: String;
var
  Candidates: array of String;
  I: Integer;
begin
  Result := '';
  SetArrayLength(Candidates, 3);
  Candidates[0] := ExpandConstant('{commonpf32}\YGO Omega\YGO Omega.exe');
  Candidates[1] := ExpandConstant('{commonpf64}\YGO Omega\YGO Omega.exe');
  Candidates[2] := ExpandConstant('{localappdata}\YGO Omega\YGO Omega.exe');
  for I := 0 to GetArrayLength(Candidates) - 1 do
    if FileExists(Candidates[I]) then
    begin
      Result := Candidates[I];
      Exit;
    end;
end;

function ShortcutIcon(Param: String): String;
begin
  // Omega's icon when we know where it is, else the bot's.
  Result := '';
  if OmegaPage <> nil then Result := Trim(OmegaPage.Values[0]);
  if (Result = '') or not FileExists(Result) then Result := ExpandConstant('{app}\bot\BotTest.exe');
end;

// Keeps letters, digits, _ and - (the name only goes into the export zip's file name).
function CleanName(Value: String): String;
var
  I: Integer;
  C: Char;
begin
  Result := '';
  for I := 1 to Length(Value) do
  begin
    C := Value[I];
    if ((C >= 'A') and (C <= 'Z')) or ((C >= 'a') and (C <= 'z')) or ((C >= '0') and (C <= '9')) or (C = '_') or (C = '-') then
      Result := Result + C;
  end;
  if Result = '' then Result := 'player';
end;

// A JSON string, or null for an empty value (the launcher treats null as "not set").
function JsonString(Value: String): String;
begin
  if Value = '' then
  begin
    Result := 'null';
    Exit;
  end;
  StringChangeEx(Value, '\', '\\', True);
  StringChangeEx(Value, '"', '\"', True);
  Result := '"' + Value + '"';
end;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  Result := True;
end;

procedure InitializeWizard;
begin
  Updating := FileExists(ExpandConstant('{localappdata}\Programs\DuelBot\settings.json'));

  OmegaPage := CreateInputFilePage(wpSelectTasks, 'YGO Omega', 'Where is YGO Omega installed?',
    'The Duel Bot starts YGO Omega for you. If the box is empty, click Browse and pick YGO Omega.exe ' +
    '(or leave it empty and start Omega yourself before the bot).');
  OmegaPage.Add('YGO Omega.exe:', 'YGO Omega|YGO Omega.exe|Programs (*.exe)|*.exe', '.exe');
  OmegaPage.Values[0] := FindOmega;

  NamePage := CreateInputQueryPage(OmegaPage.ID, 'Log exports', 'A name for your log exports',
    'Only used in the export file''s name, so your logs can be told apart.');
  NamePage.Add('Name or nickname:', False);
  NamePage.Values[0] := GetUserNameString;

  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), 'Downloading the Microsoft Visual C++ runtime...', @OnDownloadProgress);
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  // An update keeps the settings it has: no questions.
  Result := Updating and ((PageID = OmegaPage.ID) or (PageID = NamePage.ID));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = wpReady) and NeedsVcRuntime then
  begin
    DownloadPage.Clear;
    DownloadPage.Add('https://aka.ms/vs/17/release/vc_redist.x64.exe', 'vc_redist.x64.exe', '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
      except
        MsgBox('The Visual C++ runtime couldn''t be downloaded (' + GetExceptionMessage + '). ' +
          'The install carries on; if the bot won''t start, install "Visual C++ Redistributable x64" from Microsoft.',
          mbError, MB_OK);
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and not Updating then
    SaveStringToFile(SettingsPath,
      '{' + #13#10 +
      '  "OmegaPath": ' + JsonString(Trim(OmegaPage.Values[0])) + ',' + #13#10 +
      '  "Name": ' + JsonString(CleanName(NamePage.Values[0])) + #13#10 +
      '}' + #13#10, False);
end;
