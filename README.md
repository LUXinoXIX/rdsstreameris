# RSX Portál – RemoteApp aplikácie v prehliadači

Webový portál, ktorý spúšťa RemoteApp aplikácie z Windows Servera (RD Session Host) priamo v prehliadači
(Edge / Chrome) bez RDP klienta. Streamovanie zabezpečuje **Apache Guacamole (guacd)**, nad ním je vlastný
portál a administrácia v **C# / .NET 10** a frontend v **React + TypeScript**.

> Stav: **prvá testovacia verzia (MVP)**. Návod na nasadenie a testovanie: [docs/INSTALACIA.md](docs/INSTALACIA.md).
> Všetky názvy firiem, serverov a používateľov v repozitári sú fiktívne.

## Čo obsahuje

| Časť | Priečinok | Popis |
|---|---|---|
| Portál + admin | `src/Rsx.Portal` | ASP.NET Core (.NET 10) ako Windows služba, HTTPS, WebSocket tunel do guacd |
| Frontend | `web` | React + TypeScript (Vite), klient `guacamole-common-js` |
| Tlačový agent | `src/Rsx.PrintAgent` | Ikona v lište na klientskom PC, tichá tlač PDF na lokálnu tlačiareň |
| Serverový inštalátor | `installer/server` | Inno Setup 7.1: sprievodca, predpoklady, AD, certifikát, WSL2 + guacd, služba, firewall, aktualizácia, odinštalácia |
| Klientsky inštalátor | `installer/client` | Inno Setup 7.1: tlačový agent, tichá inštalácia `/VERYSILENT /PORTAL=…` |
| Testy | `tests/Rsx.Portal.Tests` | Guacamole protokol, TOTP (RFC 6238), RADIUS, .rdp, aliasy |
| CI | `.github/workflows/build.yml` | Build, testy, inštalátory a predbežné vydanie (GitHub Release) |

## Architektúra (MVP)

```
Prehliadač ──HTTPS/WSS 443──► RsxPortal (Windows služba, .NET 10)
                                 │  prihlásenie: Windows/AD (LogonUser) alebo LDAPS, MFA: TOTP / RADIUS
                                 │  menu aplikácií podľa AD skupín, admin, branding, audit (SQLite)
                                 │  zápis RemoteApp do TSAppAllowList (len vlastné aliasy RSX_*)
                                 └──TCP 4822──► guacd 1.6 (WSL2 distribúcia RsxGuacd, len lokálne)
                                                   └──RDP 3389 (NLA, remote-app ||RSX_…)──► RD Session Host
Klientske PC: RsxPrintAgent na 127.0.0.1:47631 ◄── PDF z virtuálnej tlačiarne
```

Oproti návrhu je MVP zjednodušené: portál hovorí s guacd **priamo** (vlastný Guacamole WebSocket tunel),
takže netreba Guacamole web (Tomcat) ani PostgreSQL. Dáta portálu sú v SQLite v `C:\ProgramData\RsxPortal`.

## Vývoj

```bash
# backend (Linux/macOS: demo prihlásenie, bez zápisu do registrov)
RSX_DATA_DIR=./data dotnet run --project src/Rsx.Portal
# frontend s proxy na portál (http://localhost:5080)
cd web && npm install && npm run dev
# testy
dotnet test
```

Na vývoj stačí guacd v Dockeri (`docker run -p 4822:4822 guacamole/guacd:1.6.0`) a `config.json` v dátovom priečinku
s `"AuthProvider": "Demo"` (príklad v [docs/INSTALACIA.md](docs/INSTALACIA.md#vývojový-režim)).

## Licencie tretích strán

Apache Guacamole (guacd, guacamole-common-js) – Apache License 2.0. React, qrcode – MIT. .NET – MIT.
