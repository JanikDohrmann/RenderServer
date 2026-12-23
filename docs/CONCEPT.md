# Konzept für den Blender RenderServer mit .NET 10

## 1. Ziele und Grenzen des MVP

Der Server verwaltet Render-Aufträge im LAN. Ein Auftrag (Job) umfasst eine Szene und die gewünschten Frames. Der Server fasst Frames zu Arbeitspaketen (Tasks) zusammen. Jeder Ausführungsversuch eines Tasks startet einen eigenen Blender-Prozess.

| Bereich | Entscheidung |
| :--- | :--- |
| Betrieb | Ein Windows-Rechner, Konsole oder Windows-Dienst. Ein integrierter Worker führt standardmäßig einen Task gleichzeitig aus. |
| Zugriff | Blazor Web App (Interactive Server) und REST-API über HTTPS. Das Dashboard verwendet ein Anmelde-Cookie, Netzwerk-Clients einen eigenen API-Key. |
| Eingaben | Einzelne `.blend`-Datei mit gepackten Ressourcen oder `.zip` mit Hauptszene, Texturen und verknüpften Bibliotheken. |
| Rendering | Cycles mit CPU oder GPU. Nur `Auto` erlaubt den Wechsel auf die CPU. Profile für Blender 4.x und 5.x werden je Installation geprüft. |
| Ergebnisse | Einzelbilder und Sequenzen als `PNG` oder `OPEN_EXR`, PNG-Vorschauen für beide Formate, Einzel- und ZIP-Download. |
| Bedienung | Queue mit Prioritäten, Live-Fortschritt, Logs, Abbruch, erneute Ausführung fehlgeschlagener Tasks und automatische Bereinigung. |

**Vertrauensgrenze.** Der MVP ist für ein Team mit gemeinsamem Zugriff auf alle Jobs und Szenen aus vertrauenswürdigen Quellen ausgelegt. Ein API-Key identifiziert einen Client. Er trennt keine Mandanten. Fremde, nicht vertrauenswürdige Szenen erfordern eine stärkere Isolation, etwa eine eigene virtuelle Maschine pro Auftrag.

---

## 2. Solution- & Projektstruktur (`.slnx`)

Die Solution verwendet `.slnx` und `net10.0`. `Directory.Build.props` bündelt Build-, Nullable- und Analyzer-Einstellungen. `Directory.Packages.props` verwaltet die Paketversionen zentral.

```text
RenderServer/
├── RenderServer.slnx
├── Directory.Build.props
├── Directory.Packages.props
├── docs/
│   └── CONCEPT.md
├── src/
│   ├── RenderServer.Contracts/        # DTOs, Request/Response-Modelle, Enums, SSE-Event-Typen
│   ├── RenderServer.Domain/           # RenderJob, RenderTask, RenderAttempt, JobArtifact, JobEvent, Statusregeln
│   ├── RenderServer.Application/      # Use Cases (Job-, Queue-, Artefakt- & Blender-Profile-Services)
│   ├── RenderServer.Infrastructure/   # EF Core 10 (SQLite), Streaming-FileStorage, Cycles/Blender-Runner, Worker
│   └── RenderServer.Web/              # ASP.NET Core 10 Host: Minimal API + Blazor Web-Dashboard + Windows Service
└── tests/
    ├── RenderServer.UnitTests/        # Domain-Logik, Cycles-Override-Skript, Stdout-Parser, Zip-Slip-Schutz
    └── RenderServer.IntegrationTests/ # API-, Auth- & Pipeline-Tests mit Mock-Runner und echter Blender-Testszene
```

### `RenderServer.slnx`

```xml
<Solution>
  <Folder Name="/src/">
    <Project Path="src/RenderServer.Contracts/RenderServer.Contracts.csproj" />
    <Project Path="src/RenderServer.Domain/RenderServer.Domain.csproj" />
    <Project Path="src/RenderServer.Application/RenderServer.Application.csproj" />
    <Project Path="src/RenderServer.Infrastructure/RenderServer.Infrastructure.csproj" />
    <Project Path="src/RenderServer.Web/RenderServer.Web.csproj" />
  </Folder>
  <Folder Name="/tests/">
    <Project Path="tests/RenderServer.UnitTests/RenderServer.UnitTests.csproj" />
    <Project Path="tests/RenderServer.IntegrationTests/RenderServer.IntegrationTests.csproj" />
  </Folder>
</Solution>
```

### Zuständigkeiten und Erweiterung auf mehrere Rechner

`Domain` enthält die Statusregeln. `Application` definiert die Anwendungsfälle und Schnittstellen. `Infrastructure` implementiert sie für SQLite, das lokale Dateisystem und Blender. `Web` registriert die Implementierungen und startet den Worker als `BackgroundService`. Dashboard und REST-API rufen dieselben Anwendungsfälle auf.

| Schnittstelle in `Application` | Verantwortung im MVP |
| :--- | :--- |
| `IRenderTaskQueue` | Tasks atomar reservieren, Abbruch und Wiederholungen koordinieren, Ergebnisse nur für den aktiven Versuch annehmen. |
| `IRenderExecutor` | Einen Task mit festgelegten Einstellungen ausführen, Abbruch und Zeitlimits anwenden, Ergebnis melden. |
| `IJobStorage` | Uploads und Arbeitsverzeichnisse verwalten, geprüfte Frames veröffentlichen, Downloads und Bereinigung koordinieren. |
| `IBlenderProfileResolver` | Profil, ausführbare Datei, Version und verfügbare Cycles-Geräte ermitteln. |
| `IRenderProgressReporter` | Fortschritt und Logs mit Job-, Task- und Versuchs-ID an die Anwendung melden. |

