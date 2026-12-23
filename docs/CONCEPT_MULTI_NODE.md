# Konzept für den Multi-Node-Ausbau des Blender RenderServers (.NET 10)

Dieses Dokument baut direkt auf dem bestehenden Single-Node-Konzept ([CONCEPT.md](CONCEPT.md)) und der aktuellen Implementierung auf. Es spezifiziert verbindlich, wie der RenderServer ohne Bruch der bestehenden Datenintegritäts- und Konsistenzgarantien zu einer verteilten Render-Farm mit einem zentralen Controller und beliebig vielen Windows- oder Linux-Render-Nodes erweitert wird.

---

## 1. Ziele, Leitprinzipien und Grenzen

| Bereich | Entscheidung |
| :--- | :--- |
| Topologie | **1 zentraler Controller** (`RenderServer.Web`) + **N Render-Nodes** (`RenderServer.NodeAgent`). Der Controller kann wahlweise mit lokalem In-Process-Worker (`Hybrid`) oder **vollständig ohne lokale Blender-Installation (`Controller-Only`)** betrieben werden. |
| Kommunikation | **Pull-basiert über HTTPS** (Nodes melden sich beim Controller). Kein SMB-/UNC-Netzlaufwerk und kein direkter Datenbankzugriff von den Nodes erforderlich. |
| Datenbank & Speicher | **SQLite (WAL)** und zentraler **Job-Storage** verbleiben exklusiv beim Controller. Erst oberhalb von ca. 20 gleichzeitigen Nodes oder bei Hochverfügbarkeit (mehrere Controller) wird ein Wechsel auf PostgreSQL + S3/Object-Storage nötig. |
| Betriebssysteme | Controller läuft auf Windows (oder Linux); Render-Nodes können **gemischt auf Windows und Linux** betrieben werden (z. B. Windows-Workstations + Linux-GPU-Server). |
| Integrität & Fencing | Alle bestehenden Garantien (PNG CRC-32, OpenEXR-Validierung, Auflösungsprüfung, SHA-256, `ArtifactIntegrityStatus`, Quarantäne) werden **zentral beim Controller** durchgesetzt — ergänzt um **Dateisystem- und Datenbank-Fencing** über unveränderliche Attempt-Pfade und `LeaseToken`. |
| Konsistenzgarantie | Standardmäßig bleiben **exakte Blender-Version** und **`StrictSameBackend`** (wie in v1) aktiv. Abweichungen (Patch-Versionen, gemischte Backends) müssen pro Job explizit erlaubt werden. |
| Abwärtskompatibilität | Bestehende Single-Node-Installationen werden über eine reguläre EF-Core-Migration inklusive **erzwungenem WAL-Backup** übernommen und laufen ohne Konfigurationsänderung weiter. |

**Warum Pull über HTTPS statt SMB-Freigabe?**
1. **Keine Plattform-Brüche:** Windows- und Linux-Nodes nutzen identische HTTP-Streams statt gemischter UNC-/CIFS-Mounts und abweichender Pfad-Mappings.
2. **Keine Dateisperren über das Netzwerk:** Der Controller schreibt als einziger Prozess in den finalen Job-Storage; Atomarität, Quarantäne und Cleanup bleiben vollständig unter seiner Kontrolle.
3. **Sichere Isolation:** Nodes benötigen keine SQLite-Dateifreigabe und sehen ausschließlich die Szenen der Tasks, auf die sie ein gültiges Lease besitzen.

---

## 2. Bestandsaufnahme & notwendige Entkopplung im Controller

Die bestehende Codebasis liefert bereits Task-Chunking (`RenderJob` → `RenderTask` → `RenderAttempt` → `JobArtifact`), klare Application-Schnittstellen (`IRenderTaskQueue`, `IRenderExecutor`, `IJobStorage`, `IRenderProgressReporter`) und den persistenten Integritätsstatus (`ArtifactIntegrityStatus`).

Für echten **Controller-Only-Betrieb ohne lokale Blender-Installation** müssen vorab vier konkrete Kopplungen im Bestand sauber aufgelöst werden:

| Bestehende Komponente | Aktuelle Kopplung | Erforderliche Entkopplung |
| :--- | :--- | :--- |
| `DependencyInjection.cs` | `RenderServer:DisableBackgroundWorkers` schaltet pauschal *alle* Background-Services ab (auch Validierung und Speicherbereinigung). | Trennung in **Controller-Kerndienste** (`ControllerBootstrapService`, `LeaseExpirationWorker`, `JobValidationWorker`, `StorageCleanupWorker` – laufen immer auf dem Controller) und **lokale Ausführung** (`RenderServer:EnableLocalRenderWorker`, Standard `true`, für Controller-Only `false`). |
| `RenderBackgroundWorkers.cs` | Datenbankmigration und Startup-Recovery hängen in `InProcessRenderWorker`. | Auslagerung in einen eigenen `ControllerBootstrapHostedService`, der unabhängig vom lokalen Render-Worker vor allen anderen Diensten startet. |
| `JobService.cs` | Joberstellung prüft `IBlenderProfileResolver.GetProfileAsync(...)` ausschließlich gegen lokal installierte Blender-Profile. | Einführung eines **`IBlenderProfileCatalog`**, der lokale Profile (falls `EnableLocalRenderWorker = true`) **und** Profile aller registrierten Nodes (`Connectivity == Online && SchedulingMode == Enabled`) zusammenführt. |
| `HealthEndpoints.cs` | `/health/ready` liefert `503 Service Unavailable`, sobald lokal kein Blender-Profil verfügbar ist. | `/health/ready` meldet `200 OK`, sobald Datenbank, Speicher **und mindestens eine ausführbare Profilquelle** (lokal **oder** ein aktiver Remote-Node) verfügbar sind — oder optional im Controller-Only-Modus `200 OK (Degraded)` mit expliziter Anzeige `availableRemoteNodes = 0`, konfigurierbar über `Health:RequireExecutionCapacityForReadiness`. |

---

## 3. Erweiterte Solution- & Projektstruktur (`.slnx`)

Damit der `RenderServer.NodeAgent` schlank bleibt und **weder EF Core noch SQLite** einbinden muss, werden die reinen Ausführungs-, Blender- und Paketierungsbausteine in ein gemeinsames Projekt `RenderServer.Execution` extrahiert:

```text
RenderServer/
├── RenderServer.slnx
├── docs/
│   ├── CONCEPT.md
│   └── CONCEPT_MULTI_NODE.md
├── src/
│   ├── RenderServer.Contracts/        # Bestehende Client-DTOs + neue Node-API-DTOs (Capabilities, Lease, Heartbeat, Validation)
│   ├── RenderServer.Domain/           # + RenderNode, RenderValidationAttempt, NodeConnectivity, NodeSchedulingMode, Policies
│   ├── RenderServer.Application/      # + INodeRegistry, IBlenderProfileCatalog, ILeaseManager, Capability-Matcher
│   ├── RenderServer.Execution/        # NEU (extrahiert): BlenderProcessRunner, ManagedBlenderProcess,
│   │                                  #   BlenderProfileResolver, BlenderOutputParser, WindowsJobObject,
│   │                                  #   SafeZipExtractor, BlendFileValidator, ImageHeaderInspector, render_override.py
│   ├── RenderServer.Infrastructure/   # EF Core 10 (SQLite), LocalJobStorage (Fenced Immutable Paths), Queue,
│   │                                  #   ControllerBootstrapHostedService, LeaseExpirationWorker (nutzt Execution)
│   ├── RenderServer.Web/              # Controller: Dashboard (+ /nodes), Client-API, Node-API (/api/nodes/**)
│   └── RenderServer.NodeAgent/        # NEU: Eigenständiger Worker-Host (Windows Service / Linux systemd, nutzt Execution)
└── tests/
    ├── RenderServer.UnitTests/        # + Capability-Matcher, Lease-Regeln, Node-Zustandsautomat, Cache-Eviction
    └── RenderServer.IntegrationTests/ # + Fenced Publishing, Lease-Ablauf, Controller-Neustart, Controller-Only, 2-Node-E2E
```

---

## 4. Systemarchitektur

