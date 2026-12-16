# Inštalácia a testovanie (MVP)

## 1. Čo potrebujete

- **Windows Server 2025** (na test stačí aj Server 2022 / Windows 11 Pro – inštalátor len upozorní).
- Rola **RD Session Host** (inštalátor ju vie doinštalovať) a licencie RDS CAL pre ostrú prevádzku.
- Nič ďalšie: portál je čisto natívna Windows služba (bez WSL, Linuxu a Dockeru), funguje aj na virtuálnom serveri
  bez vnorenej virtualizácie. .NET aj RDP jadro sú súčasťou inštalátora.
- AD skupina pre administrátorov portálu, napr. `RSX-Admins` (na test mimo domény: lokálna skupina s rovnakým názvom).

## 2. Stiahnutie

Inštalátory sú v [GitHub Releases](../../releases) (predbežné vydania `vX.Y.Z-test`):

- `RsxPortal-Server-Setup-<verzia>.exe` – server (obsahuje .NET aj natívne RDP jadro)
- `RsxPrintAgent-Setup-<verzia>.exe` – klientske PC (tlačový agent)

Inštalátory zatiaľ **nie sú podpísané** certifikátom na podpis kódu – Windows SmartScreen zobrazí varovanie
(„Ďalšie informácie“ → „Spustiť aj tak“).

## 3. Inštalácia servera

Spustite `RsxPortal-Server-Setup-…exe` ako správca. Sprievodca:

1. **Licencia** a **kontrola predpokladov** (OS, doména, RD Session Host, port 443).
2. **Komponenty** – portál (vždy), pravidlo firewallu, voliteľne rola RD Session Host.
3. **Active Directory** – Windows/doména (odporúčané) alebo LDAPS; AD skupina administrátorov; predvolená doména.
4. **Web a certifikát** – DNS meno a port. Certifikát nechajte na **Automaticky**: inštalátor nájde dôveryhodný
   certifikát servera (napr. ten, ktorý používa RD Web) pre zadané meno. Portál potom otvárajte presne pod týmto menom.
   Dočasný self-signed certifikát je len na skúšku – prehliadač s ním môže zablokovať spojenie s aplikáciou.
5. **Inštalácia** – vytvorí službu `RsxPortal`, certifikát a pravidlo firewallu. RDP server sa nastaví na FQDN
   tohto servera (zmeniť sa dá v Administrácii → Systém).

Logy: `C:\ProgramData\RsxPortal\logs\` – `install.log` (inštalácia), `portal-<dátum>.log` (portál, spojenia) a `freerdp.log` (RDP jadro). Inštalačný log Inno Setup: `%TEMP%\Setup Log*.txt`.

## 4. Prvé prihlásenie a test

1. Otvorte `https://<server>/` (pri self-signed certifikáte potvrďte výnimku v prehliadači).
2. Prihláste sa účtom zo skupiny administrátorov (`DOMÉNA\meno` alebo `meno@domena`).
3. Na portáli je ukážková dlaždica **Poznámkový blok** (RemoteApp `RSX_Notepad`) – kliknite na ňu.
   Otvorí sa nová karta s aplikáciou.
4. **Administrácia → Systém** ukazuje verziu RDP jadra (napr. `rsxrdp 0.2 / FreeRDP 3.x`) a dostupnosť RDP servera.
   Ak jadro „nenačítané“, chýba `rsxrdp.dll` v priečinku `portal` (preinštalujte).

### Testovací scenár

| # | Čo otestovať | Očakávaný výsledok |
|---|---|---|
| 1 | Admin → Aplikácie → Publikovať (napr. `C:\Windows\System32\mspaint.exe`, skupina vašej AD skupiny) | Dlaždica sa zobrazí členom skupiny; v registri vznikne `TSAppAllowList\Applications\RSX_…` |
| 2 | Spustenie aplikácie, zmena veľkosti okna | Rozlíšenie sa prispôsobí |
| 3 | Celá obrazovka | Skratky Alt+Tab / Win idú do aplikácie (Chrome/Edge, Keyboard Lock) |
| 4 | Kopírovanie textu tam aj späť | Funguje po povolení schránky v prehliadači |
| 5 | Tlač | V natívnej verzii **zatiaľ nie je** – doplní sa v ďalšej verzii (tlačiareň portálu → PDF → agent) |
| 6 | Pretiahnutie súboru do okna | Súbor je na disku „Môj počítač – prenos“; uloženie do priečinka Download na tomto disku ho stiahne |
| 7 | Zatvorenie karty a opätovné otvorenie | Návrat do rozpracovanej relácie |
| 8 | Admin → Prihlásenie a MFA → AD heslo + kód | Pri ďalšom prihlásení QR registrácia, záložné kódy, potom kód pri každom prihlásení |
| 9 | Admin → Vzhľad: logo svetlé/tmavé, favicon, názov, farba | Prejaví sa na prihlasovacej stránke, v hlavičke a v lište aplikácie |
| 10 | Aplikácia s „Vyžaduje čítačku kariet“ | Klik stiahne `.rdp`, otvorí sa v mstsc s presmerovaním čítačky (RD Gateway sa nastavuje v Systéme) |
| 11 | Relácia otvorená v inom klientovi (mstsc) a potom v portáli | Portál upozorní na prevzatie relácie |
| 12 | Admin → Spojenia → Odpojiť; Admin → Audit | Spojenie sa ukončí; udalosti sú v audite |
| 13 | Admin → Aplikácie → Upraviť → „Spustiť maximalizovane“ | Hlavné okno aplikácie sa po spustení roztiahne na celú kartu (pevné okná, napr. prihlasovacie, ostanú tak) |
| 14 | Caps Lock na PC vypnutý, prihlasovacie okno aplikácie | Aplikácia nehlási zapnutý Caps Lock; po zapnutí Caps Lock na PC ho hlási |