Für mehrere Render-Rechner braucht es zusätzlich einen Worker-Host, authentifizierte Registrierung, regelmäßige Lebenszeichen (Heartbeats) und zeitlich begrenzte Reservierungen (Leases). Der Server ordnet Tasks nach Blender-Version und Hardware zu. Die Worker laden Szenen und Assets über eine Schnittstelle, vergleichen die Prüfsummen und übertragen die Ergebnisse zurück. Nach Ablauf einer Reservierung darf der Server neu vergeben und muss verspätete Ergebnisse des alten Versuchs ablehnen. SQLite und lokale Verzeichnisse bleiben beim Server. Die Worker benötigen weder direkten Datenbankzugriff noch Zugriff auf das Dateisystem des Servers.

---

## 3. Systemarchitektur

```mermaid
flowchart LR
    subgraph Clients["Zugriff über das Netzwerk (LAN)"]
        Browser["Browser (Blazor Web-Dashboard)"]
        NetClient["Netzwerk-Clients / Skripte (REST + SSE)"]
    end

    subgraph Host["RenderServer.Web (.NET 10 / Windows Service)"]
        Auth["Auth-Layer (Cookie-Login & X-Api-Key)"]
        Blazor["Blazor Interactive Server und Datei-Endpunkte"]
        API["Minimal API + OpenAPI + SSE"]
        App["Application Services & Event-Bus"]
        Worker["In-Process RenderWorker (BackgroundService)"]
        DB[("SQLite (EF Core 10)")]
        Store[("Lokaler Job-Storage (Scenes / Output / Logs)")]
    end

    subgraph BlenderHost["Lokale Blender-Installationen"]
        B1["Blender 4.x (Cycles GPU/CPU)"]
        B2["Blender 5.3 / Custom (Cycles GPU/CPU)"]
    end

    Browser -->|"HTTPS + Cookie"| Auth --> Blazor
    NetClient -->|"HTTPS + X-Api-Key"| Auth --> API
    Blazor --> App
    API --> App
    App --> DB
    App --> Store
    Worker <-->|"Reservierung, Fortschritt, Ereignisse"| App
    Worker -->|"liest Szene, prüft PNG/EXR"| Store
    Worker -->|"CLI, Override-Skript, Log-Parser"| B1
    Worker -->|"CLI, Override-Skript, Log-Parser"| B2
```

---

## 4. Lebenszyklus eines Render-Auftrags

```mermaid
sequenceDiagram
    actor User as Browser oder REST-Client
    participant App as Web und Application
    participant Store as Job-Storage
    participant DB as SQLite
    participant Worker as RenderWorker
    participant Blender as Blender CLI

    User->>App: Job anlegen
    App->>DB: Draft speichern
    User->>App: Szene hochladen
    App->>DB: Draft auf Uploading setzen
    App->>Store: Stream begrenzt schreiben und ggf. entpacken
    App->>DB: Fertigen Upload verknüpfen, zurück auf Draft
    App-->>User: Liste möglicher Hauptszenen
    User->>App: Hauptszene wählen und Job einreihen
    App->>DB: Draft auf Validating setzen
    App-->>User: 202 Accepted (Prüflauf im Hintergrund)
    App->>Store: Szene, Assets und Speicherplatz prüfen
    App->>DB: Einstellungen und Tasks speichern, Job auf Queued setzen
    loop Solange Tasks verfügbar sind
        Worker->>App: Nächsten Task reservieren
        App->>DB: Task atomar auf Running setzen, Versuch anlegen
        Worker->>Blender: Ausstehende Frames rendern
        loop Je Frame
            Blender-->>Worker: Fortschritt und Speicherhinweis
            Worker->>App: Fortschritt und Logzeilen melden
            App-->>User: Dashboard oder SSE aktualisieren
            Worker->>Store: Frame prüfen und veröffentlichen
            Worker->>App: Geprüftes Artefakt melden
            App->>DB: Artefakt eindeutig registrieren
        end
        Blender-->>Worker: Prozessende
        Worker->>App: Exit-Code und Frame-Abgleich melden
        App->>DB: Task abschließen und Jobstatus bestimmen
    end
    App-->>User: Abschlussstatus und verfügbare Downloads
```

### 4.1 Status und konkurrierende Aktionen

| Jobstatus | Übergänge und Regeln |
| :--- | :--- |
| `Draft` | Upload oder Austausch der Szene erlaubt. Einreihen erfordert einen abgeschlossenen Upload. |
| `Uploading` | Pro Job ist nur ein Upload aktiv. Bei Erfolg ersetzt der neue Upload den bisherigen. Bei Fehler bleibt die vorherige Fassung erhalten. Beide Wege führen zurück zu `Draft`. |
| `Validating` | Läuft nach `202 Accepted` asynchron im Hintergrund mit eigenem Zeitlimit. Szene, Hauptdatei, Profil, Einstellungen, Frame-Liste und Quoten prüfen. Bei Fehler mit Diagnose zurück zu `Draft`. Bei Erfolg Einstellungen und Tasks zusammen mit `Queued` in einer Transaktion speichern. |
| `Queued` | Mindestens ein Task wartet, keiner läuft. Reservierung nach Priorität absteigend, dann Einreihungszeit und Task-Reihenfolge aufsteigend. |
| `Running` | Mindestens ein Task läuft. Nach jedem Task den Jobstatus aus allen Tasks neu bestimmen. Andere Tasks dürfen nach einem einzelnen Fehler weiterlaufen. |
| `Cancelling` | Abbruchwunsch vor dem Prozessstopp speichern. Keine neuen Reservierungen oder automatischen Wiederholungen zulassen. Wartende Tasks abbrechen und aktive Prozesse beenden. |
| `Cancelled` | Abbruch abgeschlossen. Bereits veröffentlichte Frames bleiben bis zur Löschung abrufbar. Im MVP endgültig (kein Retry; bei Bedarf als neuer Job einreichen). |
| `Failed` | Kein wartender oder laufender Task verbleibt und mindestens ein Task ist fehlgeschlagen. Manuelles Retry setzt alle oder ausgewählte fehlgeschlagene Tasks auf `Queued`. |
| `Completed` | Alle Tasks erfolgreich und für jeden angeforderten Frame liegt genau ein geprüftes Original vor. |