```mermaid
flowchart LR
    subgraph Clients["Clients im LAN"]
        Browser["Browser (Blazor Dashboard)"]
        ApiClient["REST / SSE Clients"]
    end

    subgraph Controller["Controller: RenderServer.Web (.NET 10)"]
        Auth["Auth: Cookie / X-Api-Key / X-Node-Token"]
        Dashboard["Dashboard inkl. /nodes"]
        ClientApi["Client-API (/api/**)"]
        NodeApi["Node-API (/api/nodes/**)"]
        Bootstrap["ControllerBootstrapHostedService\n(Migration + WAL-Backup + Recovery)"]
        Queue["SqliteRenderTaskQueue & Capability-Matcher"]
        Watchdog["LeaseExpirationWorker (alle 15 s)"]
        LocalWorker["Optional: InProcessRenderWorker"]
        DB[("SQLite WAL (EF Core 10)")]
        Store[("Zentraler Job-Storage\n(Immutable Packages & Attempt-Artifacts)")]
    end

    subgraph Node1["Render-Node 1 (Windows / RTX GPU)"]
        Agent1["RenderServer.NodeAgent"]
        Cache1[("Lokaler Szenen-Cache (SHA-256)")]
        Blender1["Blender 5.3.1 / 4.x (OptiX/CUDA)"]
    end

    subgraph Node2["Render-Node 2 (Linux / GPU oder CPU)"]
        Agent2["RenderServer.NodeAgent"]
        Cache2[("Lokaler Szenen-Cache (SHA-256)")]
        Blender2["Blender 5.3.1 (HIP/CPU)"]
    end

    Browser -->|"HTTPS + Cookie"| Auth --> Dashboard
    ApiClient -->|"HTTPS + X-Api-Key"| Auth --> ClientApi
    Dashboard --> Queue
    ClientApi --> Queue
    NodeApi --> Queue
    Bootstrap --> DB
    Queue --> DB
    Queue --> Store
    Watchdog --> Queue
    LocalWorker <--> Queue

    Agent1 <-->|"HTTPS + X-Node-Token\n(Register, Claim, Heartbeat, Scene-Pull, Frame-Push)"| Auth
    Agent2 <-->|"HTTPS + X-Node-Token"| Auth
    Auth --> NodeApi

    Agent1 --> Cache1
    Agent1 --> Blender1
    Agent2 --> Cache2
    Agent2 --> Blender2
```

---

## 5. Datenmodell, Zustände und Migrationssicherheit

### 5.1 Trennung von Erreichbarkeit und Administration (`RenderNode`)

Erreichbarkeit und administrativer Zustand sind **zwei unabhängige Enums**, damit ein Node gleichzeitig `Offline` und `Draining` (oder `Disabled`) sein kann und ein Neustart einen administrativen Zustand niemals überschreibt:

```csharp
public enum NodeConnectivity
{
    Online,
    Offline
}

public enum NodeSchedulingMode
{
    Enabled,
    Draining,
    Disabled
}
```

| Feld (`RenderNode`) | Typ | Beschreibung |
| :--- | :--- | :--- |
| `Id` | `Guid` | Eindeutige Node-ID. |
| `Name` | `string` | Eindeutiger Anzeigename im Dashboard (z. B. `workstation-rtx4090`). |
| `HostName` | `string` | Rechnername laut OS. |
| `OperatingSystem` | `string` | z. B. `Windows 11 24H2` oder `Ubuntu 24.04`. |
| `AgentVersion` | `string` | Version des `RenderServer.NodeAgent`. |
| `Connectivity` | `NodeConnectivity` | `Online` oder `Offline` (rein technisch über Heartbeats gesteuert). |
| `SchedulingMode` | `NodeSchedulingMode` | `Enabled`, `Draining` oder `Disabled` (rein administrativ; bleibt bei Re-Registrierung unverändert!). |
| `MaxConcurrentTasks` | `int` | Maximale parallele Slots auf diesem Node (Standard `1`). |
| `CapabilitiesJson` | `string` | JSON mit verfügbaren Blender-Profilen, **exakten Versionen** (z. B. `5.3.1`), Cycles-Backends (`OPTIX`, `CUDA`, `HIP`, `ONEAPI`, `CPU`), GPU-Namen und VRAM. |
| `TagsJson` | `string` | Optionale Labels (z. B. `["gpu-high-vram"]`). |
| `TokenId` | `string` | Referenz auf das zugehörige Node-Token im Secret Store. |
| `RegisteredAtUtc` | `DateTime` | Erstregistrierung. |
| `LastHeartbeatAtUtc` | `DateTime` | Letztes Lebenszeichen — wird durch **jeden** Node-, Render-Attempt- und Validation-Attempt-Heartbeat aktualisiert. |
| `DrainReason` | `string?` | Optionaler Hinweis im Drain-Modus. |

**Verbindliche Regeln für `RenderNode`:**
- `POST /api/nodes/register` setzt `Connectivity = Online`, aktualisiert `CapabilitiesJson`, `HostName`, `OperatingSystem`, `AgentVersion` und `LastHeartbeatAtUtc`, **verändert `SchedulingMode` aber niemals**.
- Neue Tasks oder Validierungen dürfen ausschließlich an Nodes mit `Connectivity == Online && SchedulingMode == Enabled` vergeben werden.

### 5.2 Erweiterungen bestehender Entitäten

- **`RenderTask`**:
  - `LeaseRecoveryCount` (`int`, getrennt von `RetryCount` für echte Blender-Renderfehler).
- **`RenderAttempt`**:
  - `NodeId` (`Guid?`, `null` = lokaler In-Process-Worker, sonst FK auf `RenderNode`).
  - `NodeNameSnapshot` (`string?`, bleibt auch nach späterem Löschen eines Nodes historisch lesbar).
  - `LeaseToken` (`Guid`, eindeutiges **Fencing-Token** pro Ausführungsversuch).
  - `LeaseExpiresAtUtc` (`DateTime?`, absoluter Ablaufzeitpunkt bei Remote-Attempts).
  - `LastHeartbeatAtUtc` (`DateTime?`).
- **`RenderJob`**:
  - `SceneRevision` (`int`, monoton steigend bei erneutem Upload im `Draft`-Status).
  - `ScenePackageRelativePath` (`string?`, Pfad des unveränderlichen Distributionspakets im Job-Storage).
  - `ScenePackageSha256` (`string?`, SHA-256 über **exakt die ausgelieferten Bytes** des Distributionspakets).
  - `ScenePackageSizeBytes` (`long`, für Quotenberechnung und Node-Speicherprüfung).
  - `ActiveValidationAttemptId` (`Guid?`, Verweis auf den aktuell autorisierten Validierungsversuch).
  - `ValidationQueuedAtUtc` (`DateTime?`, Zeitpunkt, seit dem der Job im Status `Validating` unreserviert auf einen Node wartet; Basis für das Wartezeitlimit).
  - `ValidationLeaseRecoveryCount` (`int`, persistenter Zähler für abgelaufene Validierungs-Leases; wird bei erneutem Enqueue aus `Draft` auf `0` zurückgesetzt).
  - `CanCancel` wird erweitert auf `Validating`, `Queued` und `Running` (bisher nur `Queued` und `Running`).
  - `BlenderVersionMatchPolicy` (`enum`: Standard **`Exact`**, optional `AllowPatchDifference` für `Major.Minor.*`).
  - `BackendConsistencyPolicy` (`enum`: Standard **`StrictSameBackend`**, optional `AllowPerNodeBackend`).

### 5.3 Neue Entität `RenderValidationAttempt` (Fenced Remote-Validierung)

Remote-Validierung nutzt exakt dieselbe Lease- und Fencing-Mechanik wie Render-Attempts:

| Feld | Typ | Beschreibung |
| :--- | :--- | :--- |
| `Id` | `Guid` | `ValidationAttemptId`. |
| `JobId` | `Guid` | Zugehöriger `RenderJob`. |
| `SceneRevision` | `int` | Szenenrevision zum Zeitpunkt des Claims. |
| `ScenePackageSha256` | `string` | Paket-Hash zum Zeitpunkt des Claims. |
| `NodeId` | `Guid?` | Ausführender Node (`null` bei lokaler Validierung). |
| `LeaseToken` | `Guid` | Eindeutiges Fencing-Token. |
| `LeaseExpiresAtUtc` | `DateTime?` | Absoluter Lease-Ablaufzeitpunkt. |
| `LastHeartbeatAtUtc` | `DateTime?` | Letzter Heartbeat. |
| `Status` | `RenderAttemptStatus` | `Running`, `Completed`, `Failed`, `Cancelled`, `Interrupted` (nutzt direkt das bestehende `RenderAttemptStatus`-Enum). |
| `DetectedBlenderVersion` | `string?` | Exakte vom Node ermittelte Blender-Version. |
| `ResolvedBackend` | `string?` | Tatsächlich aufgelöstes Cycles-Backend (`OPTIX`, `CUDA`, `HIP`, `ONEAPI`, `CPU`). |
| `FallbackReason` | `string?` | Grund für eventuellen CPU-Fallback bei `ComputeDevice = Auto`. |
| `SceneWidth` / `SceneHeight` | `int?` | Effektive erwartete Bildgröße inkl. Skalierung & Border/Crop. |
| `EffectiveSettingsJson` | `string?` | Effektive Cycles-Einstellungen. |
| `MissingAssetsJson` | `string?` | Liste fehlender externer Assets. |
| `ErrorMessage` | `string?` | Fehlerdetails bei Fehlschlag. |
| `StartedAtUtc` / `EndedAtUtc` | `DateTime` / `DateTime?` | Zeitstempel. |

### 5.4 Zwingendes WAL-Backup vor jeder EF-Core-Migration

`DatabaseMigrationHelper.MigrateSafelyAsync` sicherte bisher nur beim Upgrade alter `EnsureCreated`-Datenbanken ohne Migrationshistorie. Das wird erweitert:
- Vor **jeder** ausstehenden EF-Core-Migration (`(await db.Database.GetPendingMigrationsAsync()).Any()`) erstellt der Helper verpflichtend eine native SQLite-Online-Sicherung über `SqliteConnection.BackupDatabase()` (inkl. noch nicht übertragener WAL-Daten) sowie eine anschließende Prüfung mit `PRAGMA integrity_check`.
- Schlägt das Backup oder der Integritätscheck fehl, wird die Migration abgebrochen und der Server startet nicht mit halb migriertem Schema.
- Alte Migrations-Backups werden auf die letzten `N` Sicherungen (Standard: 5) rotiert.

---

## 6. Unveränderliches Szenen-Distributionspaket (Storage-Vertrag)

Im bisherigen `LocalJobStorage.cs` wird ein hochgeladenes `.zip`-Archiv nach dem Entpacken gelöscht (`File.Delete(uploadedFilePath)`). Für die Verteilung an Remote-Nodes ist stattdessen ein unveränderliches Distributionspaket erforderlich:

1. **Einzelne `.blend`-Datei:**
   - Behält wie im bestehenden `LocalJobStorage.cs` ihren bereinigten **ursprünglichen Dateinamen** bei und wird als unveränderliches Paket unter `package/rev_{SceneRevision}/{originalSafeFileName}.blend` gespeichert; `ScenePackageSha256` wird während des Streaming-Uploads berechnet.
   - `SceneEntryRelativePath` ist `{originalSafeFileName}.blend`.
2. **`.zip`-Szenenpaket:**
   - Während des Streaming-Uploads wird das Archiv in eine temporäre Datei geschrieben und gleichzeitig gehasht (`SHA-256`).
   - Das Archiv wird vollständig über `SafeZipExtractor` (Zip-Slip, Symlinks, ADS, reservierte Windows-Namen, Größen- und Kompressionslimits, `.blend`-Header-Validierung und Kandidaten-Ermittlung) geprüft.
   - Das validierte Original-ZIP bleibt unverändert unter `package/rev_{SceneRevision}/scene_package.zip` gespeichert; `ScenePackageSha256` ist exakt der Hash dieser ausgelieferten Bytes.
   - Im **Controller-Only-Modus** (`EnableLocalRenderWorker = false`) wird das temporäre Entpackverzeichnis nach der Strukturprüfung wieder gelöscht (kein doppelter Speicherverbrauch auf dem Controller).
   - Im **Hybrid-Modus** (lokaler Worker aktiv) kann der lokale Worker ebenfalls direkt aus dem Paket in ein lokales Cache-Verzeichnis entpacken (einheitlicher Codepfad mit Remote-Nodes).
3. **Quoten- und Speicherplatzrechnung:**
   - `EnsureEnoughFreeSpaceForOperation` und `GetJobDiskUsageBytes` berücksichtigen explizit `package/` + eventuelles lokales Extraktionsverzeichnis + `staging/` + `output/`.
4. **Auslieferung an Nodes:**
   - `ClaimedRenderTask` und `ClaimedValidationTask` liefern `SceneRevision`, `ScenePackageType`, `ScenePackageSha256`, `ScenePackageSizeBytes` und `SceneEntryRelativePath` (die vom Benutzer gewählte Hauptszene) mit.
5. **Zentrale Migration bestehender Szenen (`EnsureScenePackageAsync`):**
   - Eine zentrale, idempotente Methode `EnsureScenePackageAsync(Guid jobId, CancellationToken ct)` wird **vor jedem Remote-Render-Claim und vor jedem Remote-Validation-Claim** (sowie optional beim Enqueue bestehender `Draft`-Jobs) ausgeführt, sobald für einen Job mit Szene (`ScenePackageType != None`) noch kein Distributionspaket existiert (`ScenePackageSha256 == null` oder Datei fehlt).
   - Sie deckt **sämtliche** Bestandszustände ab (`Draft` mit hochgeladener Szene, `Validating`, `Queued`, `Running` beim Upgrade, `Failed`):
     - **Einzelne `.blend`-Datei:** Kopiert die bestehende Datei unter Beibehaltung ihres ursprünglichen Dateinamens nach `package/rev_{rev}/{originalSafeFileName}.blend`, berechnet `ScenePackageSha256` und `ScenePackageSizeBytes` und übernimmt `SceneEntryRelativePath` konsistent.
     - **Entpacktes `.zip`-Verzeichnis ohne Archiv:** Erzeugt unter einer jobbezogenen Sperre und Speicherplatzprüfung einmalig ein deterministisches `package/rev_{rev}/scene_package.zip` aus dem bestehenden `scene/`-Baum (sortierte relative Pfade, feste Zeitstempel), berechnet `ScenePackageSha256` und `ScenePackageSizeBytes` und persistiert `ScenePackageType`, `SceneRevision`, `SceneEntryRelativePath`, `ScenePackageRelativePath`, `ScenePackageSha256` und `ScenePackageSizeBytes` atomar in SQLite.

---

## 7. Fenced Artifact Publishing (Datenbank- UND Dateisystem-Fencing)

Um das Race-Condition-Szenario auszuschließen, bei dem ein verspäteter Node A eine Datei im gemeinsamen `output/`-Verzeichnis ablegt und Node B diese anschließend versehentlich als sein eigenes Ergebnis registriert, wird die Veröffentlichung zweistufig über **unveränderliche, Attempt-spezifische Pfade** umgesetzt:

### 7.1 Unveränderliche Pfade pro Attempt **und** Upload (`uploadId`)
Jeder einzelne Upload erhält serverseitig eine neue eindeutige `uploadId` (`Guid.NewGuid()`), sodass selbst konkurrierende oder wiederholte Uploads desselben Attempts auf Dateisystemebene **niemals kollidieren** und echte Unveränderlichkeit garantiert bleibt:
- **Staging während Upload & Validierung:**
  `staging/attempts/{attemptId}/{uploadId}/frame_{frame:D4}.tmp` (und `preview.tmp`).
- **Veröffentlichtes Original & Vorschau (unveränderlich, pro Upload eindeutig):**
  - Original: `output/attempts/{attemptId}/{uploadId}/frame_{frame:D4}.{ext}`
  - Vorschau: `previews/attempts/{attemptId}/{uploadId}/frame_{frame:D4}.png`
- `JobArtifact.RelativePath` und `JobArtifact.PreviewRelativePath` zeigen direkt auf diese unveränderlichen Pfade.
- Einzel-Downloads (`Content-Disposition`) und ZIP-Exporte verwenden weiterhin saubere Dateinamen (`frame_0001.png` / `frame_0001.exr`), sodass Clients und Dashboard keinerlei Unterschied sehen, **weder zwei Attempts noch zwei Retries desselben Attempts auf Dateisystemebene jemals denselben Pfad teilen können**.