## 5. Tlačový agent (klientske PC)

Interaktívne: spustite `RsxPrintAgent-Setup-…exe` a zadajte adresu portálu.

Hromadne (GPO / Intune):

```
RsxPrintAgent-Setup-<verzia>.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /PORTAL=https://apps.firma.example
```

Agent sa spúšťa pri prihlásení (ikona v lište), počúva len na `127.0.0.1:47631` a prijíma tlač iba z nastaveného portálu.
Tlačiareň si používateľ vyberie v menu ikony. Chrome/Edge sa pri prvej tlači môžu opýtať na povolenie prístupu
k zariadeniam v lokálnej sieti – treba povoliť (alebo nastaviť politikou pre adresu portálu).

### Čítačka kariet v prehliadači (prototyp)

Agent vie sprístupniť čítačku čipových kariet z klientskeho PC aplikáciám v prehliadači (bez mstsc). Aplikácia
na serveri vidí čítačku vo svojej relácii rovnako, ako pri presmerovaní v mstsc.

```
Aplikácia (RemoteApp) → WinSCard na serveri → RDP kanál SCARD → rsxscard.dll (portál)
  → WebSocket portálu → prehliadač → ws://127.0.0.1:47631/scard → agent → winscard.dll → čítačka
```

Zapnutie a test:

1. **Server**: ovládač karty (minidriver výrobcu karty) nainštalovaný na RD Session Host; v politikách RDS nesmie
   byť zakázané presmerovanie čipových kariet. Overenie v relácii: `certutil -scinfo`.
2. **Klientske PC**: čítačka pripojená, agent spustený s nastaveným portálom (`/PORTAL=…`). Ovládač čítačky
   stačí štandardný (CCID). Minidriver karty na klientovi agent nepotrebuje, ale neprekáža.
3. **Portál**: Administrácia → Systém → *Čítačka kariet v prehliadači cez agenta*. Platí pre nové RDP spojenia.
4. Otvorte aplikáciu v prehliadači. V menu ikony agenta sa zobrazí *Čítačka kariet: používa ju aplikácia z portálu*.

Bezpečnosť a obmedzenia prototypu:

- Čítačku smie použiť iba stránka nastaveného portálu; bez nastaveného portálu je vypnutá.
  Úplne sa vypne hodnotou `SmartCard = 0` (DWORD) v `HKLM\SOFTWARE\RSX\PrintAgent`.
- PIN sa zadáva v okne aplikácie na serveri a ku karte ide ako príkaz karty (APDU) šifrovaným spojením
  (HTTPS/WSS do portálu, lokálne 127.0.0.1 k agentovi). Portál, prehliadač ani agent obsah nezapisujú do logu.
- Volania idú cez kartu prehliadača, ktorá má fokus. Po zatvorení všetkých kariet aplikácie server čítačku nevidí.
- Agent má bežať pred otvorením aplikácie; ak sa spustí neskôr, aplikáciu môže byť potrebné otvoriť znova.
- Zapnuté pre celé RDP spojenie používateľa (nie po aplikáciách).

## 6. Aktualizácia a odinštalácia

- **Aktualizácia**: spustite novší inštalátor. Služba sa zastaví, databáza sa zazálohuje do
  `C:\ProgramData\RsxPortal\backup`, nastavenia zostanú.
- **Odinštalácia**: Nastavenia → Aplikácie. Inštalátor sa opýta, či ponechať dáta. Odstráni službu,
  pravidlo firewallu a **len vlastné** RemoteApp položky `RSX_*`. .NET neodinštaluje.

## 7. Súbeh s iným RDS launcherom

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
    "InitialSystem": { "RdpHost": "rds01.firma.example" }
  }
}
```

## Čo v MVP ešte nie je

- Tlač a zvuk v natívnom RDP jadre (ďalší krok; tlačový agent je pripravený).
- Agent okien v relácii (prepínacia lišta okien, rozloženie na 2 monitory) – plánované ako ďalší krok.
- Tlačový agent pre macOS a Linux (Windows je hotový).
- Prihlásenie Kerberos/SSO bez hesla, konektor Entra ID, upozornenie na blížiacu sa expiráciu hesla.
- Podpisovanie inštalátorov a .rdp súborov (rdpsign sa použije, ak je v config.json `RdpSigningThumbprint`).
- Synchronizácia lokálneho priečinka cez agenta, tieňovanie relácie, vodoznak, štatistiky.
- Zmena hesla v režime LDAP (v režime Windows/doména funguje).
