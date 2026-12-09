; Setup of the backdafuckup server for Windows. The same setup installs and updates; the steps that are simpler in
; PowerShell are in setup.ps1 next to this file.
; Built by .github/workflows/release.yml:  iscc /DAppVersion=1.2.3 /DSourceDir=..\publish installer\backdafuckup.iss
;
; Silent:  backdafuckup-Setup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART [/PORT=9555] [/PGZIP=<file>]
;          [/PGPASSWORDFILE=<file>] [/NOFIREWALL] [/NFSCLIENTS=<addresses>|*] [/FORCE]
;   /PGZIP           the PostgreSQL ZIP downloaded beforehand, for a server without internet access
;   /PGPASSWORDFILE  a file with the password of the superuser postgres, when this server has a PostgreSQL already
;   /NFSCLIENTS      firewall rules for instant recovery's NFS server, from these addresses (comma-separated) or any (*)
;   /FORCE           update even while sessions run (they are interrupted)
; PostgreSQL's binaries need the Visual C++ 2015-2022 runtime (x64). When vc_redist.x64.exe (Microsoft's installer of
; it) lies next to this file, the setup carries it and runs it if PostgreSQL does not start; the release workflow puts it
; there. Without it, a server that lacks the runtime gets a message that names it.
; Exit codes beyond Inno Setup's own: 8 = the update did not start, the previous version runs again (or could not be
; put back: see the log); 9 = a fresh install did not answer after its start.

#ifndef AppVersion
  #define AppVersion "0.0.0-dev"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish"
#endif

#define ServiceName "backdafuckup"
#if FileExists(AddBackslash(SourcePath) + "vc_redist.x64.exe")
  #define VcRedist
#endif