### 7.2 Verbindlicher Ablauf bei Frame-Upload (`POST /api/nodes/attempts/{attemptId}/frames/{frame}`)
1. **Vorab-Fencing (Fail-Fast vor Body-Transfer):**
   Prüfung in SQLite, ob `(NodeId, AttemptId, LeaseToken)` aktiv sind, `LeaseExpiresAtUtc > UtcNow`, der Job nicht `Cancelling`/`Cancelled` ist und `frame` zur Frame-Liste des Tasks gehört. Andernfalls sofort `409 Conflict` (`lease_expired` / `attempt_not_active` / `job_cancelled`).
2. **Registrierung des aktiven Uploads, Staging & vollständige zentrale Validierung:**
   Vor dem ersten Dateizugriff registriert der Controller die frische `uploadId` in einem prozessweiten `ActiveUploadRegistry` (`ConcurrentDictionary<Guid, ActiveUploadLease>`), das erst im `finally`-Block **nach** DB-Commit oder eigenem Rollback wieder freigegeben wird. Original und optionale Vorschau werden per Stream unter dieser `uploadId` ins Staging geschrieben (mit atomarer Speicherplatzreservierung). Der Controller berechnet den tatsächlichen `SHA-256`, prüft ihn gegen den vom Node übermittelten Header/Metadaten-Hash (bei Abweichung `400 Bad Request`), und validiert vollständig PNG (inkl. CRC-32) bzw. OpenEXR (inkl. Offset-Table) sowie `ExpectedWidth` × `ExpectedHeight`.
3. **Verschieben an den Upload-eigenen unveränderlichen Pfad:**
   Atomares `File.Move` nach `output/attempts/{attemptId}/{uploadId}/frame_{frame:D4}.{ext}` (und ggf. `previews/attempts/{attemptId}/{uploadId}/frame_{frame:D4}.png`). Da `{uploadId}` pro Request eindeutig und im `ActiveUploadRegistry` geschützt ist, kann Schritt 3 weder bei einem Retry an einer vorhandenen Datei scheitern (`IOException`) noch durch eine parallele Speicherbereinigung gelöscht werden.
4. **Transaktionales Final-Fencing & DB-Commit (`BEGIN IMMEDIATE`):**
   Die Datenbank entscheidet innerhalb einer Schreibtransaktion verbindlich, welcher Upload gewinnt:
   - Prüfung: `Attempt.Id == attemptId`, `Attempt.NodeId == nodeId`, `Attempt.LeaseToken == leaseToken`, `Attempt.Status == Running`, `Attempt.LeaseExpiresAtUtc > UtcNow`, `Task.ActiveAttemptId == attemptId`, `Job.Status` ist `Queued` oder `Running`.
   - **Idempotenz-Prüfung (verlorene HTTP-Antwort oder konkurrierender Retry):** Existiert bereits ein `Valid`-Artefakt für `(JobId, FrameNumber)`:
     - Gehört es zu **demselben `AttemptId`** und stimmt **`Sha256` exakt überein** → Transaktion beenden, das verlierende Verzeichnis `output/attempts/{attemptId}/{uploadId}/` (und zugehörige Vorschau) löschen und die bestehende `ArtifactId` mit **`200 OK`** zurückgeben.
     - Gehört es zu demselben `AttemptId` mit **abweichendem `Sha256`** → **`409 Conflict` (`artifact_checksum_mismatch`)**, verlierendes `{uploadId}`-Verzeichnis löschen, bestehendes Artefakt niemals überschreiben.
     - Gehört es zu einem **anderen `AttemptId`** (anderer autorisierter Attempt war schneller oder aktueller Attempt ist ungültig) → **`409 Conflict`**, verlierendes `{uploadId}`-Verzeichnis löschen.
   - Ist alles gültig: `JobArtifact` mit `IntegrityStatus = Valid` und den Pfaden dieser `uploadId` einfügen und Transaktion committen.
5. **Schutz laufender Uploads & sicheres Cleanup verwaister Verzeichnisse:**
   - **Request-Abbruch / Fehlerbehandlung nach DB-Commit:** Sobald der Datenbank-Commit erfolgreich war (`committed == true`), darf der Request-Fehlerhandler (z. B. bei Verbindungsabbruch während des Schreibens der HTTP-Antwort) **niemals** das registrierte Upload-Verzeichnis löschen. Nur bei eindeutig fehlgeschlagenem oder abgewiesenem Upload (sowie beim verlierenden Duplikat einer idempotenten Wiederholung) löscht der Request **ausschließlich seine eigene nicht referenzierte `uploadId`**. Ist das Commit-Ergebnis unklar (z. B. Exception während `CommitAsync()`), prüft der Fehlerhandler **vor** jedem Löschen nochmals gegen SQLite, ob bereits ein `JobArtifact` auf diese `uploadId` verweist (und löscht bei vorhandenem Eintrag oder nicht erreichbarer DB nicht, sondern überlässt dies dem sicheren Orphan-Cleanup). Erst danach wird die `uploadId` aus dem `ActiveUploadRegistry` ausgetragen.
   - **Laufende Speicherbereinigung (`StorageCleanupWorker`):** Überspringt zwingend jede `uploadId`, die im `ActiveUploadRegistry` verzeichnet ist, und prüft unmittelbar vor dem Löschen eines nicht aktiven Verzeichnisses nochmals gegen SQLite (`JobArtifact.RelativePath` / `PreviewRelativePath`), dass keine Datenbankreferenz existiert (zusätzliche Sicherheitsmarge über Mindestalter im Betrieb, z. B. 5 Minuten).
   - **Controller-Start (`ControllerBootstrapHostedService`):** Räumt sämtliche verwaisten `staging/attempts/`- und nicht in SQLite referenzierten `{uploadId}`-Verzeichnisse (z. B. nach Absturz zwischen Schritt 3 und Schritt 4) vollständig auf, **bevor** die HTTP-Endpunkte neue Uploads entgegennehmen.

---

## 8. Exaktes Lease-, Heartbeat- und Lebenszyklus-Protokoll

### 8.1 Mathematische und zeitliche Lease-Regeln (verbindlich)

- **Gleitende, absolute Verlängerung (niemals additiv!):**
  ```csharp
  attempt.LeaseExpiresAtUtc = utcNow.AddSeconds(_multiNodeOptions.LeaseDurationSeconds);
  attempt.LastHeartbeatAtUtc = utcNow;
  node.LastHeartbeatAtUtc = utcNow;
  node.Connectivity = NodeConnectivity.Online;
  ```
  Mit den Standardwerten `HeartbeatIntervalSeconds = 15`, `LeaseDurationSeconds = 60` und `WatchdogIntervalSeconds = 15` beträgt die maximale Zeit bis zur **Freigabe zur Neuvergabe** durch den Watchdog **konstant ≤ 75 Sekunden** nach dem letzten Heartbeat — unabhängig davon, ob der Node 1 Minute oder 10 Stunden gerendert hat *(die tatsächliche Übernahme hängt anschließend noch von einem freien Node und dessen Claim-Intervall ab)*.
- **Sofortiger Heartbeat-Start:**
  Der Node startet die Heartbeat-Schleife **unmittelbar nach Erhalt der Claim-Antwort** — noch **vor** Szenen-Download und Entpacken — und hält sie aktiv über die gesamte Dauer von Download, Extraktion, Blender-Rendering und abschließendem Frame-/Log-Upload bis zum erfolgreichen `complete`. Ein 5-minütiger Download einer 1-GB-Szene hält den Lease durchgehend gültig.
- **Keine Wiederbelebung abgelaufener Leases:**
  Ist in der Datenbank `attempt.LeaseExpiresAtUtc <= utcNow`, `attempt.Status != Running` oder `task.ActiveAttemptId != attempt.Id`, lehnt der Controller den Heartbeat zwingend mit **`409 Conflict` (`lease_expired`)** ab. Ein abgelaufener Lease wird niemals verlängert.
