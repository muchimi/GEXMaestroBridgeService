#define AppName "GEX Maestro Bridge"
#ifndef AppVersion
#define AppVersion "0.1.9"
#endif
#define SetupRevision "1"
#define SetupVersion AppVersion + "." + SetupRevision
#ifndef PayloadDir
#define PayloadDir AddBackslash(SourcePath) + "..\payload"
#endif
[Setup]
AppId={{D26DA10A-73A7-482A-A711-6B7E04C8D8A0}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=EMCS
#ifdef BridgeSigning
SignTool=gexbridge
SignedUninstaller=yes
#endif
VersionInfoVersion={#SetupVersion}
VersionInfoTextVersion={#SetupVersion}
DefaultDirName={autopf}\GEXMaestroBridge
DefaultGroupName=GEX Maestro Bridge
OutputDir=..\artifacts\installer
OutputBaseFilename=GEXMaestroBridgeSetup-{#AppVersion}-x64
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\MaestroOscService\gex.ico
LicenseFile=..\licenses\GPL-3.0.txt
DisableProgramGroupPage=yes
CloseApplications=yes
RestartApplications=no
UsePreviousTasks=no
[Tasks]
Name: "gexrail"; Description: "Install the gex-rail virtual train cab"; GroupDescription: "Optional controllers:"
[Files]
Source: "upgrade.ps1"; Flags: dontcopy
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Excludes: "appsettings.json,devices.json,devices.mock.json"; Flags: recursesubdirs createallsubdirs ignoreversion
Source: "{#PayloadDir}\appsettings.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall
Source: "configure.ps1"; DestDir: "{app}\installer"; Flags: ignoreversion
Source: "configure.cmd"; DestDir: "{app}\installer"; Flags: ignoreversion
Source: "upgrade.ps1"; DestDir: "{app}\installer"; Flags: ignoreversion
Source: "upgrade.cmd"; DestDir: "{app}\installer"; Flags: ignoreversion
Source: "install-rail.ps1"; DestDir: "{app}\installer"; Flags: ignoreversion
[UninstallDelete]
Type: files; Name: "{app}\gex-rail.install"
[Icons]
Name: "{autoprograms}\GEX Maestro Bridge Console"; Filename: "{app}\GEXMaestroBridgeService.exe"; Check: IsConsole
Name: "{autoprograms}\Uninstall GEX Maestro Bridge"; Filename: "{uninstallexe}"
[Code]
var
  SetupPage: TInputOptionWizardPage;
  NetworkPage, WarningPage: TWizardPage;
  ListenPort, SendPort, HostIP: TNewEdit;
  RemoteBox, ServiceBox, FirewallBox, AnyBox: TNewCheckBox;
  WarningText: TNewStaticText;
  UpgradePrepared: Boolean;
  UpgradeFailed: Boolean;
  RailSetupFailed: Boolean;
  PreserveSettingsOnUninstall: Boolean;
  UninstallSettings: AnsiString;

function UsingCustomSetup: Boolean;
begin
  Result := SetupPage.SelectedValueIndex = 1;
end;

function IsConsole: Boolean;
begin
  if UpgradePrepared then
    Result := not RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\GEXMaestroBridgeService')
  else
    Result := UsingCustomSetup and not ServiceBox.Checked;
end;

function ValidPort(S: String): Boolean;
var
  N: Integer;
begin
  // StrToIntDef returns -1 if the string is invalid or letters are passed
  N := StrToIntDef(Trim(S), -1);

  // Now safely evaluate the network port boundaries
  Result := (N >= 1) and (N <= 65535);
end;



function ShouldSkipPage(PageID: Integer): Boolean;
var Upgrading: Boolean;
begin
  Result := False;
  if (PageID = SetupPage.ID) or (PageID = NetworkPage.ID) then begin
    Upgrading := FileExists(AddBackslash(WizardDirValue) + 'GEXMaestroBridgeService.exe');
    Result := Upgrading or ((PageID = NetworkPage.ID) and not UsingCustomSetup);
  end;
end;

procedure UpdateRemoteControls(Sender: TObject);
begin
  HostIP.Enabled := RemoteBox.Checked;
  FirewallBox.Enabled := RemoteBox.Checked;
  AnyBox.Enabled := RemoteBox.Checked and FirewallBox.Checked;
end;

procedure AddNetworkLabel(Caption: String; X, Y: Integer);
var LabelControl: TNewStaticText;
begin
  LabelControl := TNewStaticText.Create(NetworkPage);
  LabelControl.Parent := NetworkPage.Surface;
  LabelControl.Caption := Caption;
  LabelControl.Left := ScaleX(X);
  LabelControl.Top := ScaleY(Y);
end;

procedure InitializeWizard;
begin
  WarningPage := CreateCustomPage(wpWelcome, 'Administrator access and security', 'GEX Maestro Bridge Setup {#SetupVersion}');
  WarningText := TNewStaticText.Create(WarningPage);
  WarningText.Parent := WarningPage.Surface;
  WarningText.SetBounds(0, 8, WarningPage.SurfaceWidth, 180);
  WarningText.AutoSize := False;
  WarningText.WordWrap := True;
  WarningText.Caption := 'Administrator rights are required to install HIDMaestro driver components, register a Windows Service, and change Windows Firewall rules.' + #13#10#13#10 + 'Service mode runs as LocalSystem. HIDMaestro is a third-party open-source dependency.';
  SetupPage := CreateInputOptionPage(wpSelectDir, 'Setup type', 'Choose how to configure the bridge',
    'Use the local setup when GremlinEx and the bridge run on the same computer.', True, False);
  SetupPage.Add('&Local setup (recommended)');
  SetupPage.Add('&Custom setup');
  SetupPage.SelectedValueIndex := 0;
  NetworkPage := CreateCustomPage(SetupPage.ID, 'Custom setup', 'Choose the operating mode, OSC ports, and firewall access');
  ServiceBox := TNewCheckBox.Create(NetworkPage);
  ServiceBox.Parent := NetworkPage.Surface;
  ServiceBox.SetBounds(0, 0, NetworkPage.SurfaceWidth, ScaleY(22));
  ServiceBox.Caption := 'Run as a Windows service (clear for console mode)';
  ServiceBox.Checked := True;
  AddNetworkLabel('OSC receive port', 0, 30);
  ListenPort := TNewEdit.Create(NetworkPage);
  ListenPort.Parent := NetworkPage.Surface;
  ListenPort.SetBounds(0, ScaleY(48), ScaleX(90), ScaleY(23));
  ListenPort.Text := '8010';
  AddNetworkLabel('OSC reply port', 135, 30);
  SendPort := TNewEdit.Create(NetworkPage);
  SendPort.Parent := NetworkPage.Surface;
  SendPort.SetBounds(ScaleX(135), ScaleY(48), ScaleX(90), ScaleY(23));
  SendPort.Text := '8011';
  RemoteBox := TNewCheckBox.Create(NetworkPage);
  RemoteBox.Parent := NetworkPage.Surface;
  RemoteBox.SetBounds(0, ScaleY(82), NetworkPage.SurfaceWidth, ScaleY(22));
  RemoteBox.Caption := 'GremlinEx runs on another computer';
  AddNetworkLabel('GremlinEx IPv4 address', 0, 112);
  HostIP := TNewEdit.Create(NetworkPage);
  HostIP.Parent := NetworkPage.Surface;
  HostIP.SetBounds(ScaleX(135), ScaleY(108), ScaleX(135), ScaleY(23));
  HostIP.Text := '127.0.0.1';
  FirewallBox := TNewCheckBox.Create(NetworkPage);
  FirewallBox.Parent := NetworkPage.Surface;
  FirewallBox.SetBounds(0, ScaleY(135), NetworkPage.SurfaceWidth, ScaleY(22));
  FirewallBox.Caption := 'Create inbound UDP firewall rule';
  FirewallBox.Checked := True;
  AnyBox := TNewCheckBox.Create(NetworkPage);
  AnyBox.Parent := NetworkPage.Surface;
  AnyBox.SetBounds(0, ScaleY(159), NetworkPage.SurfaceWidth, ScaleY(22));
  AnyBox.Caption := 'Allow connections from any remote IP in Windows Firewall';
  RemoteBox.OnClick := @UpdateRemoteControls;
  FirewallBox.OnClick := @UpdateRemoteControls;
  UpdateRemoteControls(nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = NetworkPage.ID then begin
    if not ValidPort(ListenPort.Text) or not ValidPort(SendPort.Text) then begin
      MsgBox('UDP ports must be between 1 and 65535.', mbError, MB_OK);
      Result := False;
    end else if RemoteBox.Checked and (Trim(HostIP.Text) = '') then begin
      MsgBox('Enter the GremlinEx host IPv4 address.', mbError, MB_OK);
      Result := False;
    end else if RemoteBox.Checked and AnyBox.Checked and FirewallBox.Checked then
      Result := MsgBox('Allow UDP from ANY remote address?', mbConfirmation, MB_YESNO) = IDYES;
  end;
end;

function PsQuote(S: String): String;
begin
  Result := '"' + S + '"';
end;

function RunUpgrade(Action: String; var FailureText: String): Boolean;
var Params, CmdArgs, LogPath: String; OutputText: AnsiString; ResultCode: Integer;
begin
  FailureText := '';
  LogPath := ExpandConstant('{tmp}\upgrade-' + Action + '.log');
  if FileExists(LogPath) then DeleteFile(LogPath);
  Params := '-NoProfile -ExecutionPolicy Bypass -File ' +
    PsQuote(ExpandConstant('{tmp}\upgrade.ps1')) +
    ' -InstallDir ' + PsQuote(ExpandConstant('{app}')) +
    ' -Action ' + Action + ' -Version {#AppVersion}';
  CmdArgs := '/C powershell.exe ' + Params + ' > ' + PsQuote(LogPath) + ' 2>&1';
  Result := Exec(ExpandConstant('{cmd}'), CmdArgs, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
  if not Result then begin
    if LoadStringFromFile(LogPath, OutputText) then begin
      FailureText := Trim(String(OutputText));
    end;
    if FailureText = '' then FailureText := 'Exit code: ' + IntToStr(ResultCode);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var UpgradeError: String;
begin
  Result := '';
  if UpgradePrepared or not FileExists(ExpandConstant('{app}\GEXMaestroBridgeService.exe')) then
    exit;
  ExtractTemporaryFile('upgrade.ps1');
  if RunUpgrade('prepare', UpgradeError) then
    UpgradePrepared := True
  else
    Result := 'Could not prepare the existing bridge for upgrade.' + #13#10 + UpgradeError;
end;

procedure InstallRailCab(RestartRunningService: Boolean);
var Params: String; ResultCode: Integer;
begin
  if not WizardIsTaskSelected('gexrail') then exit;
  Params := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ' +
    PsQuote(ExpandConstant('{app}\installer\install-rail.ps1')) +
    ' -InstallDir ' + PsQuote(ExpandConstant('{app}'));
  if RestartRunningService then Params := Params + ' -RestartRunningService';
  if not Exec('powershell.exe', Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then begin
    RailSetupFailed := True;
    SuppressibleMsgBox('The Bridge software was installed, but gex-rail setup failed. ' +
      'Check the Bridge service and Windows Application event log.', mbError, MB_OK, IDOK);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var Params, Mode, Scope, UpgradeError, RollbackError: String; ResultCode: Integer;
begin
  if CurStep = ssPostInstall then begin
    if UpgradePrepared then begin
      if not RunUpgrade('complete', UpgradeError) then begin
        UpgradeFailed := True;
        if RunUpgrade('rollback', RollbackError) then begin
          UpgradePrepared := False;
          RaiseException('Could not complete the bridge upgrade. The previous bridge was restored.' + #13#10 + UpgradeError);
        end;
        RaiseException('Could not complete the bridge upgrade or restore the previous bridge.' + #13#10 +
          UpgradeError + #13#10 + RollbackError);
      end;
      UpgradePrepared := False;
      InstallRailCab(True);
      exit;
    end;
    InstallRailCab(False);
    Params := '-NoProfile -ExecutionPolicy Bypass -File ' + PsQuote(ExpandConstant('{app}\installer\configure.ps1')) +
      ' -InstallDir ' + PsQuote(ExpandConstant('{app}'));
    if UsingCustomSetup then begin
      if ServiceBox.Checked then Mode := 'service' else Mode := 'console';
      Params := Params + ' -Mode ' + Mode +
        ' -ListenPort ' + IntToStr(StrToInt(Trim(ListenPort.Text))) +
        ' -SendPort ' + IntToStr(StrToInt(Trim(SendPort.Text)));
      if RemoteBox.Checked then begin
        if not FirewallBox.Checked then Scope := 'none'
        else if AnyBox.Checked then Scope := 'any' else Scope := 'host';
        Params := Params + ' -Remote true -GremlinHost ' + PsQuote(Trim(HostIP.Text)) + ' -FirewallScope ' + Scope;
      end;
    end;
    if not Exec('powershell.exe', Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) or (ResultCode <> 0) then
      RaiseException('Bridge configuration failed. Exit code: ' + IntToStr(ResultCode));
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  // An exception in ssPostInstall can leave Setup's normal exit code at zero.
  if UpgradeFailed then Result := 10
  else if RailSetupFailed then Result := 11
  else Result := 0;
end;

procedure DeinitializeSetup();
var UpgradeError: String;
begin
  if UpgradePrepared and not UpgradeFailed and not RunUpgrade('rollback', UpgradeError) then
    Log('Bridge upgrade rollback failed: ' + UpgradeError);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var R: Integer; SettingsPath: String;
begin
  if (CurUninstallStep <> usUninstall) and (CurUninstallStep <> usPostUninstall) then exit;
  SettingsPath := ExpandConstant('{app}\appsettings.json');
  if CurUninstallStep = usUninstall then begin
    // Older setup logs may still list the settings file for removal.
    PreserveSettingsOnUninstall := LoadStringFromFile(SettingsPath, UninstallSettings);
    Exec('sc.exe', 'stop GEXMaestroBridgeService', '', SW_HIDE, ewWaitUntilTerminated, R);
    Exec('sc.exe', 'delete GEXMaestroBridgeService', '', SW_HIDE, ewWaitUntilTerminated, R);
    Exec('powershell.exe', '-NoProfile -Command "Get-NetFirewallRule -Name ''GEXMaestroBridge-OSC'' -ErrorAction SilentlyContinue | Remove-NetFirewallRule"', '', SW_HIDE, ewWaitUntilTerminated, R);
  end else if (CurUninstallStep = usPostUninstall) and PreserveSettingsOnUninstall and not FileExists(SettingsPath) then begin
    if not ForceDirectories(ExtractFileDir(SettingsPath)) or
      not SaveStringToFile(SettingsPath, UninstallSettings, False) then
      Log('Unable to keep Bridge settings at ' + SettingsPath);
  end;
end;