Tasks verwenden `Queued`, `Running`, `Completed`, `Failed` und `Cancelled`. Bei einem Abbruch aus `Queued` oder `Running` hat ein bereits gespeichertes `Cancelling` Vorrang vor späteren Erfolgsmeldungen. Ein wiederholter Abbruch ist wirkungslos. Upload und Validierung sperren konkurrierende Änderungen. Wiederholtes Einreihen darf keine neuen Tasks erzeugen.

### 4.2 Aufteilung und Fortschritt

`FrameStart` und `FrameEnd` sind inklusive. Im MVP gelten `0 ≤ FrameStart ≤ FrameEnd`, `FrameStep ≥ 1` und `ChunkSize ≥ 1` (Frame `0` ist erlaubt, da viele Blender-Szenen und Simulationen bei `0` beginnen). Die Anwendung prüft die Anzahl gegen ein konfiguriertes Maximum, bevor sie die Liste erzeugt. `ChunkSize` zählt angeforderte Frames.

Bei Start 1, Ende 10, Schrittweite 2 und Chunkgröße 3 entstehen die Tasks `[1, 3, 5]` und `[7, 9]`. Der Worker übergibt die jeweils noch fehlenden Nummern explizit an Blender. Bei Simulationen, die von vorherigen Frames abhängen, setzt der MVP vorberechnete und mitgelieferte Caches voraus.

Der Gesamtfortschritt zählt eindeutige veröffentlichte Frames und den geschätzten Anteil der aktuell gerenderten, noch unveröffentlichten Frames. Bezugsgröße ist die angeforderte Frame-Anzahl. Erst `Completed` zeigt 100 %. Die ETA basiert auf gemessenen Frame-Zeiten und bleibt bei unzureichenden Daten offen.

---

## 5. Netzwerk-API und Authentifizierung

### 5.1 Zugriff im LAN

- **Transport.** Dashboard, API und SSE verwenden HTTPS mit einem von den Clients akzeptierten Zertifikat. Nur die vorgesehenen LAN-Schnittstellen freigeben.
- **REST-API.** Alle Routen unter `/api/` prüfen `X-Api-Key`. Pro Client einen zufälligen, einzeln widerrufbaren Schlüssel ausgeben. Nur den Hash und die Kennung speichern. Hashes fester Länge mit `CryptographicOperations.FixedTimeEquals` vergleichen. Keine Schlüssel in URLs oder Logs schreiben.
- **Dashboard.** Das Passwort beim Einrichten als gesalzenen, versionierten PBKDF2-Hash über den ASP.NET-Core-Passworthasher hinterlegen. Ohne eingerichtete Zugangsdaten bleibt die Anmeldung gesperrt. Fehlversuche begrenzen, Anmelde-Cookie mit `Secure`, `HttpOnly` und `SameSite=Lax` schützen und zeitlich begrenzen. Zustandsändernde Cookie-Formulare verwenden Antiforgery-Schutz.
- **Geheimnisse.** Weder Setup-Passwort noch API-Keys im Klartext in `appsettings.json` ablegen. Verifikationsdaten und Data-Protection-Schlüssel außerhalb des Job-Speichers mit Zugriffsrechten für den Web-Dienst verwalten. Keine geheimen Umgebungsvariablen an Blender vererben.
- **Dateitransfer im Browser.** Eigene Cookie-geschützte HTTP-Endpunkte unter `/dashboard/jobs/` für Uploads, Vorschauen und Downloads verwenden. Uploads mit Antiforgery-Token schützen und direkt auf die Festplatte streamen. Der Browser benötigt keinen API-Key. Der Blazor-Circuit überträgt nur Steuerdaten und Ereignisse.

### 5.2 REST-Endpunkte

Alle Job-Routen mit dem Präfix `/api/jobs/{id}` beziehen sich auf einen Auftrag.