- **Selbstabschaltung auf dem Node (Client-Side Lease Guard ab Sendezeitpunkt):**
  Der Node erfasst den monotonen Zeitstempel (`Stopwatch.GetTimestamp()`) **unmittelbar vor dem Absenden** sowohl des initialen `claim`-Requests als auch jedes `heartbeat`-Requests (`requestSentAt`). Erst wenn der Controller diese Anfrage mit `200 OK` bestätigt, setzt der Node `lastConfirmedLeaseOrigin = requestSentAt`. Erreicht `Stopwatch.GetElapsedTime(lastConfirmedLeaseOrigin)` den Schwellenwert `LeaseDurationSeconds - SelfFenceSafetyMarginSeconds` (z. B. `60 s - 5 s = 55 s`), **beendet der Node seinen Blender-Prozess eigenständig** und verwirft die lokalen Temp-Dateien. Da der Controller den Lease frühestens zum Zeitpunkt `requestSentAt` verlängert haben kann, schaltet der Node auch bei verzögerten HTTP-Antworten (z. B. 10 s Latenz) **streng vor** dem tatsächlichen Lease-Ablauf auf dem Controller ab.
- **Benutzerabbruch:**
  Heartbeat antwortet mit `{ "shouldCancel": true, "reason": "UserRequested" }`. Der Node terminiert Blender umgehend und sendet `complete` mit `WasCancelled = true`.
- **Node-Host-Shutdown:**
  Bei regulärem Dienst-Stopp beendet der Node Blender geordnet und sendet (mit kurzem Timeout von 5 s) `complete` mit `WasHostShutdown = true`. Der Controller markiert den Attempt als `Interrupted` und reiht fehlende Frames **ohne Verbrauch des Retry-Budgets** wieder ein.

### 8.2 Sequenzdiagramm (inkl. sofortigem Heartbeat & Fenced Publishing)

```mermaid
sequenceDiagram
    participant Node as RenderServer.NodeAgent
    participant Ctrl as Controller (/api/nodes)
    participant DB as SQLite (Queue)
    participant Store as Job-Storage
    participant Blender as Blender CLI (lokal auf Node)

    Node->>Ctrl: POST /api/nodes/register (Capabilities, Version, Slots)
    Ctrl->>DB: Connectivity=Online (SchedulingMode unverändert!)
    Ctrl-->>Node: 200 OK (NodeId, Heartbeat=15s, Lease=60s)

    Node->>Ctrl: POST /api/nodes/{nodeId}/tasks/claim
    Ctrl->>DB: Atomarer Claim + LeaseExpiresAtUtc = UtcNow + 60s
    Ctrl-->>Node: 200 OK (AttemptId, LeaseToken, SceneSha256, PendingFrames)

    par Sofortige Heartbeat-Schleife (alle 15 s ab Claim bis Complete)
        loop Solange Attempt aktiv
            Node->>Ctrl: POST /api/nodes/{nodeId}/attempts/{attemptId}/heartbeat (LeaseToken, Phase, Progress)
            Ctrl->>DB: LeaseExpiresAtUtc = UtcNow + 60s; Node.LastHeartbeat = UtcNow
            Ctrl-->>Node: 200 OK ({ shouldCancel: false, leaseExpiresAtUtc })
        end
    and Arbeitsablauf (Download → Render → Fenced Upload → Complete)
        alt Szene (ScenePackageSha256) nicht im lokalen Cache
            Node->>Ctrl: GET /api/nodes/jobs/{jobId}/scene (If-None-Match)
            Ctrl->>Store: Unveränderliches Paket streamen
            Ctrl-->>Node: 200 OK (Stream + X-Scene-Sha256)
            Node->>Node: SHA-256 prüfen & sicher in Cache entpacken
        end

        Node->>Blender: Blender starten (PendingFrames, exakte Version & Backend)

        loop Pro gerendertem Frame N
            Blender-->>Node: RenderServerPreview: frame=N
            Node->>Ctrl: POST /api/nodes/attempts/{attemptId}/frames/{N} (LeaseToken, Sha256, Stream)
            Ctrl->>Store: Staging → PNG/EXR/Auflösung/SHA-256 prüfen → output/attempts/{attemptId}/{uploadId}/
            Ctrl->>DB: Transaktionales Final-Fencing → JobArtifact (Valid) committen
            Ctrl-->>Node: 200 OK (ArtifactId)
        end

        Blender-->>Node: ExitCode 0
        Node->>Ctrl: POST /api/nodes/attempts/{attemptId}/complete (LeaseToken, Result, Log)
        Ctrl->>DB: Attempt & Task abschließen, Jobstatus neu berechnen
        Ctrl-->>Node: 200 OK
    end
```

---

## 9. Node-API Spezifikation (`/api/nodes/**`)

Alle Endpunkte erfordern bei aktiviertem `Security:RequireHttps = true` (Standard in Produktion) **verbindlich HTTPS** (ohne HTTPS antwortet der Controller mit `426 Upgrade Required`; nur für lokale Entwicklung/Tests per `Security:RequireHttps = false` abschaltbar) sowie ein gültiges **`X-Node-Token`** (Autorisierungs-Policy `NodeOnly`). Client-API-Keys (`X-Api-Key`) erhalten grundsätzlich `401`/`403`. Das `X-Node-Token` ist fest an eine `NodeId` gebunden; jede Anfrage prüft `AuthenticatedNodeId == routeNodeId` bzw. `attempt.NodeId`.

**Gemeinsames Slot-Budget (Render- und Validierungs-Claims):**
Da sowohl Render-Tasks als auch Szenen-Validierungen einen Blender-Prozess starten, teilen sich beide dieselbe atomare Reservierungssperre und dasselbe Slot-Budget pro Node:
```csharp
var occupiedSlots = activeRenderAttempts + activeValidationAttempts;
var canClaim = occupiedSlots < node.MaxConcurrentTasks;
```

| Methode | Pfad | Zweck | Statuscodes |
| :--- | :--- | :--- | :--- |
| `POST` | `/api/nodes/register` | Registriert/aktualisiert Node & Capabilities; setzt `Connectivity = Online`, belässt `SchedulingMode` unverändert. | `200`, `401`, `403`, `426` |
| `POST` | `/api/nodes/{nodeId}/heartbeat` | Leerlauf-Lebenszeichen (aktualisiert `LastHeartbeatAtUtc`, liefert `SchedulingMode`). | `200`, `401`, `403`, `404`, `426` |
| `POST` | `/api/nodes/{nodeId}/tasks/claim` | Atomare Reservierung eines passenden Render-Tasks (`Connectivity == Online && SchedulingMode == Enabled`, Capability-Match, `occupiedSlots < MaxConcurrentTasks`, inkl. `EnsureScenePackageAsync`). | `200`, `204`, `403`, `426` |
| `POST` | `/api/nodes/{nodeId}/attempts/{attemptId}/heartbeat` | Gleitende Lease-Verlängerung (`UtcNow + LeaseDuration`), Fortschritt/Log-Tail, liefert `shouldCancel` & `leaseExpiresAtUtc`. Aktualisiert auch `RenderNode.LastHeartbeatAtUtc`. | `200`, `409` (Lease abgelaufen) |
| `GET` | `/api/nodes/jobs/{jobId}/scene` | Streamt unveränderliches Distributionspaket (nur bei aktivem Render- oder Validation-Lease auf `jobId`). Unterstützt `If-None-Match` (`ScenePackageSha256`). | `200`, `304`, `403`, `404` |
| `POST` | `/api/nodes/attempts/{attemptId}/frames/{frame}` | Fenced Multipart-Stream-Upload unter eindeutiger `uploadId` (Original + Preview + `LeaseToken` + `Sha256`). Idempotent bei identischem Attempt & Hash (`200`), `409` bei abweichendem Hash oder ungültigem Lease. | `200`, `400`, `409` |
| `POST` | `/api/nodes/attempts/{attemptId}/complete` | Fenced Abschlussmeldung (`LeaseToken`, Status, `WasHostShutdown`, `ExitCode`, `DeviceInfoJson`, Log-Upload). **Idempotent:** Wiederholung mit identischem `(NodeId, AttemptId, LeaseToken)` und übereinstimmendem Endstatus nach verlorener HTTP-Antwort liefert `200 OK`; abweichendes Ergebnis oder falsches Token liefert `409 Conflict`. | `200`, `409` |
| `POST` | `/api/nodes/{nodeId}/validations/claim` | Atomare Reservierung einer ausstehenden Szenen-Validierung (`Connectivity == Online && SchedulingMode == Enabled`, Capability-Match, **gemeinsames Slot-Budget `occupiedSlots < MaxConcurrentTasks`**, inkl. `EnsureScenePackageAsync`). Liefert `ValidationAttemptId`, `LeaseToken`, `SceneRevision`, `ScenePackageSha256`. | `200`, `204`, `403`, `426` |
| `POST` | `/api/nodes/{nodeId}/validations/{validationAttemptId}/heartbeat` | Gleitende Lease-Verlängerung für laufende Remote-Validierung (`UtcNow + LeaseDuration`), liefert `shouldCancel`. Aktualisiert `RenderNode.LastHeartbeatAtUtc`. | `200`, `409` |
| `POST` | `/api/nodes/validations/{validationAttemptId}/complete` | Fenced Abschluss der Remote-Validierung (`LeaseToken`, `ScenePackageSha256`, `DetectedBlenderVersion`, `ResolvedBackend`, `SceneWidth`, `SceneHeight`, `MissingAssets`, `EffectiveSettingsJson`). **Idempotent** bei wiederholtem Abschluss mit identischem `(NodeId, ValidationAttemptId, LeaseToken)` und übereinstimmendem Ergebnis (`200 OK`), sonst `409 Conflict`. | `200`, `409` |

