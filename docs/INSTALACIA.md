# Inštalácia a testovanie (MVP)

## 1. Čo potrebujete

- **Windows Server 2025** (na test stačí aj Server 2022 / Windows 11 Pro – inštalátor len upozorní).
- Rola **RD Session Host** (inštalátor ju vie doinštalovať) a licencie RDS CAL pre ostrú prevádzku.
- **Virtualizácia pre WSL2** – na virtuálnom serveri zapnite vnorenú virtualizáciu
  (Hyper-V: `Set-VMProcessor -VMName <vm> -ExposeVirtualizationExtensions $true`).
  Ak to nejde, guacd môže bežať na samostatnom Linux VM / v Dockeri (pozri bod 6).
- Účet správcu servera s heslom (spúšťa guacd vo WSL2 pri štarte servera).
- AD skupina pre administrátorov portálu, napr. `RSX-Admins` (na test mimo domény: lokálna skupina s rovnakým názvom).

## 2. Stiahnutie

Inštalátory sú v [GitHub Releases](../../releases) (predbežné vydania `vX.Y.Z-test`):

- `RsxPortal-Server-Setup-<verzia>.exe` – server (≈ 180 MB, obsahuje .NET aj Linux s guacd)
- `RsxPrintAgent-Setup-<verzia>.exe` – klientske PC (tlačový agent)

Inštalátory zatiaľ **nie sú podpísané** certifikátom na podpis kódu – Windows SmartScreen zobrazí varovanie
(„Ďalšie informácie“ → „Spustiť aj tak“).

## 3. Inštalácia servera

Spustite `RsxPortal-Server-Setup-…exe` ako správca. Sprievodca:

1. **Licencia** a **kontrola predpokladov** (OS, doména, RD Session Host, WSL2, virtualizácia, port 443).
2. **Komponenty** – Kompletná (portál + guacd vo WSL2) / Len portál (guacd inde). Voliteľne rola RD Session Host.
3. **Active Directory** – Windows/doména (odporúčané) alebo LDAPS; AD skupina administrátorov; predvolená doména.
4. **Web a certifikát** – DNS meno a port; self-signed (test) / odtlačok z úložiska / PFX.
5. **Streamovacie jadro** – účet a heslo pre plánovanú úlohu „RSX guacd“ (WSL2), alebo adresa externého guacd.
6. **Inštalácia** – zapne WSL2 (ak treba **reštart**, guacd sa po reštarte spustí sám), importuje distribúciu
   `RsxGuacd`, vytvorí službu `RsxPortal`, certifikát a pravidlo firewallu.

Logy: `C:\ProgramData\RsxPortal\logs\install.log` a `guacd.log`. Inštalačný log Inno Setup: `%TEMP%\Setup Log*.txt`.

## 4. Prvé prihlásenie a test

1. Otvorte `https://<server>/` (pri self-signed certifikáte potvrďte výnimku v prehliadači).
2. Prihláste sa účtom zo skupiny administrátorov (`DOMÉNA\meno` alebo `meno@domena`).
3. Na portáli je ukážková dlaždica **Poznámkový blok** (RemoteApp `RSX_Notepad`) – kliknite na ňu.
   Otvorí sa nová karta s aplikáciou.
4. **Administrácia → Systém** ukazuje stav guacd a RDP. Ak je guacd „nedostupné“, pozrite `guacd.log`
   a v Plánovači úloh úlohu „RSX guacd“.

### Testovací scenár