[Setup]
; The AppId stays the same in every version: by it the setup finds an installation to update.
AppId={{E078FF2C-4D29-4101-98D4-9C321B1C87C5}
AppName=backdafuckup
AppVersion={#AppVersion}
AppVerName=backdafuckup {#AppVersion}
AppPublisher=backdafuckup
AppPublisherURL=https://github.com/erSitzt/backdafuckup
AppSupportURL=https://github.com/erSitzt/backdafuckup/issues
AppUpdatesURL=https://github.com/erSitzt/backdafuckup/releases
; A server that install-service.ps1 put elsewhere (-InstallDir) is updated where its service runs it from.
DefaultDirName={code:AppFolder}
UsePreviousAppDir=no
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows Server 2019 / Windows 10 1809: tar.exe unpacks PostgreSQL.
MinVersion=10.0.17763
OutputDir=..\dist
OutputBaseFilename=backdafuckup-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=backdafuckup.ico
UninstallDisplayIcon={app}\backdafuckup.exe
UninstallDisplayName=backdafuckup
; The service is stopped by the setup after its busy check; the restart manager would end it on its own.
CloseApplications=no
SetupLogging=yes
LicenseFile=..\LICENSE

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[CustomMessages]
english.PortCaption=Server
english.PortDescription=How browsers, agents and proxies reach the server
english.PortLabel=HTTPS port of the console and the API:
english.NfsLabel=Instant recovery: hosts that may reach this server's NFS server (addresses separated by commas, * for any; empty: no firewall rules):
english.PasswordCaption=Catalog database
english.PasswordDescription=This server has a PostgreSQL already
english.PasswordLabel=The setup creates the database backdafuckup in the PostgreSQL on this server. Password of its superuser postgres (used once, not stored):
english.PortInvalid=The HTTPS port must be a number from 1 to 65535.
english.PasswordMissing=Enter the password of PostgreSQL's superuser postgres.
english.FirewallTask=Open the HTTPS port in Windows Firewall
english.Configuring=Setting up the catalog database and the service
english.ConfiguringDetail=The setup downloads PostgreSQL 17 (about 330 MB) and installs it, with the Visual C++ runtime it needs if this server lacks it. This takes a few minutes.
english.ConfiguringDetailExisting=The setup creates the catalog database, writes the configuration and sets up the service.
english.ReadyServer=Server:
english.ReadyPort=HTTPS port %1
english.ReadyPortKept=Port and settings from %1\appsettings.json
english.ReadyCatalog=Catalog database:
english.ReadyCatalogInstall=PostgreSQL 17, downloaded and installed by the setup
english.ReadyCatalogOwn=The PostgreSQL that this setup installed before
english.ReadyCatalogExisting=Database backdafuckup in the PostgreSQL on this server
english.ReadyCatalogKept=As in %1\appsettings.json
english.ReadyNfs=Instant recovery (NFS) from: %1
english.ReadyNfsNone=Instant recovery (NFS): no firewall rules
english.ReadyUpdate=Update:
english.ReadyUpdateStop=The service stops and starts again with the new version.
english.ReadyUpdateKept=The installed version is kept in %1.previous.
english.ReadyUpdateStays=Configuration and catalog stay as they are.
english.Stopping=Stopping the running server
english.StartingServer=Starting the server and waiting until it answers (up to 3 minutes) ...
english.StoppingDetail=Keeping the installed version in %1.previous
english.ConfigureFailed=The setup could not set up the server:%n%n%1%n%nThe setup's log has the details.
english.BusySessions=Sessions run on this server. An update restarts the service and interrupts them.
english.BusyInstant=Instant recoveries run on this server. Their VMs' disks pause while the service restarts (about half a minute) and continue afterwards.
english.BusyUnknown=The setup cannot tell whether sessions run.
english.BusyCheckAgain=Check again
english.BusyContinue=Update anyway
english.BusyCancel=Cancel
english.BusySilent=Not updated: %1 (run the setup with /FORCE to update anyway).
english.StopFailed=The running server could not be stopped:%n%n%1
english.StartFailedFresh=The server did not answer within 3 minutes after its start. Its log is in %1\logs.
english.StartFailedUpdate=The new version did not answer within 3 minutes after its start. Its log is in %1\logs.%n%nPut the previous version back? If the new version updated the catalog database already, the previous one may not start with it; then restore the catalog backup you made before the update.
english.Restored=The previous version runs again.
english.RestoreFailed=Putting the previous version back failed:%n%n%1
english.FinishedFreshToken=backdafuckup runs.%n%nOpen %1. The setup token for the first sign-in is in%n%2
english.FinishedFreshSignIn=backdafuckup runs.%n%nOpen %1 and sign in.
english.FinishedSuperuser=The password of PostgreSQL's superuser postgres is in %1.
english.FinishedUpdate=backdafuckup {#AppVersion} runs. Its previous version is kept in %1.previous.
english.OpenConsole=Open the console
english.DeleteData=Also delete the configuration, the key ring, the certificate and the logs in %1?%n%nWithout the key ring, stored passwords cannot be read again. The catalog in PostgreSQL and the repositories stay either way.
english.DeleteDataSuperuser=The folder also holds the password of the superuser postgres of the PostgreSQL that the setup installed. PostgreSQL stays installed, and a new setup needs that password.
german.PortCaption=Server
german.PortDescription=Wie Browser, Agents und Proxies den Server erreichen
german.PortLabel=HTTPS-Port der Konsole und der API:
german.NfsLabel=Instant Recovery: Hosts, die den NFS-Server dieses Servers erreichen dürfen (Adressen durch Kommas getrennt, * für alle; leer: keine Firewall-Regeln):
german.PasswordCaption=Katalogdatenbank
german.PasswordDescription=Auf diesem Server gibt es bereits ein PostgreSQL
german.PasswordLabel=Das Setup legt die Datenbank backdafuckup im PostgreSQL dieses Servers an. Passwort seines Superusers postgres (wird einmal verwendet, nicht gespeichert):
german.PortInvalid=Der HTTPS-Port muss eine Zahl von 1 bis 65535 sein.
german.PasswordMissing=Geben Sie das Passwort des PostgreSQL-Superusers postgres ein.
german.FirewallTask=Den HTTPS-Port in der Windows-Firewall freigeben
german.Configuring=Katalogdatenbank und Dienst werden eingerichtet
german.ConfiguringDetail=Das Setup lädt PostgreSQL 17 herunter (etwa 330 MB) und installiert es, dazu die Visual-C++-Laufzeit, falls sie auf diesem Server fehlt. Das dauert einige Minuten.
german.ConfiguringDetailExisting=Das Setup legt die Katalogdatenbank an, schreibt die Konfiguration und richtet den Dienst ein.
german.ReadyServer=Server:
german.ReadyPort=HTTPS-Port %1
german.ReadyPortKept=Port und Einstellungen aus %1\appsettings.json
german.ReadyCatalog=Katalogdatenbank:
german.ReadyCatalogInstall=PostgreSQL 17, vom Setup heruntergeladen und installiert
german.ReadyCatalogOwn=Das PostgreSQL, das dieses Setup schon installiert hat
german.ReadyCatalogExisting=Datenbank backdafuckup im PostgreSQL dieses Servers
german.ReadyCatalogKept=Wie in %1\appsettings.json
german.ReadyNfs=Instant Recovery (NFS) von: %1
german.ReadyNfsNone=Instant Recovery (NFS): keine Firewall-Regeln
german.ReadyUpdate=Update:
german.ReadyUpdateStop=Der Dienst stoppt und startet mit der neuen Version neu.
german.ReadyUpdateKept=Die installierte Version bleibt in %1.previous erhalten.
german.ReadyUpdateStays=Konfiguration und Katalog bleiben, wie sie sind.
german.Stopping=Der laufende Server wird gestoppt
german.StartingServer=Der Server startet; das Setup wartet, bis er antwortet (bis zu 3 Minuten) ...
german.StoppingDetail=Die installierte Version bleibt in %1.previous erhalten
german.ConfigureFailed=Das Setup konnte den Server nicht einrichten:%n%n%1%n%nDetails stehen im Protokoll des Setups.
german.BusySessions=Auf diesem Server laufen Sessions. Ein Update startet den Dienst neu und unterbricht sie.
german.BusyInstant=Auf diesem Server laufen Instant Recoveries. Die Datenträger ihrer VMs pausieren, während der Dienst neu startet (etwa eine halbe Minute), und laufen danach weiter.
german.BusyUnknown=Das Setup kann nicht feststellen, ob Sessions laufen.
german.BusyCheckAgain=Erneut prüfen
german.BusyContinue=Trotzdem aktualisieren
german.BusyCancel=Abbrechen
german.BusySilent=Nicht aktualisiert: %1 (mit /FORCE aktualisiert das Setup trotzdem).
german.StopFailed=Der laufende Server konnte nicht gestoppt werden:%n%n%1
german.StartFailedFresh=Der Server hat nach seinem Start 3 Minuten lang nicht geantwortet. Sein Protokoll liegt in %1\logs.
german.StartFailedUpdate=Die neue Version hat nach ihrem Start 3 Minuten lang nicht geantwortet. Ihr Protokoll liegt in %1\logs.%n%nDie vorherige Version zurückholen? Hat die neue Version die Katalogdatenbank schon aktualisiert, startet die vorherige damit unter Umständen nicht; stellen Sie dann die Katalogsicherung von vor dem Update wieder her.
german.Restored=Die vorherige Version läuft wieder.
german.RestoreFailed=Die vorherige Version konnte nicht zurückgeholt werden:%n%n%1
german.FinishedFreshToken=backdafuckup läuft.%n%nÖffnen Sie %1. Das Setup-Token für die erste Anmeldung steht in%n%2
german.FinishedFreshSignIn=backdafuckup läuft.%n%nÖffnen Sie %1 und melden Sie sich an.
german.FinishedSuperuser=Das Passwort des PostgreSQL-Superusers postgres steht in %1.
german.FinishedUpdate=backdafuckup {#AppVersion} läuft. Die vorherige Version bleibt in %1.previous erhalten.
german.OpenConsole=Die Konsole öffnen
german.DeleteData=Auch die Konfiguration, den Schlüsselbund, das Zertifikat und die Protokolle in %1 löschen?%n%nOhne den Schlüsselbund lassen sich gespeicherte Passwörter nicht mehr lesen. Der Katalog in PostgreSQL und die Repositories bleiben in jedem Fall erhalten.
german.DeleteDataSuperuser=Der Ordner enthält auch das Passwort des Superusers postgres des PostgreSQL, das das Setup installiert hat. PostgreSQL bleibt installiert, und ein neues Setup braucht dieses Passwort.

[Tasks]
Name: "firewall"; Description: "{cm:FirewallTask}"; Check: IsFreshInstall

[InstallDelete]
; An update replaces the program folder as a whole: no file of the previous version stays behind.
Type: filesandordirs; Name: "{app}\*"; Check: IsUpdate

[UninstallDelete]
; The update's clean-up above also removes the uninstall log, and the new log no longer records that the setup created
; the program folder: without this line an uninstall after an update would leave it behind, empty.
Type: dirifempty; Name: "{app}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "install-service.ps1"; Flags: recursesubdirs createallsubdirs ignoreversion
Source: "setup.ps1"; DestDir: "{app}"; Flags: ignoreversion
#ifdef VcRedist
Source: "vc_redist.x64.exe"; Flags: dontcopy
#endif

[Run]
Filename: "{code:ConsoleUrl}"; Description: "{cm:OpenConsole}"; Flags: postinstall shellexec skipifsilent nowait

[Code]
var
  FreshInstall, ConfigExists, PostgresExists, OwnPostgres: Boolean;
  ExitCodeAfterInstall: Integer;
  PortPage, PasswordPage: TInputQueryWizardPage;
  HttpsPort: String;

function AppFolder(Param: String): String;
var
  ImagePath: String;
  Quote: Integer;
begin
  Result := ExpandConstant('{autopf}\backdafuckup');
  if not RegQueryStringValue(HKLM, 'SYSTEM\CurrentControlSet\Services\{#ServiceName}', 'ImagePath', ImagePath) then
    Exit;
  ImagePath := Trim(ImagePath);
  // "C:\...\backdafuckup.exe" with or without quotes, perhaps followed by arguments.
  if Copy(ImagePath, 1, 1) = '"' then
  begin
    Delete(ImagePath, 1, 1);
    Quote := Pos('"', ImagePath);
    if Quote > 0 then
      ImagePath := Copy(ImagePath, 1, Quote - 1);
  end;
  if CompareText(ExtractFileName(ImagePath), 'backdafuckup.exe') = 0 then
    Result := ExtractFileDir(ImagePath);
end;

function DataDir(): String;
begin
  Result := ExpandConstant('{commonappdata}\backdafuckup');
end;

function RunHidden(const FileName, Params: String): Integer;
var
  Code: Integer;
begin
  if not Exec(FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;
  Result := Code;
end;

function ServiceExists(const Name: String): Boolean;
begin
  Result := RunHidden(ExpandConstant('{sys}\sc.exe'), 'query ' + Name) = 0;
end;

function AnyPostgresService(): Boolean;
begin
  // sc.exe gives the services only as text; find sets the exit code.
  Result := RunHidden(ExpandConstant('{cmd}'), '/c sc query state= all | find /i "SERVICE_NAME: postgresql"') = 0;
end;

function IsFreshInstall(): Boolean;
begin
  Result := FreshInstall;
end;

function IsUpdate(): Boolean;
begin
  Result := not FreshInstall;
end;

function SilentParam(const Name: String): Boolean;
begin
  Result := Pos('/' + Name, Uppercase(GetCmdTail())) > 0;
end;

function PortValue(): String;
begin
  if WizardSilent() or (PortPage = nil) then
    Result := ExpandConstant('{param:PORT|9555}')
  else
    Result := Trim(PortPage.Values[0]);
end;

function NfsClients(): String;
begin
  if WizardSilent() or (PortPage = nil) then
    Result := ExpandConstant('{param:NFSCLIENTS|}')
  else
    Result := Trim(PortPage.Values[1]);
end;

function NeedsPassword(): Boolean;
begin
  Result := FreshInstall and (not ConfigExists) and PostgresExists and (not OwnPostgres);
end;

function InitializeSetup(): Boolean;
begin
  // An update keeps the port, the catalog and the service's settings; the pages for them are skipped.
  FreshInstall := not ServiceExists('{#ServiceName}');
  ConfigExists := FileExists(DataDir() + '\appsettings.json');
  PostgresExists := AnyPostgresService();
  // A PostgreSQL that an earlier run of this setup installed: its superuser's password is known.
  OwnPostgres := FileExists(DataDir() + '\postgres-superuser.txt');
  HttpsPort := ExpandConstant('{param:PORT|9555}');
  Result := True;
end;

procedure InitializeWizard();
begin
  PortPage := CreateInputQueryPage(wpLicense, CustomMessage('PortCaption'), CustomMessage('PortDescription'), '');
  PortPage.Add(CustomMessage('PortLabel'), False);
  PortPage.Add(CustomMessage('NfsLabel'), False);
  PortPage.Values[0] := ExpandConstant('{param:PORT|9555}');
  PortPage.Values[1] := ExpandConstant('{param:NFSCLIENTS|}');

  PasswordPage := CreateInputQueryPage(PortPage.ID, CustomMessage('PasswordCaption'), CustomMessage('PasswordDescription'), '');
  PasswordPage.Add(CustomMessage('PasswordLabel'), True);
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if PageID = PortPage.ID then
    Result := (not FreshInstall) or ConfigExists
  else if PageID = PasswordPage.ID then
    Result := not NeedsPassword();
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Number: Integer;
begin
  Result := True;
  if CurPageID = PortPage.ID then
  begin
    Number := StrToIntDef(PortValue(), 0);
    Result := (Number > 0) and (Number < 65536);
    if not Result then
      MsgBox(CustomMessage('PortInvalid'), mbError, MB_OK)
    else
      HttpsPort := PortValue();
  end
  else if CurPageID = PasswordPage.ID then
  begin
    Result := PasswordPage.Values[0] <> '';
    if not Result then
      MsgBox(CustomMessage('PasswordMissing'), mbError, MB_OK);
  end;
end;

{ What the setup is going to do, on the page before "Install". }
function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  Catalog: String;
begin
  if not FreshInstall then
    // One line each: the memo does not wrap.
    Result := CustomMessage('ReadyUpdate') + NewLine + Space + CustomMessage('ReadyUpdateStop') + NewLine + Space +
      FmtMessage(CustomMessage('ReadyUpdateKept'), [ExpandConstant('{app}')]) + NewLine + Space + CustomMessage('ReadyUpdateStays')
  else
  begin
    if ConfigExists then
      Result := CustomMessage('ReadyServer') + NewLine + Space + FmtMessage(CustomMessage('ReadyPortKept'), [DataDir()])
    else
    begin
      Result := CustomMessage('ReadyServer') + NewLine + Space + FmtMessage(CustomMessage('ReadyPort'), [HttpsPort]) + NewLine + Space;
      if NfsClients() <> '' then
        Result := Result + FmtMessage(CustomMessage('ReadyNfs'), [NfsClients()])
      else
        Result := Result + CustomMessage('ReadyNfsNone');
    end;
    if ConfigExists then
      Catalog := FmtMessage(CustomMessage('ReadyCatalogKept'), [DataDir()])
    else if OwnPostgres then
      Catalog := CustomMessage('ReadyCatalogOwn')
    else if PostgresExists then
      Catalog := CustomMessage('ReadyCatalogExisting')
    else
      Catalog := CustomMessage('ReadyCatalogInstall');
    Result := Result + NewLine + NewLine + CustomMessage('ReadyCatalog') + NewLine + Space + Catalog;
  end;
  if MemoTasksInfo <> '' then
    Result := Result + NewLine + NewLine + MemoTasksInfo;
end;

{ setup.ps1 }

function StepLog(): String;
begin
  Result := ExpandConstant('{tmp}\setup-steps.log');
end;

function StepOut(const Step: String): String;
begin
  Result := ExpandConstant('{tmp}\setup-' + Step + '.txt');
end;

function StepText(const Step: String): String;
var
  Lines: TArrayOfString;
  I: Integer;
begin
  Result := '';
  if LoadStringsFromFile(StepOut(Step), Lines) then
    for I := 0 to GetArrayLength(Lines) - 1 do
      if Trim(Lines[I]) <> '' then
      begin
        if Result <> '' then
          Result := Result + #13#10;
        Result := Result + Lines[I];
      end;
end;

{ The last "ERROR: ..." line of a step, without its prefix. }
function StepError(const Step: String): String;
var
  Lines: TArrayOfString;
  I: Integer;
begin
  Result := 'see the log';
  if LoadStringsFromFile(StepOut(Step), Lines) then
    for I := 0 to GetArrayLength(Lines) - 1 do
      if Pos('ERROR: ', Lines[I]) = 1 then
        Result := Copy(Lines[I], 8, Length(Lines[I]));
end;

function RunStep(const Script, Step, Params: String): Integer;
var
  Lines: TArrayOfString;
  I, Code: Integer;
begin
  DeleteFile(StepOut(Step));
  // The parameters name only values and files, never a password.
  Log('setup.ps1 -Step ' + Step + ' ' + Params);
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + Script + '" -Step ' + Step +
    ' -AppDir "' + ExpandConstant('{app}') + '" -Log "' + StepLog() + '" -Out "' + StepOut(Step) + '" ' + Params,
    '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;
  Result := Code;
  if LoadStringsFromFile(StepLog(), Lines) then
  begin
    for I := 0 to GetArrayLength(Lines) - 1 do
      Log('  ' + Lines[I]);
    DeleteFile(StepLog());
  end;
  Log(Format('setup.ps1 -Step %s: exit code %d', [Step, Result]));
end;

function SetupStep(const Step, Params: String): Integer;
begin
  Result := RunStep(ExpandConstant('{tmp}\setup.ps1'), Step, Params);
end;

{ Fresh install: the catalog database, the configuration, the service and the firewall, before any file is copied:
  if it fails, the setup stops without leaving a half-installed server. }
function Configure(): String;
var
  Params, PasswordFile: String;
  Progress: TOutputProgressWizardPage;
begin
  Result := '';
  Params := '';
  // An existing appsettings.json keeps its port.
  if not ConfigExists then
    Params := '-Port ' + HttpsPort;
  if PostgresExists and not OwnPostgres then
  begin
    Params := Params + ' -Postgres existing';
    if WizardSilent() then
      PasswordFile := ExpandConstant('{param:PGPASSWORDFILE|}')
    else
    begin
      PasswordFile := ExpandConstant('{tmp}\pg-superuser.txt');
      SaveStringToFile(PasswordFile, PasswordPage.Values[0], False);
    end;
    Params := Params + ' -PostgresPasswordFile "' + PasswordFile + '"';
  end
  else
  begin
    Params := Params + ' -Postgres install';
#ifdef VcRedist
    ExtractTemporaryFile('vc_redist.x64.exe');
    Params := Params + ' -VcRedist "' + ExpandConstant('{tmp}\vc_redist.x64.exe') + '"';
#endif
  end;
  if ExpandConstant('{param:PGZIP|}') <> '' then
    Params := Params + ' -PostgresZip "' + ExpandConstant('{param:PGZIP|}') + '"';
  if (WizardSilent() and not SilentParam('NOFIREWALL')) or ((not WizardSilent()) and WizardIsTaskSelected('firewall')) then
    Params := Params + ' -Firewall';
  if NfsClients() <> '' then
    Params := Params + ' -NfsClients "' + NfsClients() + '"';

  if PostgresExists then
    Progress := CreateOutputProgressPage(CustomMessage('Configuring'), CustomMessage('ConfiguringDetailExisting'))
  else
    Progress := CreateOutputProgressPage(CustomMessage('Configuring'), CustomMessage('ConfiguringDetail'));
  Progress.Show();
  try
    if SetupStep('Configure', Params) <> 0 then
      Result := FmtMessage(CustomMessage('ConfigureFailed'), [StepError('Configure')]);
  finally
    Progress.Hide();
    if not WizardSilent() then
      DeleteFile(ExpandConstant('{tmp}\pg-superuser.txt'));
  end;
end;

{ Update: what a restart would interrupt; the user decides, silent runs only go on with /FORCE. }
function BusyCheck(): String;
var
  Code, Answer: Integer;
  Why: String;
begin
  Result := '';
  while True do
  begin
    Code := SetupStep('Busy', '');
    if Code = 0 then
      Exit;
    case Code of
      3: Why := CustomMessage('BusySessions');
      4: Why := CustomMessage('BusyInstant');
    else
      Why := CustomMessage('BusyUnknown');
    end;
    if WizardSilent() then
    begin
      if SilentParam('FORCE') then
      begin
        Log('/FORCE: updating although: ' + Why);
        Exit;
      end;
      Result := FmtMessage(CustomMessage('BusySilent'), [Why + ' ' + StepText('Busy')]);
      Exit;
    end;
    if Code = 3 then
      // Running sessions: wait for them, or cancel. Interrupting them is for /FORCE only.
      // (No line of the code may start with "[": the compiler reads it as a section.)
      Answer := TaskDialogMsgBox(Why, StepText('Busy'), mbError, MB_RETRYCANCEL, [CustomMessage('BusyCheckAgain'), CustomMessage('BusyCancel')], 0)
    else
    begin
      Answer := TaskDialogMsgBox(Why, StepText('Busy'), mbConfirmation, MB_ABORTRETRYIGNORE, [CustomMessage('BusyCancel'), CustomMessage('BusyCheckAgain'), CustomMessage('BusyContinue')], 0);
      if Answer = IDIGNORE then
        Exit;
    end;
    if Answer <> IDRETRY then
    begin
      Result := Why;
      Exit;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Progress: TOutputProgressWizardPage;
begin
  ExtractTemporaryFile('setup.ps1');
  if FreshInstall then
  begin
    Result := Configure();
    Exit;
  end;

  Result := BusyCheck();
  if Result <> '' then
    Exit;

  Progress := CreateOutputProgressPage(CustomMessage('Stopping'), FmtMessage(CustomMessage('StoppingDetail'), [ExpandConstant('{app}')]));
  Progress.Show();
  try
    if SetupStep('Stop', '') <> 0 then
      Result := FmtMessage(CustomMessage('StopFailed'), [StepError('Stop')])
    else if SetupStep('Save', '') <> 0 then
    begin
      Result := StepError('Save');
      // Nothing was replaced yet: the installed version runs on.
      SetupStep('Start', '');
    end;
  finally
    Progress.Hide();
  end;
end;

function PortFromStart(): String;
var
  Lines: TArrayOfString;
  I: Integer;
begin
  Result := HttpsPort;
  if LoadStringsFromFile(StepOut('Start'), Lines) then
    for I := 0 to GetArrayLength(Lines) - 1 do
      if Pos('port=', Lines[I]) = 1 then
        Result := Copy(Lines[I], 6, Length(Lines[I]));
end;

function ConsoleUrl(Param: String): String;
begin
  Result := 'https://' + GetComputerNameString() + ':' + PortFromStart() + '/';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep <> ssPostInstall then
    Exit;
  // The bar is full by now; the first start of a new catalog takes a while.
  WizardForm.StatusLabel.Caption := CustomMessage('StartingServer');
  WizardForm.FilenameLabel.Caption := '';
  if SetupStep('Start', '') = 0 then
    Exit;
  if FreshInstall then
  begin
    ExitCodeAfterInstall := 9;
    if not WizardSilent() then
      MsgBox(FmtMessage(CustomMessage('StartFailedFresh'), [DataDir()]), mbError, MB_OK);
    Exit;
  end;
  // An update that does not come up: back to the previous version (asked; silent runs do it right away).
  ExitCodeAfterInstall := 8;
  if WizardSilent() or (MsgBox(FmtMessage(CustomMessage('StartFailedUpdate'), [DataDir()]), mbError, MB_YESNO) = IDYES) then
  begin
    if SetupStep('Restore', '') = 0 then
    begin
      Log('The previous version runs again.');
      if not WizardSilent() then
        MsgBox(CustomMessage('Restored'), mbInformation, MB_OK);
    end
    else if not WizardSilent() then
      MsgBox(FmtMessage(CustomMessage('RestoreFailed'), [StepError('Restore')]), mbError, MB_OK);
  end;
end;

{ A software distribution learns from the exit code that the server is not what was asked for. }
function GetCustomSetupExitCode(): Integer;
begin
  Result := ExitCodeAfterInstall;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Text: String;
begin
  if CurPageID <> wpFinished then
    Exit;
  if not FreshInstall then
    Text := FmtMessage(CustomMessage('FinishedUpdate'), [ExpandConstant('{app}')])
  else
  begin
    // The server writes the token only while no user exists: a catalog used before has its users already.
    if FileExists(DataDir() + '\setup-token') then
      Text := FmtMessage(CustomMessage('FinishedFreshToken'), [ConsoleUrl(''), DataDir() + '\setup-token'])
    else
      Text := FmtMessage(CustomMessage('FinishedFreshSignIn'), [ConsoleUrl('')]);
    if FileExists(DataDir() + '\postgres-superuser.txt') and not (PostgresExists and not OwnPostgres) then
      Text := Text + #13#10#13#10 + FmtMessage(CustomMessage('FinishedSuperuser'), [DataDir() + '\postgres-superuser.txt']);
  end;
  WizardForm.FinishedLabel.Caption := Text;
  // A longer text pushes the "Open the console" box down instead of running under it.
  WizardForm.FinishedLabel.AdjustHeight();
  WizardForm.RunList.Top := WizardForm.FinishedLabel.Top + WizardForm.FinishedLabel.Height + ScaleY(12);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Question: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    // Stops and deletes the service and its firewall rules while setup.ps1 is still there.
    RunStep(ExpandConstant('{app}\setup.ps1'), 'Uninstall', '');
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    DelTree(ExpandConstant('{app}.previous'), True, True, True);
    // Never in a silent uninstall: without the key ring, stored passwords are lost.
    if DirExists(DataDir()) and (not UninstallSilent()) then
    begin
      Question := FmtMessage(CustomMessage('DeleteData'), [DataDir()]);
      if FileExists(DataDir() + '\postgres-superuser.txt') then
        Question := Question + #13#10#13#10 + CustomMessage('DeleteDataSuperuser');
      if MsgBox(Question, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(DataDir(), True, True, True);
    end;
  end;
end;