---

## 10. Controller-Neustart, Watchdog, Konsistenz & Szenen-Cache

### 10.1 Controller-Neustart (`ControllerBootstrapHostedService` / Startup-Recovery)

Anders als im Single-Node-MVP dürfen laufende Remote-Attempts bei einem regulären Neustart des Controllers **nicht pauschal abgebrochen** werden. Die Startup-Recovery unterscheidet explizit:

| Zustand beim Controller-Neustart | Verbindliches Verhalten |
| :--- | :--- |
| **Lokaler Render-/Validation-Attempt (`NodeId == null`)** | Als `Interrupted` markieren (lokaler Blender-Prozess endete mit dem Controller) und fehlende Frames/Validierung neu einreihen. |
| **Remote-Attempt (`NodeId != null`) mit gültigem Lease (`LeaseExpiresAtUtc > UtcNow`) und aktivem Job** | **Unverändert im Status `Running` belassen.** Der Node rendert weiter und setzt seine Heartbeats fort, sobald der Controller wieder erreichbar ist. |
| **Remote-Attempt (`NodeId != null`) mit abgelaufenem Lease (`LeaseExpiresAtUtc <= UtcNow`)** | Nach derselben verbindlichen Entscheidungsreihenfolge wie im `LeaseExpirationWorker` (Abschnitt 10.2) auswerten: bei vollständig vorhandenen gültigen Frames als `Completed` abschließen, sonst fehlende Frames bzw. Validierung neu einreihen. |
| **Job im Status `Cancelling`** | Lokale Attempts und abgelaufene Remote-Attempts sofort als `Cancelled` abschließen; noch laufende Remote-Attempts mit gültigem Lease erhalten beim nächsten Heartbeat `shouldCancel = true` (oder werden nach Lease-Ablauf als `Cancelled` finalisiert). Abgebrochene Jobs werden **niemals** neu vergeben. |
| **Ausstehende Validierung ohne aktiven Attempt (`Job.Status == Validating`, `ActiveValidationAttemptId == null`)** | Da die bisherige `JobValidationQueue` nur ein flüchtiger In-Memory-`Channel<Guid>` ist, sucht die Startup-Recovery alle Jobs im Status `Validating` ohne aktiven gültigen Attempt und stellt sie persistent wieder zur lokalen oder Remote-Validierung bereit (kein hängengebliebener `Validating`-Job nach Neustart). |
| **Ungeprüfte Bestandsartefakte (`IntegrityStatus == Unverified`)** | Weiterhin global über alle Job-Status hinweg beim Start gegen SHA-256 und Bildintegrität validieren. |
| **Verwaiste Upload-Verzeichnisse (`staging/attempts/`, unreferenzierte `{uploadId}`-Ordner)** | Vor der Freigabe der HTTP-Endpunkte bereinigen, solange keine aktiven Uploads laufen. |

### 10.2 `LeaseExpirationWorker` (Controller, alle 15 Sekunden)
- **Abgelaufene `RenderAttempt`-Zeilen (`Status == Running && LeaseExpiresAtUtc <= UtcNow`):**
  - Löst `Task.ActiveAttemptId` auf `null` und prüft alle erwarteten Frames des Tasks gegen `JobArtifacts` mit `IntegrityStatus == Valid` in verbindlicher Reihenfolge (**Prüfen vor Erhöhen**, sodass `MaxLeaseRecoveriesPerTask = N` exakt `N` Wiederherstellungen erlaubt — bei `1` genau `1`, bei `3` genau `3`):

    | Priorität | Bedingung | Attempt-Status | Task-Status & Aktion |
    | :---: | :--- | :--- | :--- |
    | 1 | Benutzerabbruch angefordert (`Job.Status` ist `Cancelling` oder `Cancelled`) | `Cancelled` | **`Cancelled`** (Job ggf. finalisieren) |
    | 2 | **Alle erwarteten Frames des Tasks sind nachweislich `Valid`** *(z. B. Node-Absturz direkt vor `complete`)* | `Interrupted` *(Nachvollziehbarkeit)* | **`Completed`** (kein Verbrauch von `LeaseRecoveryCount`; Jobstatus neu berechnen) |
    | 3 | Frames fehlen und `task.LeaseRecoveryCount < MaxLeaseRecoveriesPerTask` | `Interrupted` | `task.LeaseRecoveryCount++`, **`Queued`** (nur fehlende Frames rendern) |
    | 4 | Frames fehlen und `task.LeaseRecoveryCount >= MaxLeaseRecoveriesPerTask` | `Interrupted` | **`Failed`** (`"Maximale Anzahl an Lease-Wiederherstellungen überschritten"`); Jobstatus über `EvaluateStatusFromTasks` neu berechnen |

  - **Manueller Task-Retry (`JobService.RetryTaskAsync`):** Setzt ausdrücklich sowohl `task.RetryCount = 0` als auch **`task.LeaseRecoveryCount = 0`** zurück, damit ein manuell neu gestarteter Task wieder das volle Lease-Budget erhält.

- **Abgelaufene `RenderValidationAttempt`-Zeilen (`Status == Running && LeaseExpiresAtUtc <= UtcNow`):**
  - Löst `Job.ActiveValidationAttemptId` auf `null` und markiert den Attempt als `Interrupted` (bei Abbruch als `Cancelled`, Job → `Cancelled`).
  - Verwendet **exakt dieselbe Prüfen-vor-Erhöhen-Logik** wie beim Render-Task (`MaxLeaseRecoveriesPerValidation = N` erlaubt exakt `N` Wiederherstellungen):
    - Solange `job.ValidationLeaseRecoveryCount < MaxLeaseRecoveriesPerValidation` (Standard: `3`): `job.ValidationLeaseRecoveryCount++`, `job.ValidationQueuedAtUtc = utcNow`, Job bleibt im Status `Validating` und wird erneut zur Validierung freigegeben.
    - **Bei Ausschöpfung (`job.ValidationLeaseRecoveryCount >= MaxLeaseRecoveriesPerValidation`):** Da zu diesem Zeitpunkt noch keine `RenderTask`-Zeilen existieren (Task-Retry wäre nicht anwendbar), wechselt der Job analog zu bisherigen Validierungsfehlern mit aussagekräftiger `ErrorMessage` **zurück in `RenderJobStatus.Draft`** (`ValidationQueuedAtUtc = null`). Der Benutzer kann den Auftrag dadurch jederzeit erneut über `POST /api/jobs/{id}/enqueue` validieren lassen (wobei `ValidationLeaseRecoveryCount` auf `0` zurückgesetzt wird).

- **Wartezeitlimit & Abbruch während `Validating` ohne aktiven Attempt:**
  - Befindet sich ein Job im Status `Validating` mit `ActiveValidationAttemptId == null` (z. B. der letzte passende Node ging direkt vor dem Validation-Claim offline) und überschreitet `ValidationQueuedAtUtc + MaxValidationQueueWaitSeconds <= UtcNow` (Standard: `300 s`), wechselt der Watchdog den Job mit klarer Diagnose (`"Kein passender Render-Node innerhalb des Validierungs-Wartezeitlimits verfügbar"`) **zurück in `RenderJobStatus.Draft`**, sodass er jederzeit erneut eingereiht oder geändert werden kann.
  - Ein Benutzerabbruch (`POST /api/jobs/{id}/cancel`) ist ausdrücklich auch im Status `Validating` zulässig: ohne aktiven Attempt erfolgt sofortiger Übergang nach `Cancelled`; bei aktivem Validation-Attempt Übergang nach `Cancelling` mit `shouldCancel = true` im Validation-Heartbeat (bzw. Abbruch des lokalen Tokens).
