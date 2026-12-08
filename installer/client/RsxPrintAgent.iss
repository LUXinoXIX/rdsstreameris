; RSX Tlačový agent – klientsky inštalátor (Inno Setup 7.1, 64-bit)
; Tichá inštalácia (GPO/Intune):
;   RsxPrintAgent-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /PORTAL=https://apps.firma.example
; Voliteľne /PORT=47631

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef AgentDir
  #define AgentDir "..\..\out\agent"
#endif

[Setup]
AppId={{6A4D2E91-3C7B-4B1F-A8E5-2D9C0F7B4E63}
AppName=RSX Tlačový agent
AppVersion={#AppVersion}
AppVerName=RSX Tlačový agent {#AppVersion}
AppPublisher=RSX
DefaultDirName={autopf}\RSX Print Agent
DisableProgramGroupPage=yes
DisableDirPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
MinVersion=10.0.17763
OutputDir=..\..\out\installers
OutputBaseFilename=RsxPrintAgent-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
UninstallDisplayName=RSX Tlačový agent
UninstallDisplayIcon={app}\RsxPrintAgent.exe
CloseApplications=no
VersionInfoVersion={#AppVersion}

[Languages]
Name: "sk"; MessagesFile: "compiler:Languages\Slovak.isl"

[Files]
Source: "{#AgentDir}\RsxPrintAgent.exe"; DestDir: "{app}"; Flags: ignoreversion

[Registry]
Root: HKLM; Subkey: "SOFTWARE\RSX\PrintAgent"; ValueType: string; ValueName: "PortalUrl"; ValueData: "{code:GetPortal}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\RSX\PrintAgent"; ValueType: dword; ValueName: "Port"; ValueData: "{code:GetAgentPort}"
; Spustenie pri prihlásení každého používateľa (ikona v lište)
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "RsxPrintAgent"; ValueData: """{app}\RsxPrintAgent.exe"""; Flags: uninsdeletevalue

[Run]
Filename: "{app}\RsxPrintAgent.exe"; Description: "Spustiť tlačového agenta"; Flags: nowait postinstall runasoriginaluser skipifsilent

[Code]
var
  PortalPage: TInputQueryWizardPage;

function GetPortal(Param: String): String;
begin
  Result := Trim(ExpandConstant('{param:PORTAL|}'));
  if (Result = '') and (PortalPage <> nil) then Result := Trim(PortalPage.Values[0]);
end;

function GetAgentPort(Param: String): String;
begin
  Result := IntToStr(StrToIntDef(ExpandConstant('{param:PORT|47631}'), 47631));
end;

procedure InitializeWizard();
begin
  PortalPage := CreateInputQueryPage(wpWelcome, 'Adresa portálu', 'Z ktorého portálu bude agent prijímať tlač?',
    'Agent počúva len na tomto počítači (127.0.0.1) a tlačí dokumenty len z uvedeného portálu. ' +
    'Tlačiareň si používateľ vyberie v ikone agenta v lište (predvolene sa použije predvolená tlačiareň Windows).');
  PortalPage.Add('Adresa portálu (napr. https://apps.firma.example):', False);
  PortalPage.Values[0] := ExpandConstant('{param:PORTAL|}');
  if PortalPage.Values[0] = '' then
    PortalPage.Values[0] := GetPreviousData('PortalUrl', '');
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'PortalUrl', GetPortal(''));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = PortalPage.ID) and (Pos('https://', Lowercase(Trim(PortalPage.Values[0]))) <> 1) then
  begin
    MsgBox('Zadajte adresu portálu začínajúcu https://', mbError, MB_OK);
    Result := False;
  end;
end;

procedure StopAgent();
var
  Code: Integer;
begin
  // Ukončíme len náš proces podľa cesty (nie podľa všeobecného názvu).
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -Command "Get-Process RsxPrintAgent -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq ''' +
    ExpandConstant('{app}\RsxPrintAgent.exe') + ''' } | Stop-Process -Force"', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopAgent();
  Result := '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then StopAgent();
end;
