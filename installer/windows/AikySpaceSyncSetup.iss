; AikySpace Sync - Windows installer (Inno Setup 6). The small PC agent for AikyDoc / AikySpace folder sync.
;
; Build (scripts/package-sync-windows.ps1):
;   ISCC /DMyAppVersion=1.2.3 /DNumericVersion=1.2.3 /DSourceDir=..\..\dist\win-x64\aikyspace-sync
;        [/DDefaultApiBase=https://api.cloudorc.example/ /DDefaultPortalUrl=https://space.example/]
;        installer\windows\AikySpaceSyncSetup.iss
;
; Install - GUI: double-click AikySpaceSyncSetup.exe, paste the connect code (token) from AikySpace / CloudOrc.
; Upgrade: run a newer setup on a connected computer and leave the code empty - the identity stays in ProgramData.
; Install - command line (elevated):
;   AikySpaceSyncSetup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TOKEN=CLB1.xxxx
; Exit codes: 0 ok, 10 the service did not start, 21 installed and running but NOT connected
;             (wrong/expired/used code - connect later with "aikyspace-sync activate <CODE>").
;
; Installs ONE Windows service (LocalSystem, delayed automatic start): AikySpaceSync.
; Only sync: no backup, no watchdog, no status icon. Independent from the CloudOrc Backup Agent and the
; CloudOrc Server Agent (own AppId, service, folders) - both can be on the same computer.
; Sync only uploads: it never deletes or changes files on this computer.
; Uninstall keeps C:\ProgramData\AikySpace\Sync (identity + sync state); files in AikySpace are never touched.

#ifndef MyAppVersion
  #define MyAppVersion "0.0.0-dev"
#endif
; Windows file version must be numeric (X.Y.Z): "1.2.0-beta" -> "1.2.0".
#ifndef NumericVersion
  #define NumericVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\dist\win-x64\aikyspace-sync"
#endif
#ifndef DefaultApiBase
  #define DefaultApiBase ""
#endif
#ifndef DefaultPortalUrl
  #define DefaultPortalUrl ""
#endif

#define MyAppName "AikySpace Sync"
#define MyAppPublisher "AikySpace"
#define AgentServiceName "AikySpaceSync"

[Setup]
; Fixed product id - never change it, upgrades and uninstall depend on it. Different from the Backup
; Agent's and the Server Agent's ids: the products install, upgrade and uninstall independently.
AppId={{DDFA7CA6-3FB7-450A-9E95-5E0B2B773592}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
VersionInfoVersion={#NumericVersion}
VersionInfoProductName={#MyAppName}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription=AikySpace Sync Setup
DefaultDirName={autopf}\AikySpace\Sync
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.14393
Compression=lzma2/max
SolidCompression=yes
OutputDir=Output
OutputBaseFilename=AikySpaceSyncSetup
UninstallDisplayIcon={app}\bin\aikyspace-sync.exe
UninstallDisplayName={#MyAppName}
WizardStyle=modern
CloseApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#SourceDir}\bin\*"; DestDir: "{app}\bin"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\VERSION"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Code]
var
  CodePage: TInputQueryWizardPage;
  ActivationProblem: String;

procedure ExitProcess(uExitCode: UINT);
external 'ExitProcess@kernel32.dll stdcall';

procedure FailInstall(Message: String; ExitCode: Integer);
begin
  if not WizardSilent() then
    MsgBox(Message, mbCriticalError, MB_OK);
  Log(Message);
  ExitProcess(ExitCode);
end;

// /CODE=x, /code x, --code=x, --code x
function GetNamedParam(Name: String): String;
var
  i: Integer;
  p, upperP, upperName: String;
begin
  Result := '';
  upperName := Uppercase(Name);
  for i := 1 to ParamCount do
  begin
    p := ParamStr(i);
    upperP := Uppercase(p);
    if ((upperP = '--' + upperName) or (upperP = '/' + upperName)) and (i < ParamCount) then
    begin
      Result := ParamStr(i + 1);
      Exit;
    end;
    if Copy(upperP, 1, Length(upperName) + 3) = '--' + upperName + '=' then
    begin
      Result := Copy(p, Length(upperName) + 4, MaxInt);
      Exit;
    end;
    if Copy(upperP, 1, Length(upperName) + 2) = '/' + upperName + '=' then
    begin
      Result := Copy(p, Length(upperName) + 3, MaxInt);
      Exit;
    end;
  end;
end;

function RunSc(Args: String): Integer;
var
  ResultCode: Integer;
begin
  if not Exec(ExpandConstant('{sys}\sc.exe'), Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    ResultCode := -1;
  Result := ResultCode;
end;

function ServiceExists(ServiceName: String): Boolean;
begin
  Result := RunSc('query "' + ServiceName + '"') = 0;
end;

// RUNNING, STOP_PENDING or START_PENDING (i.e. not yet fully stopped).
function IsServiceActive(ServiceName: String): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(ExpandConstant('{cmd}'), '/c sc.exe query "' + ServiceName + '" | find "STOPPED" >nul', '',
    SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode <> 0);
end;

procedure StopServiceIfPresent(ServiceName: String);
var
  i: Integer;
begin
  if ServiceExists(ServiceName) then
  begin
    RunSc('stop "' + ServiceName + '"');
    // give it time to release its files
    for i := 1 to 60 do
    begin
      if not IsServiceActive(ServiceName) then
        Break;
      Sleep(1000);
    end;
  end;
end;

procedure DeleteServiceIfPresent(ServiceName: String);
begin
  if ServiceExists(ServiceName) then
    RunSc('delete "' + ServiceName + '"');
end;

procedure InstallOrUpdateService(ServiceName, DisplayName, Description, ExePath: String);
begin
  if not ServiceExists(ServiceName) then
    RunSc('create "' + ServiceName + '" binPath= "\"' + ExePath + '\"" DisplayName= "' + DisplayName + '" start= delayed-auto')
  else
    RunSc('config "' + ServiceName + '" binPath= "\"' + ExePath + '\"" start= delayed-auto');
  RunSc('description "' + ServiceName + '" "' + Description + '"');
  // OS-level restart on crash (this agent has no watchdog service).
  RunSc('failure "' + ServiceName + '" reset= 86400 actions= restart/30000/restart/60000/restart/120000');
  RunSc('failureflag "' + ServiceName + '" 1');
end;

function IsServiceRunning(ServiceName: String): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(ExpandConstant('{cmd}'), '/c sc.exe query "' + ServiceName + '" | find "RUNNING" >nul', '',
    SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function StartServiceAndVerify(ServiceName: String): Boolean;
var
  i: Integer;
begin
  RunSc('start "' + ServiceName + '"');
  Result := False;
  for i := 1 to 30 do
  begin
    if IsServiceRunning(ServiceName) then
    begin
      Result := True;
      Exit;
    end;
    Sleep(1000);
  end;
end;

// Already connected to CloudOrc (enrolled before): an upgrade only replaces the program files.
// The device identity lives in ProgramData and is never touched, so it never asks for a token again.
function IsAlreadyActivated(): Boolean;
begin
  Result := FileExists(ExpandConstant('{commonappdata}\AikySpace\Sync\enrollment.dat'));
end;

function IsEnrollmentToken(Value: String): Boolean;
begin
  Result := Copy(Uppercase(Trim(Value)), 1, 5) = 'CLB1.';
end;

function RunAgent(AgentExe, Args: String): Boolean;
var
  ResultCode: Integer;
begin
  Log('Running: aikyspace-sync ' + Args);
  Result := Exec(AgentExe, Args, ExtractFileDir(AgentExe), SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
  if not Result then
    Log('Exit code: ' + IntToStr(ResultCode));
end;

procedure InitializeWizard();
begin
  // ONE field: the connect code from AikySpace / CloudOrc (it carries the address, nothing else is asked).
  if IsAlreadyActivated() then
    CodePage := CreateInputQueryPage(wpWelcome,
      'This computer is already connected',
      'This computer is already connected to AikySpace. Leave the code empty to only update AikySpace Sync.',
      'To connect it again (for example after it was removed in AikySpace), paste a new connect code. The code starts with CLB1.')
  else
    CodePage := CreateInputQueryPage(wpWelcome,
      'Connect this computer',
      'Paste the connect code from AikySpace (Sync > Add this computer).',
      'The code starts with CLB1. You can also leave it empty and connect later with "aikyspace-sync activate <CODE>". ' +
      'After connecting, choose the folders to sync in AikySpace. Sync only uploads - it never deletes files on this computer.');
  CodePage.Add('Connect code:', False);
  CodePage.Values[0] := GetNamedParam('token');
end;

// The enrollment token (CLB1....) from the page or the command line (/TOKEN=).
function ActivationCode(): String;
begin
  if WizardSilent() or (CodePage = nil) then
    Result := Trim(GetNamedParam('token'))
  else
    Result := Trim(CodePage.Values[0]);
  if not IsEnrollmentToken(Result) then
    Result := '';
end;

// Upgrade of an already connected computer: skip the token page.
function ShouldSkipPage(PageID: Integer): Boolean;
begin
  // Never skipped: a connected computer may need a new token (see InitializeWizard).
  Result := False;
end;

// CloudOrc address kept for "activate later" (the token brings its own address).
function ApiAddress(): String;
begin
  Result := Trim(GetNamedParam('api-base'));
  if Result = '' then
    Result := '{#DefaultApiBase}';
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CodePage <> nil) and (CurPageID = CodePage.ID) and (Trim(CodePage.Values[0]) <> '') and not IsEnrollmentToken(CodePage.Values[0]) then
  begin
    MsgBox('This is not a connect code. Copy it from AikySpace (Sync > Add this computer); it starts with CLB1. Or leave the field empty to connect later.', mbError, MB_OK);
    Result := False;
  end;
end;

// Silent installs report "installed but not activated" with exit code 21 (RMM / scripts check it).
function GetCustomSetupExitCode(): Integer;
begin
  if ActivationProblem <> '' then
    Result := 21
  else
    Result := 0;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  agentExe, code, apiBase, portalUrl, args: String;
  alreadyActivated: Boolean;
begin
  if CurStep = ssInstall then
    StopServiceIfPresent('{#AgentServiceName}');  // release the files before they are replaced

  if CurStep = ssPostInstall then
  begin
    agentExe := ExpandConstant('{app}\bin\aikyspace-sync.exe');
    apiBase := ApiAddress();
    portalUrl := GetNamedParam('portal-url');
    if portalUrl = '' then
      portalUrl := '{#DefaultPortalUrl}';
    alreadyActivated := IsAlreadyActivated();
    code := ActivationCode();
    if alreadyActivated and (code = '') then
      Log('Already connected: upgrading the program only.');

    if (apiBase <> '') and not alreadyActivated and (code = '') then
    begin
      args := 'set-activation --api-base "' + apiBase + '"';
      if portalUrl <> '' then
        args := args + ' --portal-url "' + portalUrl + '"';
      if not RunAgent(agentExe, args) then
        ActivationProblem := 'The AikySpace address was rejected (it must start with https://).';
    end;

    // Connect before the service starts; a failed connect does not stop the installation.
    if (ActivationProblem = '') and (code <> '') then
    begin
      if not RunAgent(agentExe, 'activate "' + code + '" --no-restart') then
        ActivationProblem := 'Connecting failed - the code may be wrong, expired or already used, or AikySpace could not be reached.';
    end;

    InstallOrUpdateService('{#AgentServiceName}', 'AikySpace Sync',
      'Uploads the folders chosen in AikySpace (one way, never deletes local files). Managed from AikySpace.', agentExe);
    if not StartServiceAndVerify('{#AgentServiceName}') then
      FailInstall('The AikySpace Sync service did not start. See C:\ProgramData\AikySpace\Sync\logs.', 10);

    if ActivationProblem <> '' then
    begin
      Log('Installed but not connected: ' + ActivationProblem);
      if not WizardSilent() then
        MsgBox('AikySpace Sync is installed and running, but this computer is not connected yet.' + #13#10#13#10 +
          ActivationProblem + #13#10#13#10 +
          'Create a new connect code in AikySpace (Sync > Add this computer) and run, as Administrator:' + #13#10 +
          '"C:\Program Files\AikySpace\Sync\bin\aikyspace-sync.exe" activate <CODE>', mbInformation, MB_OK);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    StopServiceIfPresent('{#AgentServiceName}');
    DeleteServiceIfPresent('{#AgentServiceName}');
  end;
end;