- **Offline-Erkennung:** Setzt `RenderNode.Connectivity = Offline`, sobald `LastHeartbeatAtUtc < UtcNow - NodeOfflineThresholdSeconds` (Standard `45 s`), ohne `SchedulingMode` anzutasten.

### 10.3 Konsistenzregeln für Blender-Version und Cycles-Backend

Die Konsistenzgarantien aus [CONCEPT.md](CONCEPT.md) bleiben standardmäßig unverändert erhalten:

| Einstellung | Standard (v1-kompatibel) | Explizite Lockerung (pro Job wählbar) |
| :--- | :--- | :--- |
| **Blender-Version** | **`Exact`** (exakte Version aus der Validierung, z. B. `5.3.1`) | `AllowPatchDifference` (`5.3.x`, identische Major.Minor-Version) |
| **Cycles-Backend** | **`StrictSameBackend`** (alle Tasks nutzen das validierte Backend, z. B. `OPTIX` oder `CPU`) | `AllowPerNodeBackend` (bei `ComputeDevice = Auto` wählt jeder Node sein bestes lokales Backend) |

*Hinweis:* Auch bei `Exact` + `StrictSameBackend` können verschiedene GPU-Generationen oder Treiberversionen minimale Floating-Point- oder Denoiser-Abweichungen erzeugen; die Voreinstellung stellt jedoch sicher, dass ohne ausdrückliche Freigabe keine unterschiedlichen Backends oder Blender-Versionen gemischt werden.

### 10.4 Lokaler Szenen-Cache auf jedem Node
- **Content-Addressed Storage (kanonische Ablage):**
  - **Einzelne `.blend`-Dateien (`SingleBlend`):** Werden im Cache unabhängig vom ursprünglichen Dateinamen unter dem kanonischen Pfad `<NodeCacheDir>/<ScenePackageSha256>/scene.blend` abgelegt. Beim Vorbereiten des Attempt-Arbeitsverzeichnisses stellt der Node die Datei unter ihrem ursprünglichen `SceneEntryRelativePath` bereit (`<AttemptWorkDir>/input/{originalSafeFileName}.blend` per Hardlink mit Fallback auf Kopie). Dadurch funktionieren zwei Jobs mit identischem Inhalt aber unterschiedlichen Dateinamen (z. B. `produkt.blend` und `variante.blend`) problemlos mit demselben Cache-Eintrag.
  - **`.zip`-Archive (`ZipArchive`):** Werden verifiziert über `SafeZipExtractor` nach `<NodeCacheDir>/<ScenePackageSha256>/extracted/` entpackt; der Node löst `SceneEntryRelativePath` relativ zu diesem Verzeichnis auf (identische ZIP-Bytes enthalten stets identische interne Pfade).
- **Download-Deduplizierung auf dem Node:** Bei `MaxConcurrentTasks > 1` nutzt der Node eine pro-Hash-Sperre, damit zwei Slots nicht parallel dasselbe Paket herunterladen.
- **Read-Only + Attempt-Temp:** Das Cache-Verzeichnis wird nur gelesen; jeder Attempt erhält ein eigenes temporäres Arbeitsverzeichnis für Input-Link, Output, Preview und Logs, das nach dem Abschluss sofort gelöscht wird.
- **LRU-Bereinigung:** Überschreitet der Cache `MaxCacheSizeGb` (z. B. 25 GB) oder fällt freier Speicher unter `MinFreeDiskSpaceGb`, werden die am längsten ungenutzten, aktuell nicht referenzierten Pakete entfernt.

---

## 11. Sicherheit, Dashboard und Betrieb

### Sicherheit
1. **Dreigeteilte Authentifizierung:** Dashboard-Cookie (`DashboardCookie`), Client-API-Key (`X-Api-Key`, `ApiKeyOnly`), Node-Token (`X-Node-Token`, Präfix `rsn_...`, `NodeOnly`, gebunden an genau eine `NodeId`). Sofortiger Widerruf ohne Neustart.
2. **HTTPS & Zertifikat-Pinning:** Im Produktivbetrieb ist `Security:RequireHttps = true` standardmäßig aktiv und für alle `/api/nodes/**`-Endpunkte verbindlich (unverschlüsselte Anfragen erhalten `426 Upgrade Required`; nur für lokale Entwicklung/Tests per `Security:RequireHttps = false` deaktivierbar). Der `NodeAgent` unterstützt reguläre CA-Zertifikate sowie optionales SHA-256-Zertifikat-Pinning (`TrustedCertificateThumbprint`) für einfache LAN-Setups.
3. **Prozess-Isolation auf dem Node:** Windows-Nodes nutzen `ManagedBlenderProcess` (dediziertes eingeschränktes Konto, Restricted Token, zwingendes Windows Job Object, `--disable-autoexec`); Linux-Nodes nutzen einen unprivilegierten Systembenutzer mit `systemd`-Hardening und Prozessgruppen-Terminierung (`killpg`).

### Dashboard (`/nodes`) & Client-API
- **Neue Seite `/nodes`:** Live-Ansicht (`Connectivity` und `SchedulingMode` getrennt sichtbar!), Blender-Profile, GPUs/Backends, Slots, laufender Job/Frame, Aktionen (**Drain**, **Resume**, **Disable**, **Token rotieren**, **Neuen Node anbinden**).
- **Job-/Task-Ansicht:** Zeigt pro Attempt den ausführenden Node (`NodeNameSnapshot`) und das verwendete Backend.
- **Client-API:** Neuer Endpunkt `GET /api/system/nodes` (mit `X-Api-Key`) sowie Node-Zusammenfassung in `GET /api/system/status`.

---

## 12. Umsetzungsplan und verbindliche Abnahmekriterien

| Phase | Umfang | Kern-Liefergegenstände |
| :--- | :--- | :--- |
| **Phase 1: Entkopplung, Datenmodell & Fenced Storage** | `RenderServer.Execution` extrahieren; Controller-Dienste von `InProcessRenderWorker` trennen (`ControllerBootstrapHostedService`, `IBlenderProfileCatalog`, `/health/ready`); `RenderNode`, `RenderValidationAttempt` & Lease-Felder migrieren (inkl. erzwungenem WAL-Backup); unveränderliches Szenen-Distributionspaket (`EnsureScenePackageAsync` für alle Job-Status); **Fenced Immutable Artifact Paths pro Upload** (`output/attempts/{attemptId}/{uploadId}/`); `LeaseExpirationWorker` (inkl. Endzustand bei erschöpftem Lease-Budget); Controller-Neustart-Recovery (inkl. ausstehender `Validating`-Jobs). | Bestehende 47 Tests bleiben grün; Migration + Backup + Fenced Storage + Controller-Only-Bootstrap sind vollständig getestet. |
| **Phase 2: Node-API, Fenced Validation & Auth** | `NodeOnly`-Authentifizierung (`X-Node-Token`, Live-Widerruf); alle `/api/nodes/**`-Endpunkte (Register, Heartbeat, Claim, Scene-Pull, Fenced Frame-Push, Complete, Fenced Validation-Claim/Heartbeat/Complete); strikte Konsistenz-Policies (`Exact` + `StrictSameBackend` als Standard). | Vollständiger Jobablauf auf einem **Controller ohne lokales Blender** gegen simulierte HTTP-Nodes; alle Fencing-, Idempotenz- und Lease-Grenzwerte sind automatisiert abgesichert. |
| **Phase 3: `RenderServer.NodeAgent`** | Eigenständiger Worker-Host (Windows Service & Linux `systemd`), sofortige Heartbeat-Schleife ab Claim, Client-Side Lease Guard (Selbstabschaltung bei Verbindungsverlust), lokaler SHA-256-Szenen-Cache mit LRU-Cleanup, Upload-Retry, sauberes Shutdown-Handling (`WasHostShutdown = true`). | E2E-Integrationstests mit **2 parallelen `NodeAgent`-Instanzen** gegen 1 Controller (inkl. echter Blender-Testszene). |
| **Phase 4: Dashboard, HTTPS & Rollout** | Neue `/nodes`-Seite (getrennte Anzeige von `Connectivity` & `SchedulingMode`, Drain/Disable, Onboarding), Node-Anzeige in Job-/Task-Details, `GET /api/system/nodes`, LAN-HTTPS-Einrichtung & Service-Installationsskripte. | Praxistest über das LAN mit 2 physischen Rechnern (inkl. GPU-Rendering, Drain-Modus und Windows-Dienst). |

