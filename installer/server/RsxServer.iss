; RSX Portál – serverový inštalátor (Inno Setup 7.1, 64-bit)
; Zostavenie:  ISCC.exe /DAppVersion=0.1.0 /DPortalDir=..\..\out\portal /DRootfs=..\build\guacd-rootfs.tar.gz RsxServer.iss

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef PortalDir
  #define PortalDir "..\..\out\portal"
#endif
#ifndef Rootfs
  #define Rootfs "..\build\guacd-rootfs.tar.gz"
#endif

[Setup]
; Vlastné AppId – iné ako pri akomkoľvek inom produkte na serveri (súbeh s iným RDS launcherom).
AppId={{B3F1C9A2-6D4E-4F8A-9C2B-7E5D1A3F0C81}
AppName=RSX Portál
AppVersion={#AppVersion}
AppVerName=RSX Portál {#AppVersion}
AppPublisher=RSX
DefaultDirName={autopf}\RSX Portal
DisableProgramGroupPage=yes
DisableDirPage=auto
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
MinVersion=10.0.17763
OutputDir=..\..\out\installers
OutputBaseFilename=RsxPortal-Server-Setup-{#AppVersion}
Compression=lzma2/fast
SolidCompression=no
WizardStyle=modern
SetupLogging=yes
LicenseFile=license-sk.txt
UninstallDisplayName=RSX Portál
UninstallDisplayIcon={app}\portal\RsxPortal.exe
CloseApplications=no
RestartIfNeededByRun=no
VersionInfoVersion={#AppVersion}
VersionInfoDescription=RSX Portál – serverový inštalátor

[Languages]
Name: "sk"; MessagesFile: "compiler:Languages\Slovak.isl"

[Types]
Name: "full"; Description: "Kompletná inštalácia (portál + streamovacie jadro vo WSL2)"
Name: "portalonly"; Description: "Len portál (guacd beží inde, napr. Linux VM)"
Name: "custom"; Description: "Vlastná"; Flags: iscustom

[Components]
Name: "portal"; Description: "Portál a administrácia (Windows služba, HTTPS)"; Types: full portalonly custom; Flags: fixed
Name: "guacd"; Description: "Streamovacie jadro Apache Guacamole (guacd vo WSL2)"; Types: full
Name: "firewall"; Description: "Pravidlo firewallu pre HTTPS port portálu"; Types: full portalonly
Name: "rdsrole"; Description: "Nainštalovať rolu RD Session Host, ak chýba (vyžaduje reštart)"

[Files]
Source: "{#PortalDir}\*"; DestDir: "{app}\portal"; Flags: ignoreversion recursesubdirs createallsubdirs; Components: portal
Source: "scripts\*.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "scripts\check-prereqs.ps1"; Flags: dontcopy
Source: "{#Rootfs}"; DestDir: "{app}\wsl"; DestName: "guacd-rootfs.tar.gz"; Flags: ignoreversion nocompression; Components: guacd

[Dirs]
Name: "{commonappdata}\RsxPortal"; Flags: uninsneveruninstall

[Run]
Filename: "https://{code:GetHostName}:{code:GetPort}/admin"; Description: "Otvoriť administráciu portálu"; Flags: postinstall shellexec nowait skipifsilent unchecked

[Code]
var
  PrereqPage: TOutputMsgMemoWizardPage;
  AuthModePage: TInputOptionWizardPage;
  AuthPage: TInputQueryWizardPage;
  LdapPage: TInputQueryWizardPage;
  WebPage: TInputQueryWizardPage;
  CertModePage: TInputOptionWizardPage;
  CertPage: TInputQueryWizardPage;
  CoreModePage: TInputOptionWizardPage;
  WslPage: TInputQueryWizardPage;
  ExternalPage: TInputQueryWizardPage;
  Prereq: TStringList;
  NeedsReboot: Boolean;
  InstallErrors: String;

function Iif(Cond: Boolean; const A, B: String): String;
begin
  if Cond then Result := A else Result := B;
end;

function Psh(): String;
begin
  Result := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
end;

function PrereqValue(const Key: String): String;
begin
  Result := '';
  if Prereq <> nil then Result := Prereq.Values[Key];
end;

function ComputerFqdn(): String;
begin
  Result := PrereqValue('fqdn');
  if Result = '' then Result := GetComputerNameString();
end;

function JsonEsc(S: String): String;
begin
  StringChangeEx(S, '\', '\\', True);
  StringChangeEx(S, '"', '\"', True);
  StringChangeEx(S, #13, '', True);
  StringChangeEx(S, #10, '', True);
  Result := '"' + S + '"';
end;

function YesNo(const V: String; const Yes, No, Unknown: String): String;
begin
  if V = '1' then Result := Yes
  else if V = '0' then Result := No
  else Result := Unknown;
end;

procedure RunPrereqCheck();
var
  OutFile: String;
  Code: Integer;
  Lines: TArrayOfString;
  I: Integer;
begin
  Prereq := TStringList.Create;
  ExtractTemporaryFile('check-prereqs.ps1');
  OutFile := ExpandConstant('{tmp}\prereq.txt');
  Exec(Psh(), '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\check-prereqs.ps1') + '" -Out "' + OutFile + '"',
    '', SW_HIDE, ewWaitUntilTerminated, Code);
  if LoadStringsFromFile(OutFile, Lines) then
    for I := 0 to GetArrayLength(Lines) - 1 do
      Prereq.Add(Lines[I]);
end;

function PrereqReport(): String;
var
  S: String;
begin
  S := 'Operačný systém: ' + PrereqValue('os') + ' (build ' + PrereqValue('osbuild') + ')' + #13#10;
  S := S + '  ' + YesNo(PrereqValue('server2025'), 'OK – Windows Server 2025', 'Upozornenie: odporúčaný je Windows Server 2025 (inštalácia pokračuje, vhodné na test).', '') + #13#10#13#10;
  S := S + 'Práva správcu: OK' + #13#10;
  S := S + 'Člen domény: ' + YesNo(PrereqValue('domainjoined'), 'áno (' + PrereqValue('domain') + ')', 'nie – prihlásenie pôjde cez lokálne účty servera alebo LDAP', '?') + #13#10;
  S := S + 'Rola RD Session Host: ' + YesNo(PrereqValue('rdsh'), 'nainštalovaná', 'CHÝBA – zaškrtnite komponent „Nainštalovať rolu RD Session Host“ alebo ju doinštalujte', 'nedá sa zistiť (nie je server)') + #13#10;
  S := S + 'WSL2: ' + YesNo(PrereqValue('wsl'), 'zapnuté', 'nie je zapnuté – inštalátor ho zapne (bude treba reštart)', '?') + #13#10;
  S := S + 'Virtualizácia pre WSL2: ' + YesNo(PrereqValue('virt'), 'dostupná', 'NEDOSTUPNÁ – na VM zapnite vnorenú virtualizáciu, alebo zvoľte guacd mimo servera (Linux VM)', '?') + #13#10;
  S := S + 'Port 443: ' + YesNo(PrereqValue('port443free'), 'voľný', 'OBSADENÝ procesom ' + PrereqValue('port443owner') + ' – zvoľte iný port', '?') + #13#10;
  if PrereqValue('serviceexists') = '1' then
    S := S + #13#10 + 'Nájdená existujúca inštalácia – vykoná sa aktualizácia (databáza sa pred zmenou zálohuje).' + #13#10;
  Result := S;
end;

procedure InitializeWizard();
begin
  RunPrereqCheck();

  PrereqPage := CreateOutputMsgMemoPage(wpLicense, 'Kontrola predpokladov',
    'Inštalátor skontroloval server. Chýbajúce veci môžete doinštalovať.', 'Výsledok kontroly:', PrereqReport());

  AuthModePage := CreateInputOptionPage(wpSelectComponents, 'Active Directory', 'Ako sa majú používatelia prihlasovať?',
    'Vyberte spôsob overenia mena a hesla:', True, False);
  AuthModePage.Add('Windows / doména servera (odporúčané – server je v doméne; funguje aj s lokálnymi účtami na test)');
  AuthModePage.Add('LDAPS priamo na radič domény (server nie je v doméne)');
  AuthModePage.SelectedValueIndex := StrToIntDef(GetPreviousData('AuthMode', '0'), 0);

  AuthPage := CreateInputQueryPage(AuthModePage.ID, 'Active Directory', 'Skupiny a doména',
    'Členovia skupiny administrátorov uvidia administráciu portálu. Prístup k aplikáciám sa nastavuje AD skupinami pri každej aplikácii.');
  AuthPage.Add('AD skupina administrátorov portálu (viac oddeľte čiarkou):', False);
  AuthPage.Add('Predvolená doména (NetBIOS názov, napr. FIRMA; nepovinné):', False);
  AuthPage.Values[0] := GetPreviousData('AdminGroups', 'RSX-Admins');
  AuthPage.Values[1] := GetPreviousData('DefaultDomain', GetEnv('USERDOMAIN'));

  LdapPage := CreateInputQueryPage(AuthPage.ID, 'Active Directory – LDAPS', 'Pripojenie na radič domény', 'Portál overí heslo priamo cez LDAPS (port 636).');
  LdapPage.Add('LDAP server (napr. dc01.firma.example):', False);
  LdapPage.Add('Base DN (napr. DC=firma,DC=example):', False);
  LdapPage.Add('UPN prípona (napr. firma.example):', False);
  LdapPage.Values[0] := GetPreviousData('LdapServer', '');
  LdapPage.Values[1] := GetPreviousData('LdapBaseDn', '');
  LdapPage.Values[2] := GetPreviousData('LdapUpn', '');

  WebPage := CreateInputQueryPage(LdapPage.ID, 'Web a certifikát', 'Adresa portálu', 'Pod akým menom a portom budú používatelia portál otvárať?');
  WebPage.Add('Názov servera (DNS meno portálu, napr. apps.firma.example):', False);
  WebPage.Add('HTTPS port:', False);
  WebPage.Values[0] := GetPreviousData('HostName', ComputerFqdn());
  WebPage.Values[1] := GetPreviousData('Port', '443');

  CertModePage := CreateInputOptionPage(WebPage.ID, 'Web a certifikát', 'HTTPS certifikát', 'Vyberte certifikát pre portál:', True, False);
  CertModePage.Add('Dočasný self-signed certifikát (na test; prehliadač zobrazí varovanie)');
  CertModePage.Add('Existujúci certifikát z úložiska Windows (LocalMachine\My) – zadám odtlačok');
  CertModePage.Add('Importovať PFX súbor');
  CertModePage.SelectedValueIndex := StrToIntDef(GetPreviousData('CertMode', '0'), 0);

  CertPage := CreateInputQueryPage(CertModePage.ID, 'Web a certifikát', 'Údaje certifikátu', 'Vyplňte podľa zvolenej možnosti.');
  CertPage.Add('Odtlačok (thumbprint) certifikátu:', False);
  CertPage.Add('Cesta k PFX súboru:', False);
  CertPage.Add('Heslo PFX:', True);

  CoreModePage := CreateInputOptionPage(CertPage.ID, 'Streamovacie jadro', 'Kde beží guacd (Apache Guacamole)?', '', True, False);
  CoreModePage.Add('Na tomto serveri vo WSL2 (inštalátor ho nasadí)');
  CoreModePage.Add('Na inom stroji (Linux VM / Docker) – zadám adresu');
  CoreModePage.SelectedValueIndex := StrToIntDef(GetPreviousData('CoreMode', '0'), 0);

  WslPage := CreateInputQueryPage(CoreModePage.ID, 'Streamovacie jadro – WSL2', 'Účet pre plánovanú úlohu',
    'WSL distribúcie patria konkrétnemu účtu. guacd spustí plánovaná úloha pri štarte servera pod týmto účtom (musí byť správca servera). ' +
    'Pri aktualizácii môžete heslo nechať prázdne – existujúca úloha sa ponechá.');
  WslPage.Add('Účet (DOMÉNA\meno):', False);
  WslPage.Add('Heslo:', True);
  WslPage.Values[0] := GetPreviousData('TaskUser', GetEnv('USERDOMAIN') + '\' + GetUserNameString());

  ExternalPage := CreateInputQueryPage(WslPage.ID, 'Streamovacie jadro – externý guacd', 'Adresa guacd', 'guacd musí byť dostupný len z tohto servera (port 4822 nikdy nie na internet).');
  ExternalPage.Add('Hostiteľ guacd:', False);
  ExternalPage.Add('Port:', False);
  ExternalPage.Add('RDP server tak, ako ho vidí guacd (FQDN tohto servera):', False);
  ExternalPage.Values[0] := GetPreviousData('GuacdHost', '');
  ExternalPage.Values[1] := GetPreviousData('GuacdPort', '4822');
  ExternalPage.Values[2] := GetPreviousData('RdpHost', ComputerFqdn());
end;

function GetHostName(Param: String): String;
begin
  Result := Trim(WebPage.Values[0]);
end;

function GetPort(Param: String): String;
begin
  Result := Trim(WebPage.Values[1]);
end;

function UseWslCore(): Boolean;
begin
  Result := WizardIsComponentSelected('guacd') and (CoreModePage.SelectedValueIndex = 0);
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if (LdapPage <> nil) and (PageID = LdapPage.ID) then Result := AuthModePage.SelectedValueIndex <> 1;
  if (CertPage <> nil) and (PageID = CertPage.ID) then Result := CertModePage.SelectedValueIndex = 0;
  if (CoreModePage <> nil) and (PageID = CoreModePage.ID) then Result := not WizardIsComponentSelected('guacd');
  if (WslPage <> nil) and (PageID = WslPage.ID) then Result := not UseWslCore();
  if (ExternalPage <> nil) and (PageID = ExternalPage.ID) then Result := UseWslCore();
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  P: Integer;
begin
  Result := True;
  if CurPageID = AuthPage.ID then
  begin
    if Trim(AuthPage.Values[0]) = '' then begin MsgBox('Zadajte aspoň jednu AD skupinu administrátorov.', mbError, MB_OK); Result := False; end;
  end
  else if CurPageID = LdapPage.ID then
  begin
    if (Trim(LdapPage.Values[0]) = '') or (Trim(LdapPage.Values[1]) = '') then begin MsgBox('Zadajte LDAP server a Base DN.', mbError, MB_OK); Result := False; end;
  end
  else if CurPageID = WebPage.ID then
  begin
    P := StrToIntDef(Trim(WebPage.Values[1]), 0);
    if (Trim(WebPage.Values[0]) = '') or (P < 1) or (P > 65535) then begin MsgBox('Zadajte názov servera a platný port.', mbError, MB_OK); Result := False; end
    else if (P = 443) and (PrereqValue('port443free') = '0') and (PrereqValue('serviceexists') <> '1') then
      Result := MsgBox('Port 443 je obsadený (' + PrereqValue('port443owner') + '). Portál sa nemusí spustiť. Pokračovať?', mbConfirmation, MB_YESNO) = IDYES;
  end
  else if CurPageID = CertPage.ID then
  begin
    if (CertModePage.SelectedValueIndex = 1) and (Trim(CertPage.Values[0]) = '') then begin MsgBox('Zadajte odtlačok certifikátu.', mbError, MB_OK); Result := False; end;
    if (CertModePage.SelectedValueIndex = 2) and not FileExists(Trim(CertPage.Values[1])) then begin MsgBox('PFX súbor neexistuje.', mbError, MB_OK); Result := False; end;
  end
  else if CurPageID = WslPage.ID then
  begin
    if Trim(WslPage.Values[0]) = '' then begin MsgBox('Zadajte účet pre plánovanú úlohu.', mbError, MB_OK); Result := False; end
    else if (WslPage.Values[1] = '') and (PrereqValue('serviceexists') <> '1') then begin MsgBox('Zadajte heslo účtu (je potrebné na spúšťanie guacd pri štarte servera).', mbError, MB_OK); Result := False; end;
  end
  else if CurPageID = ExternalPage.ID then
  begin
    if Trim(ExternalPage.Values[0]) = '' then begin MsgBox('Zadajte hostiteľa guacd.', mbError, MB_OK); Result := False; end;
  end;
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'AuthMode', IntToStr(AuthModePage.SelectedValueIndex));
  SetPreviousData(PreviousDataKey, 'AdminGroups', AuthPage.Values[0]);
  SetPreviousData(PreviousDataKey, 'DefaultDomain', AuthPage.Values[1]);
  SetPreviousData(PreviousDataKey, 'LdapServer', LdapPage.Values[0]);
  SetPreviousData(PreviousDataKey, 'LdapBaseDn', LdapPage.Values[1]);
  SetPreviousData(PreviousDataKey, 'LdapUpn', LdapPage.Values[2]);
  SetPreviousData(PreviousDataKey, 'HostName', WebPage.Values[0]);
  SetPreviousData(PreviousDataKey, 'Port', WebPage.Values[1]);
  SetPreviousData(PreviousDataKey, 'CertMode', IntToStr(CertModePage.SelectedValueIndex));
  SetPreviousData(PreviousDataKey, 'CoreMode', IntToStr(CoreModePage.SelectedValueIndex));
  SetPreviousData(PreviousDataKey, 'TaskUser', WslPage.Values[0]);
  SetPreviousData(PreviousDataKey, 'GuacdHost', ExternalPage.Values[0]);
  SetPreviousData(PreviousDataKey, 'GuacdPort', ExternalPage.Values[1]);
  SetPreviousData(PreviousDataKey, 'RdpHost', ExternalPage.Values[2]);
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  S: String;
begin
  S := MemoDirInfo + NewLine + NewLine + MemoComponentsInfo + NewLine + NewLine;
  S := S + 'Portál:' + NewLine + Space + 'https://' + GetHostName('') + ':' + GetPort('') + '/' + NewLine;
  if CertModePage.SelectedValueIndex = 0 then S := S + Space + 'Certifikát: dočasný self-signed' + NewLine
  else if CertModePage.SelectedValueIndex = 1 then S := S + Space + 'Certifikát: ' + CertPage.Values[0] + NewLine
  else S := S + Space + 'Certifikát: PFX ' + CertPage.Values[1] + NewLine;
  S := S + NewLine + 'Prihlásenie:' + NewLine;
  if AuthModePage.SelectedValueIndex = 0 then S := S + Space + 'Windows / doména' + NewLine
  else S := S + Space + 'LDAPS ' + LdapPage.Values[0] + NewLine;
  S := S + Space + 'Admin skupiny: ' + AuthPage.Values[0] + NewLine;
  S := S + NewLine + 'Streamovacie jadro:' + NewLine;
  if UseWslCore() then S := S + Space + 'guacd vo WSL2, plánovaná úloha pod účtom ' + WslPage.Values[0] + NewLine
  else S := S + Space + 'externý guacd ' + ExternalPage.Values[0] + ':' + ExternalPage.Values[1] + NewLine;
  Result := S;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  // Pred kopírovaním súborov zastavíme službu (pri aktualizácii).
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop RsxPortal', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(3000);
end;

function RunScript(const Script, Args, Status: String): Integer;
var
  Code: Integer;
begin
  WizardForm.StatusLabel.Caption := Status;
  Log('Spúšťam ' + Script + ' ' + Args);
  if not Exec(Psh(), '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\scripts\') + Script + '" ' + Args,
      '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;
  Log(Script + ' skončil s kódom ' + IntToStr(Code));
  Result := Code;
end;

function BuildParams(): String;
var
  AuthProvider, CertMode, GuacdHost, GuacdPort, RdpHost: String;
begin
  if AuthModePage.SelectedValueIndex = 1 then AuthProvider := 'Ldap' else AuthProvider := 'Windows';
  case CertModePage.SelectedValueIndex of
    1: CertMode := 'thumbprint';
    2: CertMode := 'pfx';
  else
    CertMode := 'selfsigned';
  end;
  if UseWslCore() then
  begin
    GuacdHost := '127.0.0.1';
    GuacdPort := '4822';
    RdpHost := ComputerFqdn();
  end
  else
  begin
    GuacdHost := Trim(ExternalPage.Values[0]);
    GuacdPort := Trim(ExternalPage.Values[1]);
    RdpHost := Trim(ExternalPage.Values[2]);
  end;

  Result := '{' +
    '"Version":' + JsonEsc('{#AppVersion}') + ',' +
    '"InstallDir":' + JsonEsc(ExpandConstant('{app}')) + ',' +
    '"HostName":' + JsonEsc(GetHostName('')) + ',' +
    '"Port":' + JsonEsc(GetPort('')) + ',' +
    '"CertMode":' + JsonEsc(CertMode) + ',' +
    '"Thumbprint":' + JsonEsc(CertPage.Values[0]) + ',' +
    '"PfxPath":' + JsonEsc(CertPage.Values[1]) + ',' +
    '"PfxPassword":' + JsonEsc(CertPage.Values[2]) + ',' +
    '"AuthProvider":' + JsonEsc(AuthProvider) + ',' +
    '"AdminGroups":' + JsonEsc(AuthPage.Values[0]) + ',' +
    '"DefaultDomain":' + JsonEsc(Trim(AuthPage.Values[1])) + ',' +
    '"LdapServer":' + JsonEsc(Trim(LdapPage.Values[0])) + ',' +
    '"LdapBaseDn":' + JsonEsc(Trim(LdapPage.Values[1])) + ',' +
    '"LdapUpnSuffix":' + JsonEsc(Trim(LdapPage.Values[2])) + ',' +
    '"GuacdMode":' + JsonEsc(Iif(UseWslCore(), 'wsl', 'external')) + ',' +
    '"GuacdHost":' + JsonEsc(GuacdHost) + ',' +
    '"GuacdPort":' + JsonEsc(GuacdPort) + ',' +
    '"RdpHost":' + JsonEsc(RdpHost) + ',' +
    '"TaskUser":' + JsonEsc(Trim(WslPage.Values[0])) + ',' +
    '"TaskPassword":' + JsonEsc(WslPage.Values[1]) + ',' +
    '"Firewall":' + Iif(WizardIsComponentSelected('firewall'), 'true', 'false') +
    '}';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ParamsFile: String;
  Lines: TArrayOfString;
  Code: Integer;
begin
  if CurStep <> ssPostInstall then Exit;
  NeedsReboot := False;
  InstallErrors := '';
  ParamsFile := ExpandConstant('{tmp}\rsx-params.json');
  SetArrayLength(Lines, 1);
  Lines[0] := BuildParams();
  SaveStringsToUTF8File(ParamsFile, Lines, False);

  WizardForm.ProgressGauge.Style := npbstMarquee;
  try
    if WizardIsComponentSelected('rdsrole') then
    begin
      Code := RunScript('install-rds-role.ps1', '', 'Inštalujem rolu RD Session Host…');
      if Code = 3010 then NeedsReboot := True
      else if Code <> 0 then InstallErrors := InstallErrors + '- Rolu RD Session Host sa nepodarilo nainštalovať.' + #13#10;
    end;

    if UseWslCore() then
    begin
      Code := RunScript('setup-wsl.ps1', '-ParamsFile "' + ParamsFile + '"', 'Nasadzujem streamovacie jadro (WSL2 + guacd)… môže trvať niekoľko minút');
      if Code = 3010 then NeedsReboot := True
      else if Code <> 0 then InstallErrors := InstallErrors + '- guacd sa zatiaľ nespustil (pozri C:\ProgramData\RsxPortal\logs\guacd.log).' + #13#10;
    end;

    Code := RunScript('configure-portal.ps1', '-ParamsFile "' + ParamsFile + '"', 'Konfigurujem portál, certifikát, službu a firewall…');
    if Code <> 0 then InstallErrors := InstallErrors + '- Konfigurácia portálu skončila s chybou ' + IntToStr(Code) + ' (pozri C:\ProgramData\RsxPortal\logs\install.log).' + #13#10;
  finally
    WizardForm.ProgressGauge.Style := npbstNormal;
    DeleteFile(ParamsFile);
  end;

  if InstallErrors <> '' then
    SuppressibleMsgBox('Inštalácia prebehla, ale niektoré kroky treba skontrolovať:' + #13#10#13#10 + InstallErrors, mbInformation, MB_OK, IDOK);
end;

function NeedRestart(): Boolean;
begin
  Result := NeedsReboot;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
  Args: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    Args := '';
    if UninstallSilent() or (MsgBox('Ponechať dáta portálu (databáza aplikácií, nastavenia, logá, WSL distribúcia)?' + #13#10 +
        'Odporúčané „Áno“, ak plánujete preinštalovanie.', mbConfirmation, MB_YESNO) = IDYES) then
      Args := ' -KeepData';
    Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\scripts\uninstall.ps1') + '"' + Args,
      '', SW_HIDE, ewWaitUntilTerminated, Code);
  end;
end;

procedure DeinitializeSetup();
begin
  if Prereq <> nil then Prereq.Free;
end;
