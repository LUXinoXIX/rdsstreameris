# RSX Portál – RemoteApp aplikácie v prehliadači

Webový portál, ktorý spúšťa RemoteApp aplikácie z Windows Servera (RD Session Host) priamo v prehliadači
(Edge / Chrome) bez RDP klienta. Všetko beží **natívne na Windows** v jednej službe: portál a administrácia
v **C# / .NET 10**, vlastné RDP jadro postavené na knižnici **FreeRDP 3** a frontend v **React + TypeScript**.
Netreba WSL, Linux ani Docker.

> Stav: **prvá testovacia verzia (MVP)**. Návod na nasadenie a testovanie: [docs/INSTALACIA.md](docs/INSTALACIA.md).
> Všetky názvy firiem, serverov a používateľov v repozitári sú fiktívne.

## Čo obsahuje

| Časť | Priečinok | Popis |
|---|---|---|
| Portál + admin | `src/Rsx.Portal` | ASP.NET Core (.NET 10) ako Windows služba, HTTPS, natívna RDP brána (obraz, myš, klávesnica, schránka, disk) |
| RDP jadro | `native/rsxrdp` | Tenká C knižnica nad FreeRDP 3 (`rsxrdp.dll`), volaná z .NET |
| Frontend | `web` | React + TypeScript (Vite), zobrazovací klient `guacamole-common-js` |
| Tlačový agent | `src/Rsx.PrintAgent` | Ikona v lište na klientskom PC, tichá tlač PDF na lokálnu tlačiareň |
| Serverový inštalátor | `installer/server` | Inno Setup 7.1: sprievodca, predpoklady, AD, certifikát, služba, firewall, aktualizácia, odinštalácia |
| Klientsky inštalátor | `installer/client` | Inno Setup 7.1: tlačový agent, tichá inštalácia `/VERYSILENT /PORTAL=…` |
| Testy | `tests/Rsx.Portal.Tests` | Protokol prehliadača, mapovanie klávesnice, PNG, TOTP (RFC 6238), RADIUS, .rdp, aliasy |
| CI | `.github/workflows/build.yml` | Build, testy, inštalátory a predbežné vydanie (GitHub Release) |

## Architektúra (MVP)

```
Prehliadač ──HTTPS/WSS 443──► RsxPortal (Windows služba, .NET 10)
                                 │  prihlásenie: Windows/AD (LogonUser) alebo LDAPS, MFA: TOTP / RADIUS
                                 │  menu aplikácií podľa AD skupín, admin, branding, audit (SQLite)
                                 │  zápis RemoteApp do TSAppAllowList (len vlastné aliasy RSX_*)
                                 │  RDP jadro v tom istom procese (rsxrdp.dll = FreeRDP 3)
                                 └──RDP 3389 (NLA, RemoteApp ||RSX_…)──► RD Session Host (ten istý server)
Klientske PC: RsxPrintAgent na 127.0.0.1:47631 ◄── PDF z virtuálnej tlačiarne
```

Portál sám pripája RDP reláciu cez FreeRDP a do prehliadača posiela obraz ako PNG dlaždice po WebSockete
(protokol kompatibilný s `guacamole-common-js`), takže netreba guacd, WSL, Tomcat ani PostgreSQL. Dáta portálu sú v SQLite v `C:\ProgramData\RsxPortal`.

## Vývoj

```bash
# backend (Linux/macOS: demo prihlásenie, bez zápisu do registrov)
RSX_DATA_DIR=./data dotnet run --project src/Rsx.Portal
# frontend s proxy na portál (http://localhost:5080)
cd web && npm install && npm run dev
# testy
dotnet test
```

RDP jadro na Linuxe: `apt install freerdp3-dev cmake`, potom `cmake -S native/rsxrdp -B build && cmake --build build`
a `librsxrdp.so` skopírujte vedľa `RsxPortal.dll`. Na Windows ho zostaví CI cez vcpkg. Potrebný je aj `config.json`
v dátovom priečinku s `"AuthProvider": "Demo"` (príklad v [docs/INSTALACIA.md](docs/INSTALACIA.md#vývojový-režim)).

## Licencie tretích strán

FreeRDP 3, OpenSSL 3, guacamole-common-js – Apache License 2.0. zlib – zlib License. React, qrcode, cJSON – MIT. .NET – MIT.