### Verbindliche Abnahmetest-Matrix (automatisierte Integrationstests)

Folgende Szenarien müssen als dauerhafte Regressionstests grün laufen, bevor der Multi-Node-Betrieb freigegeben wird:

| Nr. | Testfall | Phase | Erwartetes Ergebnis |
| :---: | :--- | :---: | :--- |
| 1 | **Lease läuft während eines Frame-Uploads ab** | 1 / 2 | Alter Attempt erhält `409 Conflict`; weder DB noch Dateisystem übernehmen das alte Bild; neuer Attempt veröffentlicht sein eigenes Bild ungestört. |
| 2 | **Zwei Nodes liefern unterschiedliche Bilder für denselben Frame** | 1 / 2 | Ausschließlich das Bild des autorisierten Attempts (`AttemptId` + `LeaseToken`) wird veröffentlicht und registriert; kein Überschreiben auf Dateisystemebene möglich. |
| 3 | **Upload oder Complete erfolgreich, HTTP-Antwort geht verloren (Retry)** | 2 | Wiederholter Frame-Upload desselben Attempts (eigene `uploadId`) mit identischem `SHA-256` kollidiert nicht bei `File.Move`, liefert dieselbe `ArtifactId` (`200 OK`) und bereinigt die doppelte Datei; abweichender `SHA-256` liefert `409 Conflict`. Wiederholtes `complete` mit identischem Endstatus liefert ebenfalls `200 OK`. |
| 4 | **Node fällt nach 1 Stunde Rendering aus (Lease-Mathematik)** | 1 / 2 | `LeaseExpiresAtUtc` wächst nicht kumulativ; die **Freigabe zur Neuvergabe** durch den Watchdog erfolgt bei Standardkonfiguration (`60 s` Lease + `15 s` Watchdog) innerhalb von **maximal 75 Sekunden** nach dem letzten Heartbeat (tatsächliche Übernahme danach abhängig von freien Nodes und deren Claim-Intervall). |
| 5 | **Szenendownload dauert 5 Minuten (simuliert)** | 2 / 3 | Sofort nach dem Claim laufende Heartbeats halten den Lease durchgehend gültig; `RenderNode.LastHeartbeatAtUtc` bleibt aktuell. |
| 6 | **Controller startet während laufendem Remote-Rendering oder Validating neu** | 1 / 2 | Lokale Attempts werden `Interrupted`; Remote-Attempts mit gültigem Lease bleiben `Running` und liefern ihre Frames nach Neustart normal ab; abgelaufene Remote-Attempts werden neu vergeben; hängende `Validating`-Jobs ohne aktiven Attempt werden wieder aufgenommen. |
| 7 | **Benutzerabbruch während eines Netzwerkausfalls** | 2 / 3 | Job bleibt `Cancelling`/`Cancelled`; abgelaufene Remote-Attempts werden als `Cancelled` finalisiert und der abgebrochene Job wird **niemals** neu vergeben. |
| 8 | **Zwei parallele Claims bei einem verfügbaren Task oder 1-Slot-Node** | 1 / 2 | Atomare SQLite-Transaktion vergibt den Task exakt einmal (`204 No Content` für den zweiten); paralleler Render-Claim + Validation-Claim auf einem 1-Slot-Node belegt maximal 1 Slot (`occupiedSlots < MaxConcurrentTasks`). |
| 9 | **Controller vollständig ohne Blender-Installation** | 1 / 2 | Controller startet mit `/health/ready = 200`, akzeptiert Joberstellung über Remote-Profile, delegiert Validierung (mit `ValidationAttemptId` + `LeaseToken`) und führt den gesamten Job über Remote-Nodes bis zum ZIP-Download aus. |
| 10 | **Node startet im Drain- oder Disabled-Modus neu** | 1 / 2 | Re-Registrierung setzt `Connectivity = Online`, behält `SchedulingMode = Draining` bzw. `Disabled` bei; es werden keine neuen Tasks vergeben. |
| 11 | **Automatisches WAL-Backup vor der Multi-Node-Migration & `EnsureScenePackageAsync`** | 1 | Vor dem Ausführen neuer EF-Core-Migrationen wird eine `PRAGMA integrity_check`-geprüfte Sicherung inkl. uncheckpointeter WAL-Daten angelegt; bestehende v1-Jobs (`Draft`, `Validating`, `Queued`, `Running`, `Failed`, Einzel-`.blend` mit Originalnamen und entpacktes `.zip`) werden konsistent paketiert. |
| 12 | **Zwei parallele `NodeAgent`-Instanzen + harter Node-Absturz + Szenen-Cache** | 3 | 10 Frames werden verteilt gerendert; jeder Node lädt das unveränderliche Paket genau einmal (SHA-256-Cache); harter Abbruch von Node 1 mitten im Chunk führt zur lückenlosen Übernahme der Rest-Frames durch Node 2; Node 1 beendet Blender bei anhaltendem Netzverlust (inkl. verzögerter Antworten, gemessen ab Sendezeitpunkt) selbstständig vor Lease-Ablauf. |
| 13 | **Validierungs-Lease-Budget ausgeschöpft** | 1 / 2 | Nach `ValidationLeaseRecoveryCount >= MaxLeaseRecoveriesPerValidation` wechselt der Job mit klarer Fehlermeldung zurück auf `Draft` (nicht in ein nicht-wiederholbares `Failed`) und lässt sich regulär über `POST /api/jobs/{id}/enqueue` erneut validieren. |
| 14 | **Speicherbereinigung während aktiver Frame-Veröffentlichung** | 1 / 2 | Ein zwischen `File.Move` und DB-Commit laufender Upload ist im `ActiveUploadRegistry` geschützt; ein gleichzeitig laufender `StorageCleanupWorker` löscht die Datei nicht, und der anschließende DB-Commit verweist auf eine vorhandene, gültige Datei. |
| 15 | **Node-Absturz nach letztem Frame vor `complete` (auch bei ausgeschöpftem Budget)** | 1 / 2 | Sind alle erwarteten Frames des Tasks bereits `Valid` in SQLite registriert, markiert der Watchdog den Attempt als `Interrupted` und schließt den Task als `Completed` ab (kein unnötiges `Failed` oder Re-Rendering). |
| 16 | **Identische `.blend`-Inhalte mit unterschiedlichen Dateinamen im Node-Cache** | 3 | Job A (`produkt.blend`) und Job B (`variante.blend`) mit identischem SHA-256 teilen denselben kanonischen Cache-Eintrag (`cache/<sha256>/scene.blend`) und rendern beide fehlerfrei mit ihrem jeweils erwarteten Dateinamen im Arbeitsverzeichnis. |
| 17 | **Kein verfügbarer Node vor Validation-Claim (Wartezeitlimit & Abbruch in `Validating`)** | 1 / 2 | Geht der letzte passende Node vor dem Validation-Claim offline, wechselt der Job nach `MaxValidationQueueWaitSeconds` mit Diagnose zurück in `Draft`; alternativ beendet ein Benutzerabbruch im Status `Validating` den Job sauber als `Cancelled`. |
| 18 | **Verbindungsabbruch nach erfolgreichem DB-Commit beim Frame-Upload** | 1 / 2 | Bricht das Schreiben der HTTP-Antwort nach erfolgreichem DB-Commit ab, löscht der Fehlerhandler die registrierte Datei nicht; bei unklarem Commit-Status prüft er vor dem Löschen nochmals SQLite. Das Artefakt bleibt vollständig erhalten und ein Retry liefert idempotent dieselbe `ArtifactId`. |
| 19 | **Lease-Budget mit Maximum `1` und `3` sowie manueller Task-Retry** | 1 / 2 | Identische Anzahl zulässiger Wiederherstellungen für Rendering und Validierung (`Max = 1` → exakt `1` Recovery; `Max = 3` → exakt `3` Recoveries); ein manueller Task-Retry setzt sowohl `RetryCount` als auch `LeaseRecoveryCount` auf `0` zurück. |