| Methode | Route | Funktion |
| :--- | :--- | :--- |
| `GET` | `/api/system/blender-profiles` | Profile mit tatsächlicher Version, Verfügbarkeit und erkannten Backends. |
| `POST` | `/api/jobs` | Auftrag mit Name, Priorität, Profil, Frame-Bereich und Render-Einstellungen als `Draft` anlegen. |
| `PUT` | `/api/jobs/{id}/scene` | `.blend` oder `.zip` streamen. Kandidaten für die Hauptszene zurückgeben. Optional `?entryBlend=subdir/main.blend` prüfen und vormerken. |
| `POST` | `/api/jobs/{id}/enqueue` | Optional `entryBlend` im JSON-Body auswählen, `Validating` starten und `202 Accepted` zurückgeben. Nach erfolgreichem Prüflauf werden die Tasks erzeugt (`Queued`). |
| `GET` | `/api/jobs` | Paginierte Liste mit Status-, Such- und Prioritätsfiltern. |
| `GET` | `/api/jobs/{id}` | Status, Tasks, effektive Einstellungen, Versuche, Fortschritt, ETA und Fehler. |
| `GET` | `/api/jobs/{id}/events` | SSE mit Sample-, Frame-, Status-, Artefakt- und Logereignissen. |
| `GET` | `/api/jobs/{id}/logs` | Blender-Logs nach Task und Versuch abrufen. |
| `POST` | `/api/jobs/{id}/cancel` | Wartenden oder laufenden Job abbrechen. |
| `POST` | `/api/jobs/{id}/retry` | Beim Status `Failed` alle fehlgeschlagenen Tasks oder die im Body angegebenen `taskIds` erneut einreihen. |
| `DELETE` | `/api/jobs/{id}` | Entwurf oder beendeten Job einschließlich Dateien löschen. |
| `GET` | `/api/jobs/{id}/artifacts` | Veröffentlichte Originale mit Frame-Nummer, Format, Größe, SHA-256 und Vorschau-Status auflisten. |
| `GET` | `/api/jobs/{id}/artifacts/{artifactId}` | Original herunterladen oder PNG im Browser anzeigen. |
| `GET` | `/api/jobs/{id}/artifacts/{artifactId}/preview` | Verkleinerte PNG-Vorschau eines PNG- oder EXR-Frames abrufen. |
| `GET` | `/api/jobs/{id}/artifacts/download` | Alle beim Start des Downloads veröffentlichten Originale als ZIP streamen. |
| `GET` | `/health/live`, `/health/ready` | Erreichbarkeit bzw. Betriebsbereitschaft prüfen. Öffentlich nur den Status ausgeben. Details zu Datenbank, Speicher und Profilen bleiben geschützt. |

Ungültige Zustandswechsel liefern `409`, zu große Uploads `413` und fachlich ungültige Szenen oder Einstellungen `422` mit `ProblemDetails`. Nach Verbindungsabbruch lesen Clients den aktuellen Jobstand erneut. Live-Ereignisse sind optional für die Anzeige. Maßgeblich für den Status bleibt die Datenbank.

---

## 6. Blazor Web-Dashboard

1. **Login.** Passwort-Anmeldung und Abmeldung für das Team.
2. **Queue.** Laufende Jobs mit Frame, Samples, ETA und Abbruchaktion. Wartende Jobs in tatsächlicher Ausführungsreihenfolge und getrennte Historie beendeter Jobs.
3. **Auftrag erstellen.** Drag-and-drop-Upload mit Fortschritt und Auswahl der Hauptszene bei mehreren Kandidaten. Name, Priorität, Blender-Profil, Einzelbild oder Animation, Schrittweite, Chunkgröße, Gerät, Samples, Auflösung, Denoising, Format und Farbtiefe konfigurieren.
4. **Jobdetails.** Statusverlauf aus den gespeicherten Zustandswechseln, Task-Versuche, tatsächliche Blender-Version, verwendetes Gerät und Gründe für einen CPU-Fallback anzeigen. Filterbare Live-Logs, Retry einzelner fehlgeschlagener Tasks, Galerie mit PNG-Vorschauen für beide Formate und Einzel- oder ZIP-Download anbieten. Teilergebnisse als solche kennzeichnen.
5. **System.** Pfad, Version und Testergebnis jedes Profils, erkannte Geräte, freier und reservierter Speicher sowie manuelle Bereinigung mit Anzeige der betroffenen Jobs.

---

## 7. Blender-Integration und Dateiverarbeitung

### 7.1 Profile und Betriebsgrenzen

Beispiel für `appsettings.json`. Pfade, Zeitlimits und Quoten sind an die Installation und die erwarteten Szenen anzupassen.

```json
{
  "Blender": {
    "DefaultProfile": "5.3",
    "Profiles": {
      "4.2-lts": {
        "DisplayName": "Blender 4.2 LTS",
        "ExecutablePath": "C:\\Program Files\\Blender Foundation\\Blender 4.2\\blender.exe"
      },
      "4.5": {
        "DisplayName": "Blender 4.5",
        "ExecutablePath": "C:\\Program Files\\Blender Foundation\\Blender 4.5\\blender.exe"
      },
      "5.3": {
        "DisplayName": "Blender 5.3",
        "ExecutablePath": "C:\\Program Files\\Blender Foundation\\Blender 5.3\\blender.exe"
      }
    },
    "ValidationTimeoutMinutes": 5,
    "TaskTimeoutMinutes": 120,
    "StallTimeoutMinutes": 30,
    "MaxConcurrentTasks": 1,
    "MaxRetries": 2,
    "MaxFramesPerJob": 10000
  },
  "Storage": {
    "MaxUploadBytes": 5368709120,
    "MaxExtractedBytes": 21474836480,
    "MaxArchiveEntries": 20000,
    "MaxJobBytes": 53687091200,
    "MinFreeBytes": 10737418240,
    "RetentionDays": 14
  }
}
```

