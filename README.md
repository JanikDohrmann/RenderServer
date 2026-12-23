# Blender RenderServer (.NET 10 `.slnx`)

Ein verteilter **Single- & Multi-Node LAN-RenderServer** für **Blender (Cycles, 4.x & 5.x)** auf Basis von **.NET 10**, **ASP.NET Core Minimal API**, **Blazor Interactive Server Dashboard**, **Scalar OpenAPI-Dokumentation** und **SQLite (EF Core 10, WAL)**.

- Basis-Architektur & Sicherheitskonzept: [docs/CONCEPT.md](docs/CONCEPT.md)
- Multi-Node-Architektur (Controller + Worker Nodes, Leasing, Fencing, Szenen-Cache): [docs/CONCEPT_MULTI_NODE.md](docs/CONCEPT_MULTI_NODE.md)

## Projektstruktur

- `src/RenderServer.Contracts` – DTOs, Enums und SSE-Live-Event-Verträge (Jobs, Nodes, System)
- `src/RenderServer.Domain` – Entitäten (`RenderJob`, `RenderTask`, `RenderAttempt`, `RenderNode`, `RenderValidationAttempt`, `JobArtifact`, `JobEvent`), `FramePlanner` und Statusregeln
- `src/RenderServer.Application` – Anwendungsfälle, validierte Optionen (`MultiNodeOptions`, `BlenderOptions`, `StorageOptions`, `SecurityOptions`) und Schnittstellen
- `src/RenderServer.Execution` – Wiederverwendbare Blender-Ausführungsbibliothek (Prozess-Runner, Profil-Resolver, Windows Job Object / Restricted Token, `render_override.py`, `SafeZipExtractor`, `BlendFileValidator`, `ImageHeaderInspector`)
- `src/RenderServer.Infrastructure` – EF Core 10 (SQLite mit `WAL`, automatischem integritätsgeprüftem Pre-Migration-Backup), unveränderlicher Szenen- und Artefaktspeicher, Fencing/Leasing-Scheduler, Capability-Matcher, Live-Secret-Store und Background-Worker
- `src/RenderServer.Web` – Zentraler Controller-Host (Minimal API mit `X-Api-Key`, Node-API mit `X-Node-Token`, Blazor-Dashboard mit Cookie-Login & Antiforgery, frei zugängliche OpenAPI-/Scalar-Doku unter `/docs`, SSE, Health Checks, optionaler lokaler Render-Worker, Windows-Dienst)
- `src/RenderServer.NodeAgent` – Eigenständiger Multi-Node Worker-Agent (Pull-Modell über HTTPS, Client-Side Lease Guard & Watchdog, kanonischer LRU-Szenen-Cache, DPAPI/chmod-600-Token-Speicher, Windows-Dienst / systemd)
- `tests/RenderServer.UnitTests` & `tests/RenderServer.IntegrationTests` – xUnit-Suite mit 86 automatisierten Tests (Unit-, API-, Crash-Recovery-, Multi-Node-Fencing- und Live-Blender-CLI-Tests)

## Schnellstart (Controller)

1. **Blender-Profile prüfen:** In `src/RenderServer.Web/appsettings.json` die Pfade zu den installierten `blender.exe`-Versionen anpassen (im reinen Controller-Only-Betrieb kann `MultiNode:EnableLocalRenderWorker = false` gesetzt werden).
2. **Dashboard-Passwort einrichten** (PBKDF2-Hash in `secrets/auth.json`):
   ```powershell
   dotnet run --project src/RenderServer.Web -- --setup-password "MeinSicheresPasswort123!"
   ```
3. **API-Key für REST-Clients erstellen** (SHA-256-Hash, sofort ohne Neustart gültig/widerrufbar):
   ```powershell
   dotnet run --project src/RenderServer.Web -- --create-api-key "Workstation-01"
   ```
4. **Server starten (lokal oder im LAN):**
   ```powershell
   # Standard (lokal)
   dotnet run --project src/RenderServer.Web

   # LAN-Entwicklungsprofil (http://0.0.0.0:5000)
   dotnet run --project src/RenderServer.Web --launch-profile http-lan
   ```
   - Blazor-Dashboard: `http://localhost:5000` (Nodes-Übersicht: `/nodes`)
   - Frei zugängliche Online-API-Dokumentation (Scalar / OpenAPI): `http://localhost:5000/docs`

## Zusätzliche Render-Nodes anbinden (`RenderServer.NodeAgent`)

1. **Auf dem Controller ein Node-Token erzeugen:**
   ```powershell
   dotnet run --project src/RenderServer.Web -- --create-node-token "render-node-01"
   ```
2. **Auf dem Worker-Node `src/RenderServer.NodeAgent/appsettings.json` anpassen** (`ControllerBaseUrl`, `NodeName`, `Blender:Profiles`, optional `TrustedCertificateThumbprint`) und das Token lokal geschützt ablegen:
   ```powershell
   dotnet run --project src/RenderServer.NodeAgent -- --setup-token "<rsn_...>"
   ```
3. **NodeAgent starten:**
   ```powershell
   dotnet run --project src/RenderServer.NodeAgent
   ```

## Produktiver Windows-Dienst & HTTPS-Einrichtung

Eine vollständige Vorlage für Kestrel mit HTTP-Redirect-Port (`5000`), HTTPS-Listener (`5001`) und Zertifikat liegt unter `src/RenderServer.Web/appsettings.Production.example.json` (als `appsettings.Production.json` übernehmen und Zertifikatspfad/-passwort setzen; `appsettings.Production.json` ist per `.gitignore` ausgeschlossen).

Empfohlene Einrichtung für den unbeaufsichtigten Dienstbetrieb unter Windows:

1. **Zwei eingeschränkte lokale Konten anlegen:** z. B. `RenderWebSvc` (für den Windows-Dienst `BlenderRenderServer`) und `RenderBlenderSvc` (als `Blender:ExecutionUsername`).
2. **NTFS-Berechtigungen setzen (`icacls`):**
   - `secrets\` & `data\renderserver.db`: nur `RenderWebSvc` und Administratoren (kein Zugriff für `RenderBlenderSvc`).
   - `data\jobs\...\package\`: Leserechte für `RenderBlenderSvc`.
   - `data\jobs\...\attempts\`: Schreibrechte für `RenderBlenderSvc`.
3. **Passwort für `RenderBlenderSvc` DPAPI-verschlüsselt hinterlegen:**
   ```powershell
   RenderServer.Web.exe --setup-blender-account-password "<Passwort>" --machine-scope
   ```
4. **Als Windows-Dienst registrieren:**
   ```powershell
   sc.exe create BlenderRenderServer binPath= "C:\Program Files\RenderServer\RenderServer.Web.exe" start= auto
   ```

## Build & Tests

```powershell
dotnet build RenderServer.slnx
dotnet test RenderServer.slnx
```