| # | Čo otestovať | Očakávaný výsledok |
|---|---|---|
| 1 | Admin → Aplikácie → Publikovať (napr. `C:\Windows\System32\mspaint.exe`, skupina vašej AD skupiny) | Dlaždica sa zobrazí členom skupiny; v registri vznikne `TSAppAllowList\Applications\RSX_…` |
| 2 | Spustenie aplikácie, zmena veľkosti okna | Rozlíšenie sa prispôsobí |
| 3 | Celá obrazovka | Skratky Alt+Tab / Win idú do aplikácie (Chrome/Edge, Keyboard Lock) |
| 4 | Kopírovanie textu tam aj späť | Funguje po povolení schránky v prehliadači |
| 5 | Tlač z aplikácie na „Tlačiareň portálu“ | S agentom: tlač na lokálnu tlačiareň; bez agenta: stiahne sa PDF |
| 6 | Pretiahnutie súboru do okna | Súbor je na disku „Môj počítač – prenos“; uloženie do priečinka Download na tomto disku ho stiahne |
| 7 | Zatvorenie karty a opätovné otvorenie | Návrat do rozpracovanej relácie |
| 8 | Admin → Prihlásenie a MFA → AD heslo + kód | Pri ďalšom prihlásení QR registrácia, záložné kódy, potom kód pri každom prihlásení |
| 9 | Admin → Vzhľad: logo svetlé/tmavé, favicon, názov, farba | Prejaví sa na prihlasovacej stránke, v hlavičke a v lište aplikácie |
| 10 | Aplikácia s „Vyžaduje čítačku kariet“ | Klik stiahne `.rdp`, otvorí sa v mstsc s presmerovaním čítačky (RD Gateway sa nastavuje v Systéme) |
| 11 | Relácia otvorená v inom klientovi (mstsc) a potom v portáli | Portál upozorní na prevzatie relácie |
| 12 | Admin → Spojenia → Odpojiť; Admin → Audit | Spojenie sa ukončí; udalosti sú v audite |

## 5. Tlačový agent (klientske PC)

Interaktívne: spustite `RsxPrintAgent-Setup-…exe` a zadajte adresu portálu.

Hromadne (GPO / Intune):

```
RsxPrintAgent-Setup-<verzia>.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /PORTAL=https://apps.firma.example
```

Agent sa spúšťa pri prihlásení (ikona v lište), počúva len na `127.0.0.1:47631` a prijíma tlač iba z nastaveného portálu.
Tlačiareň si používateľ vyberie v menu ikony. Chrome/Edge sa pri prvej tlači môžu opýtať na povolenie prístupu
k zariadeniam v lokálnej sieti – treba povoliť (alebo nastaviť politikou pre adresu portálu).

## 6. guacd mimo servera (záloha bez WSL2)

Na Linux VM: `docker run -d --restart unless-stopped -p 4822:4822 guacamole/guacd:1.6.0`.
V inštalátore zvoľte „Len portál“ a zadajte adresu VM. Port 4822 povoľte len zo servera s portálom.

## 7. Aktualizácia a odinštalácia

- **Aktualizácia**: spustite novší inštalátor. Služba sa zastaví, databáza sa zazálohuje do
  `C:\ProgramData\RsxPortal\backup`, nastavenia zostanú.
- **Odinštalácia**: Nastavenia → Aplikácie. Inštalátor sa opýta, či ponechať dáta. Odstráni službu, úlohu,
  pravidlo firewallu a **len vlastné** RemoteApp položky `RSX_*`. .NET ani WSL neodinštaluje.

## 8. Súbeh s iným RDS launcherom

- Publikuje sa len cez `TSAppAllowList`, iba položky s prefixom `RSX_` a značkou `RsxManaged=1`; cudzie položky sa nemenia.
- Connection Broker ani RDS kolekcia sa neinštalujú. Procesy sa ukončujú len podľa cesty. Vlastné AppId v inštalátoroch.
- Portál nastavuje RDP `client-name` na `RSX-Portal`, aby sa dali relácie z portálu rozlíšiť.

## Vývojový režim

`data/config.json`:

```json
{
  "Urls": "http://0.0.0.0:5080",
  "Portal": {
    "AuthProvider": "Demo",
    "AdminGroups": ["RSX-Admins"],
    "DemoUsers": [ { "Username": "admin", "Password": "Demo123!", "Groups": ["RSX-Admins"] } ],
    "InitialSystem": { "RdpHost": "rds01.firma.example", "GuacdHost": "127.0.0.1" }
  }
}
```

## Čo v MVP ešte nie je

- Agent okien v relácii (prepínacia lišta okien, rozloženie na 2 monitory) – plánované ako ďalší krok.
- Tlačový agent pre macOS a Linux (Windows je hotový).
- Prihlásenie Kerberos/SSO bez hesla, konektor Entra ID, upozornenie na blížiacu sa expiráciu hesla.
- Podpisovanie inštalátorov a .rdp súborov (rdpsign sa použije, ak je v config.json `RdpSigningThumbprint`).
- Synchronizácia lokálneho priečinka cez agenta, tieňovanie relácie, vodoznak, štatistiky.
- Zmena hesla v režime LDAP (v režime Windows/doména funguje).