Der Profilresolver prüft den konfigurierten Pfad, `blender --version` und die verfügbaren Cycles-Geräte unter dem tatsächlichen Ausführungskonto. Nur geprüfte Profile anbieten. Fehlende optionale Installationen blockieren die übrigen Profile nicht. Beim Einreihen die konkrete Version und die wirksamen Einstellungen speichern. Hat sich die Version beim Start eines Versuchs geändert, den Task mit Diagnose stoppen, um gemischte Sequenzen zu vermeiden.

### 7.2 Prozessstart und Isolation

- **Windows-Dienst (Produktion):** Der Dienst läuft unter einem dedizierten, eingeschränkten Dienstkonto mit minimalen Rechten. NTFS-ACLs schützen Datenbank, Zugangsdaten, andere Jobs und veröffentlichte Originale vor Schreibzugriffen und trennen das Arbeits- und Temp-Verzeichnis des Versuchs klar vom Rest des Speichers. Wo die Umgebung und GPU-Treiber es zulassen (inkl. Zugriff auf GPU-/Shader-Cache unter dem Zielkonto), kann Blender zusätzlich unter einem separaten eingeschränkten Ausführungskonto gestartet werden.
- **Konsolenbetrieb (Lokal/Entwicklung):** Läuft unter dem aktuellen Benutzerkonto ohne zusätzliche Elevation, nutzt jedoch dieselbe Verzeichnisisolation pro Versuch, ein Windows Job Object und bereinigte Umgebungsvariablen (keine geheimen Variablen an Blender vererben).

Der Runner startet die konfigurierte ausführbare Datei ohne Shell über `ProcessStartInfo.ArgumentList`. Optionen zum Laden der Szene stehen vor dem Dateinamen. Das serverseitige Override-Skript konfiguriert Ausgabepfad, Dateiendung, Zielformat und Farbtiefe konsistent an einer Stelle, damit nachgelagerte CLI-Flags wie `--render-format` keine Skript-Einstellungen (insbesondere `color_depth`) überschreiben. Der Render-Befehl `--render-frame` folgt nach `--python`; die validierten Einstellungen werden als schreibgeschützte JSON-Datei nach `--` übergeben. Beispiel für das erste Arbeitspaket aus Abschnitt 4.2:

```powershell
& $blenderExe --background --factory-startup --disable-autoexec `
    $scenePath `
    --python-exit-code 1 --python $overrideScript `
    --render-frame '1,3,5' `
    -- --config "$attemptDir\override_config.json"
```

`$scenePath` verweist auf die ausgewählte Hauptszene in ihrer ursprünglichen Ordnerstruktur. Der Runner verwendet ein festes, versioniertes Override-Skript aus der Installation und übergibt validierte Einstellungen als Daten. Das Skript kann durch einen Upload nicht ersetzt werden. Die automatische Ausführung eingebetteter Skripte bleibt abgeschaltet.

Zusätzliche Dateiausgaben aus dem Compositor haben eigene Pfade. Das Skript unterstützt sowohl die Blender-4.x-API (`scene.use_nodes` / `scene.node_tree`) als auch die Blender-5.x-API (`scene.compositing_node_group`), deaktiviert rekursiv alle File-Output-Nodes einschließlich solcher in Knotengruppen oder bricht bei nicht unterstützten Konstellationen vor dem Rendern mit einer Diagnose ab. Nur die geplanten Hauptbilder werden veröffentlicht.

### 7.3 Cycles und Gerätewahl

Dashboard, REST-Vertrag, Datenbank und Override-Skript verwenden dieselben Werte für `ComputeDevice`.

| Vorgabe | Verhalten |
| :--- | :--- |
| `Auto` | Erstes nutzbares Backend in der Reihenfolge `OPTIX`, `CUDA`, `HIP`, `ONEAPI` wählen. Ist keines verfügbar, mit protokolliertem Grund auf `CPU` wechseln. |
| `GPU` | Gleiche Suche, bei fehlender GPU mit Diagnose abbrechen. |
| `OPTIX`, `CUDA`, `HIP`, `ONEAPI` | Nur passende Geräte des angeforderten Backends zulassen. Bei Nichtverfügbarkeit den Auftrag ablehnen oder den Versuch fehlschlagen lassen. |
| `CPU` | Cycles explizit auf CPU setzen. |

Das Skript setzt `scene.render.engine = 'CYCLES'`, aktiviert für den GPU-Betrieb nur Geräte des gewählten Backends und prüft das Ergebnis. Das Backend beim Einreihen ermitteln und für den Job festhalten. Bei späteren Versuchen keine stillen Gerätewechsel zulassen. Laufzeitfehler wie unzureichender GPU-Speicher werden als Fehler gemeldet.

Samples, Denoising, Auflösung und Auflösungsskalierung werden nur bei Vorgabe überschrieben. Das Skript setzt Ausgabepfad (`frame_####`), `use_file_extension = True`, zuerst das Zielformat, dann die zulässige Farbtiefe (`PNG` mit 8 oder 16 Bit, `OPEN_EXR` mit 16 oder 32 Bit) und protokolliert die tatsächlich angewendeten Werte. Beim Einreihen (`Validating`) öffnet ein separater asynchroner Prüflauf die Szene mit denselben Schutzmaßnahmen und eigenem Zeitlimit (`ValidationTimeoutMinutes`). Er ermittelt die Szeneneinstellungen und prüft externe Ressourcen. Fehlen notwendige Texturen, Bibliotheken oder Caches, geht der Job mit einer Liste der fehlenden relativen Pfade zurück in den Entwurf (`Draft`).

### 7.4 Fortschritt, Zeitlimits und Abbruch

`stdout` und `stderr` parallel lesen, pro Versuch protokollieren und Live-Aktualisierungen begrenzen. Der Parser dient der Anzeige. Der Erfolg eines Tasks wird unabhängig vom Wortlaut der Logzeilen geprüft.

| Muster | Auswertung |
| :--- | :--- |
| `Fra:\s*(?<frame>\d+).*Sample\s+(?<cur>\d+)/(?<total>\d+)` | Frame und Sample-Stand, auch für `Fra: 1` mit Leerzeichen. Nur angeforderte Frames und positive Gesamtzahlen berücksichtigen. |
| `Saved:\s+'(?<path>.+)'` | Hinweis für die Prüfung des erwarteten Frame-Pfads. Keine beliebigen Pfade aus Logs öffnen. |
| `Time:\s+(?<time>[\d:.]+)` | Messwert für Frame-Dauer und ETA. |

Fehlen Sample-Zeilen, zeigt die UI den letzten gesicherten Frame-Stand. Bei Prozessende prüft der Worker alle vorgesehenen Dateien erneut. Ein Exit-Code von 0 allein reicht für den Abschluss nicht aus.

- **Gesamtlaufzeit.** `TaskTimeoutMinutes` begrenzt die Dauer eines Versuchs einschließlich Szenenaufbau.
- **Stillstand.** `StallTimeoutMinutes` überwacht verwertbare Fortschrittssignale, etwa Phasenwechsel, neue Samples oder fertige Frames. Wiederholte identische Logzeilen setzen den Timer nicht zurück. Für lange Initialisierung oder einzelne sehr teure Samples ist der Grenzwert anpassbar und mit `0` abschaltbar.
- **Prozessende.** Den Prozess vor Beginn der Renderarbeit einem Windows Job Object mit `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` zuordnen. Bei Abbruch oder Timeout den Prozessbaum beenden, auf das Ende warten und Logstreams leeren. Der Server hält das einzige Handle auf das Job Object, damit auch ein Host-Absturz die zugehörigen Prozesse beendet. Ein Nutzerabbruch löst kein Retry aus.

### 7.5 Upload, ZIP und Speicherplatz

1. **Upload vorbereiten.** In ein neues, serverseitig benanntes temporäres Verzeichnis streamen. HTTP-Limit und tatsächlich empfangene Bytes prüfen. Vorherigen Upload erst nach erfolgreicher Prüfung ersetzen. Abgebrochene Übertragungen aufräumen.
2. **Dateityp prüfen.** Bei `.blend` den Blender-Header prüfen. Bei Gzip oder Zstd den inneren Header unter einem Dekompressionslimit prüfen. Das Dateiformat allein belegt weder eine gültige Szene noch deren Vertrauenswürdigkeit.
3. **Pfade begrenzen.** Absolute Pfade, Laufwerks- und UNC-Pfade, `..`-Segmente, alternative Datenströme, reservierte Windows-Namen, Links und Reparse Points ablehnen. Zielpfad und Entpackwurzel mit `Path.GetFullPath` normalisieren. Die normalisierte Wurzel um einen abschließenden Verzeichnistrenner ergänzen. Einen Eintrag unter Windows nur akzeptieren, wenn `targetPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)` gilt. Doppelte Zielnamen und Kollisionen durch Groß-/Kleinschreibung ablehnen. Einträge ausschließlich als neue reguläre Dateien oder Verzeichnisse anlegen.
4. **Archiv begrenzen.** Eintragszahl und tatsächlich geschriebene entpackte Bytes während des Kopierens zählen. Bei Überschreitung abbrechen und temporäre Daten verwerfen. Relative Asset-Pfade wie `//textures/...` innerhalb des Pakets erhalten. Keine verschachtelten Archive automatisch entpacken.
5. **Hauptszene wählen.** Einen einzelnen Kandidaten automatisch wählen. Bei mehreren Kandidaten muss `entryBlend` genau einem geprüften relativen Pfad aus der Kandidatenliste entsprechen. Bei fehlender oder ungültiger Auswahl bleibt der Job im Entwurf. Externe Ressourcen müssen innerhalb der bereitgestellten Szene liegen.
6. **Speicher überwachen.** Upload, entpackte Daten, Arbeitsdateien, Ergebnisse, Vorschauen und Logs zählen zur Jobquote. Vor Upload, Entpacken und Task-Start Platz unter Berücksichtigung paralleler Reservierungen prüfen. Während des Renderns die Belegung überwachen. Wenn die Reserve gefährdet ist, keine weiteren Tasks starten und betroffene Schreibvorgänge kontrolliert stoppen. Ein Fehler benennt die verletzte Grenze.

### 7.6 Ergebnisse und Vorschaubilder

Der Worker ermittelt die erwarteten Pfade aus Frame-Liste und Format. Vor der Veröffentlichung prüft er, ob die Datei vollständig geschrieben, regulär, lesbar und im erwarteten Format und in der richtigen Auflösung ist. Er ermittelt Größe und SHA-256. Jeder Versuch schreibt in ein eigenes Verzeichnis. Geprüfte Originale werden auf demselben Volume atomar an ihren endgültigen Ort verschoben und in SQLite registriert. Die Recovery behandelt einen Absturz zwischen diesen Schritten.

Für die Galerie entstehen verkleinerte PNGs in einem separaten Verzeichnis. Um Blenders Farbmanagement (z. B. AgX / Filmic) ohne zusätzliche native OpenEXR-/OCIO-Bibliothek farbtreu abzubilden, erzeugt das serverseitige Blender-Override-Skript die verkleinerte PNG-Vorschau für `OPEN_EXR`-Frames (und optional einheitlich auch für `PNG`) direkt über Blenders eigenes View-Transform-Handling (z. B. im `render_write`-Handler bzw. leichten Post-Schritt in das Versuchs-Vorschauverzeichnis). Fehler bei der Vorschau werden getrennt gemeldet und verhindern keinen Download des Originals. ZIP-Downloads enthalten nur registrierte Originale in Frame-Reihenfolge. Während aktiver Downloads ist die Löschung der zugehörigen Dateien gesperrt.

Weitere technische Hinweise geben die Dokumentationen zur [Blender-Argumentreihenfolge](https://docs.blender.org/manual/en/5.0/advanced/command_line/arguments.html), zu [Compositor-Ausgabepfaden](https://docs.blender.org/manual/en/4.5/compositing/types/output/file_output.html), zur [ZIP-Pfadprüfung in .NET](https://learn.microsoft.com/en-us/dotnet/api/system.io.compression.ziparchiveentry.fullname?view=net-10.0) und zu [Windows Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects).

---

## 8. Persistenz und Wiederanlauf

SQLite mit EF Core 10 speichert den Zustand. Die Verbindung aktiviert beim Start `PRAGMA journal_mode=WAL;`, `PRAGMA busy_timeout=5000;` und `PRAGMA foreign_keys=ON;`, damit Web-Host, Worker und Bereinigung konkurrierend ohne unnötige Lock-Fehler arbeiten. Große Dateien liegen im lokalen Job-Speicher. Das Diagramm zeigt die wesentlichen Felder. Zeiten werden in UTC gespeichert. Pfade innerhalb des Speichers sind relativ.

> [!NOTE]
> Die zirkuläre Referenz zwischen `RENDER_TASK.ActiveAttemptId` und `RENDER_ATTEMPT.TaskId` wird über `ActiveAttemptId` als nullable Referenz mit `ON DELETE SET NULL` (oder explizitem Zurücksetzen vor dem Löschen) aufgelöst, damit das Löschen eines Jobs nicht an SQLite-Fremdschlüsselprüfungen scheitert.

```mermaid
erDiagram
    RENDER_JOB ||--o{ RENDER_TASK : umfasst
    RENDER_JOB ||--o{ JOB_EVENT : protokolliert
    RENDER_JOB ||--o{ JOB_ARTIFACT : erzeugt
    RENDER_TASK ||--o{ RENDER_ATTEMPT : hat
    RENDER_ATTEMPT ||--o{ JOB_ARTIFACT : liefert

    RENDER_JOB {
        guid Id PK
        string Name
        string Status
        int Priority
        string BlenderProfileKey
        string BlenderVersion
        string ComputeDevice
        string ResolvedBackend
        int FrameStart
        int FrameEnd
        int FrameStep
        int ChunkSize
        string OutputFormat
        int ColorDepth
        string RequestedOverridesJson
        string EffectiveSettingsJson
        string ScenePackageType
        string SceneEntryRelativePath
        string StorageDirectory
        datetime CreatedAtUtc
        datetime QueuedAtUtc
        datetime StartedAtUtc
        datetime CompletedAtUtc
        string ErrorMessage
    }

    RENDER_TASK {
        guid Id PK
        guid JobId FK
        int SequenceNumber
        string FrameNumbersJson
        string Status
        guid ActiveAttemptId
        int RetryCount
        int CurrentFrame
        double ProgressPercent
        datetime StartedAtUtc
        datetime CompletedAtUtc
        string ErrorMessage
    }

    RENDER_ATTEMPT {
        guid Id PK
        guid TaskId FK
        string Status
        string BlenderVersion
        string DeviceInfoJson
        string EffectiveSettingsJson
        string LogFilePath
        datetime StartedAtUtc
        datetime LastProgressAtUtc
        datetime EndedAtUtc
        int ExitCode
        string ErrorMessage
    }

    JOB_ARTIFACT {
        guid Id PK
        guid JobId FK
        guid AttemptId FK
        int FrameNumber
        string RelativePath
        string ContentType
        long SizeBytes
        string Sha256
        string PreviewStatus
        string PreviewRelativePath
        datetime CreatedAtUtc
    }

    JOB_EVENT {
        guid Id PK
        guid JobId FK
        string Status
        datetime CreatedAtUtc
        string Reason
    }
```

### 8.1 Konsistenz und Wiederholungen

- **Reservierung.** `UNIQUE(JobId, SequenceNumber)` schützt vor doppelten Tasks. Auswahl und bedingtes Update von `Queued` auf `Running`, Anlage des Versuchs und Setzen der `ActiveAttemptId` erfolgen in einer kurzen Transaktion. Nur der erfolgreiche Aufrufer startet Blender. Keine Transaktion während des Renderns offen halten.
- **Veröffentlichung.** `UNIQUE(JobId, FrameNumber)` verhindert doppelte Originale. Veröffentlichung und Abschluss prüfen die aktive Versuchs-ID sowie den Abbruchstatus. Pfade je Versuch eindeutig vergeben. Bei konkurrierenden Meldungen nie ein bereits gültiges Original überschreiben. Statuswechsel und `JOB_EVENT` gemeinsam speichern. Sample-Zeilen gehören ins Log.
- **Abschluss.** Der reguläre Erfolg erfordert Exit-Code 0 und die vollständige Frame-Liste. Bei einem Fehler bleiben gültige Frames bestehen. Ein neuer Versuch berechnet die Differenz zwischen der Task-Liste und den vorhandenen validierten Frames. Ist diese leer, kann die erneute Prüfung den Task ohne erneutes Rendern abschließen. Den ursprünglichen Fehler im Versuchsverlauf bewahren.
- **Retry.** Nur vorübergehende Fehler wie Prozessabsturz oder Timeout automatisch wiederholen. `MaxRetries` zählt zusätzliche Versuche je Task nach dem Erstversuch. Bei ausgeschöpftem Budget den Task auf `Failed` setzen. Fehlerhafte Eingaben, fehlende erzwungene Geräte oder Profilwechsel erfordern eine Korrektur. Ein manuelles Retry setzt das automatische Budget der ausgewählten Tasks zurück und bewahrt die Historie.

### 8.2 Server-Neustart und Bereinigung

Vor der ersten Reservierung führt der Server die folgenden Schritte aus.

1. Abgebrochene Uploads und Validierungen auf `Draft` zurücksetzen. Nur vollständig übernommene Uploads behalten. Offene Abbrüche abschließen und betroffene Tasks auf `Cancelled` setzen.
2. Verwaiste Versuche als unterbrochen markieren. Bei betroffenen Jobs Datenbank und Speicher abgleichen. Bereits veröffentlichte Dateien anhand von Pfad, Format und Prüfsumme prüfen. Fehlende oder beschädigte Originale aus der verfügbaren Menge entfernen. Vollständig verschobene, noch nicht registrierte Dateien nur bei eindeutiger Zuordnung zum Versuch nach erneuter Prüfung übernehmen. Unfertige Arbeitsdateien verwerfen.
3. Vollständige Tasks nach erfolgreichem Abgleich abschließen. Unvollständige Tasks im Rahmen des Retry-Budgets erneut einreihen, sonst als fehlgeschlagen markieren. Den Jobstatus neu berechnen. Abgebrochene Aufträge bleiben abgebrochen.

Die automatische Bereinigung erfasst `Completed`, `Failed` und `Cancelled` nach `RetentionDays` ab Abschluss. Manuelles Löschen ist zusätzlich für `Draft` möglich. Bei aktivem Download oder laufender Bearbeitung die Löschung zurückstellen. Bereinigung und Retry müssen sich gegenseitig ausschließen. Nach unterbrochener Löschung muss ein erneuter Durchlauf verbleibende Dateien sicher entfernen können.

---

## 9. Umsetzungsplan und Abnahmekriterien

| Schritt | Ergebnis und Prüfung |
| :--- | :--- |
| 1. Solution | Sieben Projekte, `.slnx` und gemeinsame Build- und Paketdateien anlegen. `dotnet build` läuft erfolgreich. |
| 2. Domain und Verträge | Statusmaschine, Frame-Planung, Validierung, DTOs und Schnittstellen implementieren. Grenzwerte, ungültige Übergänge und ungleich große Chunks mit Unit-Tests prüfen. |
| 3. Blender-Runner | Eine kleine Testszene mit jeder vorgesehenen Blender-Version mit Cycles auf der CPU als PNG und EXR rendern. Frame-Auswahl, Format, Auflösung, Log-Parser, fehlende Assets und Gerätewahl prüfen. GPU-Tests bei geeigneter Hardware separat ausführen. |
| 4. Persistente Queue | SQLite-Migrationen, atomare Reservierung und Wiederanlauf umsetzen. Zwei gleichzeitige Reservierungen, Abbruch während eines Tasks, Zeitlimits und Neustarts vor und nach der Artefaktregistrierung testen. |
| 5. Speicher und Upload | Große Streams, mehrere Hauptszenen, unerlaubte Archivpfade, Größenlimits, freien Speicher, Vorschaubilder, ZIP-Download und konkurrierende Bereinigung prüfen. |
| 6. Web-Host | HTTPS, API-Key, Cookie-Login, OpenAPI, SSE und Health Checks integrieren. Fehlende und falsche Zugangsdaten, Anmeldebegrenzung, Antiforgery und Wiederverbindung testen. |
| 7. Dashboard | Upload bis Download für Einzelbild und Sequenz im Browser prüfen. Abbruch, Einzel-Retry, Teilergebnisse, EXR-Vorschau und Systemstatus einbeziehen. |
| 8. Windows-Dienst und Systemtest | Unter dem vorgesehenen Dienstkonto Geräte, Dateirechte und Prozessende nach Host-Absturz prüfen. `dotnet build`, `dotnet test` und einen vollständigen Auftrag über das LAN durchführen. |

**Durchgängiger Wiederanlauftest.** Für das Beispiel aus Abschnitt 4.2 den Server nach Registrierung der Frames 1 und 3 während Frame 5 beenden. Nach dem Neustart werden nur 5, 7 und 9 gerendert. Das ZIP enthält genau fünf Originale. Prüfsummen und Artefakt-IDs von 1 und 3 bleiben unverändert. Bei einem ausdrücklich abgebrochenen Job darf derselbe Neustart keinen Renderprozess auslösen.

**Bisheriger Prüfumfang.** Im lokalen CLI-Test renderte Blender 5.3.1 die Frames 1 und 3 der Standardszene mit Cycles auf der CPU als PNG und OpenEXR. Das angepasste Muster erkannte alle sechs Sample-Zeilen des EXR-Laufs. Tests mit Blender 4.x, GPU, Windows-Dienst und der vollständigen Server-Pipeline stehen aus.
