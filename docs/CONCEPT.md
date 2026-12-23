# Architecture Concept for the Blender RenderServer (.NET 10)

## 1. Goals and MVP Scope

The server manages Blender render jobs on a local network (LAN). Each job comprises a scene and the requested frames. The server groups frames into work chunks (tasks). Every execution attempt of a task spawns a dedicated Blender process.

| Area | Decision |
| :--- | :--- |
| Operation | Single Windows host, running either in console mode or as a Windows Service. An integrated worker executes one task at a time by default. |
| Access | Blazor Web App (Interactive Server) and REST API over HTTPS. The dashboard uses a login cookie; network clients use an individual API key. |
| Inputs | Single `.blend` file with packed assets or a `.zip` archive containing the main scene, textures, and linked libraries. |
| Rendering | Cycles on CPU or GPU. Only `Auto` allows falling back to CPU. Profiles for Blender 4.x and 5.x are verified per installation. |
| Outputs | Still images and sequences as `PNG` or `OPEN_EXR`, PNG previews for both formats, single-file and streaming ZIP downloads. |
| Management | Priority queue, live progress, logs, cancellation, manual retry of failed tasks, and automatic retention cleanup. |

**Trust boundary.** The MVP is designed for a team sharing access to all jobs and scenes originating from trusted sources. An API key identifies a client; it does not enforce multi-tenant isolation. Untrusted third-party scenes require stronger isolation, such as a dedicated virtual machine per job.

---

## 2. Solution & Project Structure (`.slnx`)

The solution uses `.slnx` and targets `net10.0`. `Directory.Build.props` centralizes build, nullable, and analyzer settings. `Directory.Packages.props` manages package versions centrally.

```text
RenderServer/
├── RenderServer.slnx
├── Directory.Build.props
├── Directory.Packages.props
├── docs/
│   └── CONCEPT.md
├── src/
│   ├── RenderServer.Contracts/        # DTOs, request/response models, enums, SSE event types
│   ├── RenderServer.Domain/           # RenderJob, RenderTask, RenderAttempt, JobArtifact, JobEvent, state rules
│   ├── RenderServer.Application/      # Use cases (Job, Queue, Artifact & Blender Profile services)
│   ├── RenderServer.Infrastructure/   # EF Core 10 (SQLite), streaming FileStorage, Cycles/Blender runner, worker
│   └── RenderServer.Web/              # ASP.NET Core 10 host: Minimal API + Blazor web dashboard + Windows Service
└── tests/
    ├── RenderServer.UnitTests/        # Domain logic, Cycles override script, stdout parser, Zip-Slip protection
    └── RenderServer.IntegrationTests/ # API, auth & pipeline tests with mock runner and real Blender test scene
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

### Responsibilities and Scaling to Multiple Machines

`Domain` contains the state rules. `Application` defines use cases and abstractions. `Infrastructure` implements them for SQLite, local disk storage, and Blender. `Web` registers all implementations and runs the worker as a `BackgroundService`. Both the dashboard and the REST API invoke the same application services.

| Interface in `Application` | Responsibility in MVP |
| :--- | :--- |
| `IRenderTaskQueue` | Atomically reserve tasks, coordinate cancellation and retries, accept results only for the active attempt. |
| `IRenderExecutor` | Execute a task with validated settings, enforce cancellation and timeouts, report execution results. |
| `IJobStorage` | Manage uploads and working directories, publish verified frames, coordinate downloads and retention cleanup. |
| `IBlenderProfileResolver` | Probe profile executable path, version, and available Cycles devices. |
| `IRenderProgressReporter` | Report progress and log lines tagged with job, task, and attempt IDs to the application. |

Scaling to multiple render hosts additionally requires a standalone worker host, authenticated registration, periodic heartbeats, and time-bounded leases. The server schedules tasks according to Blender version and hardware capabilities. Workers pull scenes and assets via HTTP, verify checksums, and push rendered frames back. Once a lease expires, the server may reassign the task and must reject late submissions from the old attempt. SQLite and local job storage remain exclusively on the server; workers need neither direct database access nor network filesystem mounts. See [CONCEPT_MULTI_NODE.md](CONCEPT_MULTI_NODE.md) for the full multi-node specification.

---

## 3. System Architecture

```mermaid
flowchart LR
    subgraph Clients["LAN Clients"]
        Browser["Browser (Blazor Web Dashboard)"]
        NetClient["Network Clients / Scripts (REST + SSE)"]
    end

    subgraph Host["RenderServer.Web (.NET 10 / Windows Service)"]
        Auth["Auth Layer (Cookie Login & X-Api-Key)"]
        Blazor["Blazor Interactive Server & File Endpoints"]
        API["Minimal API + OpenAPI + SSE"]
        App["Application Services & Event Bus"]
        Worker["In-Process RenderWorker (BackgroundService)"]
        DB[("SQLite (EF Core 10)")]
        Store[("Local Job Storage (Scenes / Output / Logs)")]
    end

    subgraph BlenderHost["Local Blender Installations"]
        B1["Blender 4.x (Cycles GPU/CPU)"]
        B2["Blender 5.3 / Custom (Cycles GPU/CPU)"]
    end

    Browser -->|"HTTPS + Cookie"| Auth --> Blazor
    NetClient -->|"HTTPS + X-Api-Key"| Auth --> API
    Blazor --> App
    API --> App
    App --> DB
    App --> Store
    Worker <-->|"Claim, Progress, Events"| App
    Worker -->|"reads scene, validates PNG/EXR"| Store
    Worker -->|"CLI, Override Script, Log Parser"| B1
    Worker -->|"CLI, Override Script, Log Parser"| B2
```

---

## 4. Render Job Lifecycle

```mermaid
sequenceDiagram
    actor User as Browser or REST Client
    participant App as Web & Application
    participant Store as Job Storage
    participant DB as SQLite
    participant Worker as RenderWorker
    participant Blender as Blender CLI

    User->>App: Create job
    App->>DB: Save as Draft
    User->>App: Upload scene
    App->>DB: Transition Draft to Uploading
    App->>Store: Stream with size limits and extract if ZIP
    App->>DB: Attach completed upload, return to Draft
    App-->>User: List of detected main scene candidates
    User->>App: Select entry scene and enqueue job
    App->>DB: Transition Draft to Validating
    App-->>User: 202 Accepted (background validation)
    App->>Store: Validate scene, assets, and disk space
    App->>DB: Persist effective settings & tasks, set Queued
    loop While queued tasks remain
        Worker->>App: Claim next task
        App->>DB: Atomically set task Running, create attempt
        Worker->>Blender: Render pending frames
        loop Per frame
            Blender-->>Worker: Progress and saved-file output
            Worker->>App: Report progress and log lines
            App-->>User: Update dashboard or SSE stream
            Worker->>Store: Verify and publish frame
            Worker->>App: Register verified artifact
            App->>DB: Persist unique artifact record
        end
        Blender-->>Worker: Process exit
        Worker->>App: Report exit code & frame reconciliation
        App->>DB: Complete task and evaluate job status
    end
    App-->>User: Final status and available downloads
```

### 4.1 States and Concurrent Actions

| Job Status | Transitions and Rules |
| :--- | :--- |
| `Draft` | Scene upload or replacement is allowed. Enqueueing requires a completed upload. |
| `Uploading` | Only one active upload per job. On success, the new upload replaces the previous one. On failure, the previously committed revision remains intact. Both paths return to `Draft`. |
| `Validating` | Runs asynchronously in the background after `202 Accepted` with its own timeout. Verifies scene, entry file, profile, settings, frame list, and quotas. Returns to `Draft` with diagnostics on failure. On success, persists effective settings and tasks together with `Queued` in one transaction. |
| `Queued` | At least one task is queued and none is running. Claim order: descending priority, then ascending enqueue time and task sequence number. |
| `Running` | At least one task is running. After every task completion, job status is recalculated across all tasks. Other tasks may continue after an individual task failure. |
| `Cancelling` | Persist the cancellation request before terminating processes. Reject new claims and automatic retries. Cancel queued tasks and terminate active processes. |
| `Cancelled` | Cancellation finished. Already published frames remain downloadable until deletion. Terminal in MVP (no retry; resubmit as a new job if needed). |
| `Failed` | No queued or running tasks remain and at least one task failed. Manual retry resets all or selected failed tasks back to `Queued`. |
| `Completed` | All tasks succeeded and every requested frame has exactly one verified original artifact. |

Tasks use `Queued`, `Running`, `Completed`, `Failed`, and `Cancelled`. When cancelling from `Queued` or `Running`, a persisted `Cancelling` status always takes precedence over subsequent success reports. Repeated cancellation is idempotent. Uploads and validations lock concurrent mutations. Repeated enqueue calls must never create duplicate tasks.

### 4.2 Frame Chunking and Progress

`FrameStart` and `FrameEnd` are inclusive. The MVP enforces `0 ≤ FrameStart ≤ FrameEnd`, `FrameStep ≥ 1`, and `ChunkSize ≥ 1` (frame `0` is allowed because many Blender scenes and simulations start at `0`). The application validates the total frame count against a configured maximum before materializing the list. `ChunkSize` counts requested frames.

For start `1`, end `10`, step `2`, and chunk size `3`, the planner produces tasks `[1, 3, 5]` and `[7, 9]`. The worker passes only the remaining unrendered frame numbers explicitly to Blender. For frame-dependent simulations, the MVP assumes pre-baked caches bundled with the scene.

Overall progress counts unique published frames plus the estimated fraction of currently rendering, unpublished frames relative to the total requested frame count. Only `Completed` reports 100%. ETA is computed from measured frame durations and remains unset until sufficient samples exist.

---

## 5. Network API and Authentication

### 5.1 LAN Access & Security

- **Transport.** Dashboard, API, and SSE use HTTPS with a certificate trusted by clients. Expose only the intended LAN interfaces.
- **REST API.** All routes under `/api/` require `X-Api-Key`. Issue one random, individually revocable key per client. Persist only the key identifier and SHA-256 hash. Compare fixed-length hashes using `CryptographicOperations.FixedTimeEquals`. Never write keys into URLs or logs.
- **Dashboard.** Store the team setup password as a salted, versioned PBKDF2 hash using ASP.NET Core's `PasswordHasher`. Login remains locked until credentials are configured. Rate-limit failed attempts, protect the authentication cookie with `Secure`, `HttpOnly`, and `SameSite=Lax`, and enforce session expiration. Protect state-changing cookie forms with antiforgery tokens.
- **Secrets.** Never store the setup password or API keys in plaintext inside `appsettings.json`. Store credentials and Data Protection keys outside the job storage directory with restricted service permissions. Never inherit secret environment variables into Blender child processes.
- **Browser file transfers.** Use dedicated cookie-authenticated HTTP endpoints under `/dashboard/jobs/` for uploads, previews, and downloads. Protect uploads with antiforgery tokens and stream directly to disk. The browser does not need an API key; the Blazor circuit carries only control state and live events.

### 5.2 REST Endpoints

All job routes prefixed with `/api/jobs/{id}` operate on a single job.

| Method | Route | Purpose |
| :--- | :--- | :--- |
| `GET` | `/api/system/blender-profiles` | List profiles with detected version, availability, and supported Cycles backends. |
| `POST` | `/api/jobs` | Create a job as `Draft` with name, priority, profile, frame range, and render settings. |
| `PUT` | `/api/jobs/{id}/scene` | Stream `.blend` or `.zip` scene upload. Returns detected scene candidates. Optionally validates and pre-selects `?entryBlend=subdir/main.blend`. |
| `POST` | `/api/jobs/{id}/enqueue` | Optionally choose `entryBlend` in the JSON body, start `Validating`, and return `202 Accepted`. Generates tasks (`Queued`) on successful validation. |
| `GET` | `/api/jobs` | Paginated job list with status, search, and priority filters. |
| `GET` | `/api/jobs/{id}` | Job summary, tasks, effective settings, attempts, progress, ETA, and errors. |
| `GET` | `/api/jobs/{id}/events` | SSE stream delivering sample, frame, status, artifact, and log events. |
| `GET` | `/api/jobs/{id}/logs` | Retrieve Blender logs per task and attempt. |
| `POST` | `/api/jobs/{id}/cancel` | Cancel a validating, queued, or running job. |
| `POST` | `/api/jobs/{id}/retry` | When `Failed`, re-queue all failed tasks or specific `taskIds` given in the request body. |
| `DELETE` | `/api/jobs/{id}` | Delete a draft or finished job along with its stored files. |
| `GET` | `/api/jobs/{id}/artifacts` | List published originals with frame number, format, size, SHA-256, integrity status, and preview status. |
| `GET` | `/api/jobs/{id}/artifacts/{artifactId}` | Download original frame or view PNG in the browser. |
| `GET` | `/api/jobs/{id}/artifacts/{artifactId}/preview` | Retrieve resized PNG preview for a PNG or EXR frame. |
| `GET` | `/api/jobs/{id}/artifacts/download` | Stream all valid published originals at download start as a ZIP archive. |
| `GET` | `/health/live`, `/health/ready` | Liveness and readiness probes. Publicly return status only; detailed database, storage, and profile diagnostics stay protected. |

Invalid state transitions return `409 Conflict`, oversized uploads return `413 Payload Too Large`, and domain validation errors return `422 Unprocessable Entity` using `ProblemDetails`. After a connection drop, clients re-read the authoritative job state from the REST API; live SSE events are purely advisory while SQLite remains the source of truth.

---

## 6. Blazor Web Dashboard

1. **Login.** Team password login and logout.
2. **Queue.** Active jobs showing current frame, samples, ETA, and cancel action; queued jobs in exact execution order; separate history with start time, end time, duration, search, and status filter.
3. **Create Job.** Drag-and-drop streaming upload with progress bar and entry-scene selection when multiple `.blend` candidates exist. Configure name, priority, Blender profile, still or animation range, frame step, chunk size, compute device, samples, resolution, denoising, output format, and color depth.
4. **Job Details.** Status event timeline, start/end timestamps and duration (per job and per task), task attempts, detected Blender version, resolved compute backend and CPU fallback reason, filterable live logs, per-task manual retry, preview gallery for PNG and EXR, single/ZIP downloads, and clear partial-result indicators.
5. **System.** Profile paths, detected versions and probe results, detected Cycles devices, free/reserved disk capacity, and manual retention cleanup showing eligible jobs.

---

## 7. Blender Integration and File Processing

### 7.1 Profiles and Operational Limits

Example `appsettings.json` (adjust paths, timeouts, and quotas for your host and expected workloads):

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

The profile resolver probes the configured executable path, `blender --version`, and available Cycles devices under the actual execution account. Only verified profiles are offered. Missing optional installations do not block other profiles. The concrete Blender version and effective settings are persisted at enqueue/validation time. If the installed version changes before an attempt starts (violating the job's version policy), the task stops with diagnostics to prevent mixed-version sequences.

### 7.2 Process Launch and Isolation

- **Windows Service (Production):** Runs under a dedicated restricted service account with minimal privileges. NTFS ACLs protect the database, credentials, other jobs, and published originals from unauthorized writes, cleanly separating each attempt's working and temporary directory. Where GPU drivers permit (including shader cache access), Blender can additionally run under a separate dedicated execution account.
- **Console Mode (Local/Development):** Runs under the current user without elevation while still enforcing per-attempt directory isolation, a Windows Job Object, restricted process tokens, and sanitized environment variables (no secret variables inherited by Blender).

The runner launches the configured executable directly without a shell via `ProcessStartInfo.ArgumentList`. Scene-loading flags precede the `.blend` path. The server-owned override script configures output path, file extension, target format, and color depth consistently in one place so trailing CLI flags like `--render-format` cannot clobber script settings (notably `color_depth`). `--render-frame` follows `--python`; validated settings are passed via a JSON file after `--`. Example for the first chunk from Section 4.2:

```powershell
& $blenderExe --background --factory-startup --disable-autoexec `
    $scenePath `
    --python-exit-code 1 --python $overrideScript `
    --render-frame '1,3,5' `
    -- --config "$attemptDir\override_config.json"
```

`$scenePath` points to the selected main scene inside its original folder hierarchy. The runner uses a fixed, versioned override script shipped with the server and passes validated settings strictly as data; uploads cannot replace the script. Automatic execution of embedded Python scripts remains disabled (`--disable-autoexec`).

Compositor File Output nodes define their own output paths. The override script supports both the Blender 4.x API (`scene.use_nodes` / `scene.node_tree`) and the Blender 5.x API (`scene.compositing_node_group`), recursively disabling all File Output nodes (including inside node groups) or aborting with diagnostics on unsupported setups. Only the planned main render outputs are published.

### 7.3 Cycles and Device Selection

Dashboard, REST contracts, database, and override script share identical `ComputeDevice` values:

| Setting | Behavior |
| :--- | :--- |
| `Auto` | Select the first usable backend in priority order: `OPTIX`, `CUDA`, `HIP`, `ONEAPI`. If none is available, fall back to `CPU` with a recorded reason. |
| `GPU` | Same search order; fail with diagnostics if no GPU backend is available. |
| `OPTIX`, `CUDA`, `HIP`, `ONEAPI` | Allow only devices of the requested backend. Reject the job or fail the attempt if unavailable. |
| `CPU` | Explicitly configure Cycles for CPU rendering. |

The script sets `scene.render.engine = 'CYCLES'`, enables only devices of the selected backend for GPU rendering, and verifies the result. The resolved backend is determined during validation and pinned to the job so subsequent attempts never silently switch devices. Runtime errors such as out-of-VRAM fail the attempt explicitly.

Samples, denoising, resolution, and resolution percentage are overridden only when specified. The script sets the output path (`frame_####`), `use_file_extension = True`, the target format first, then the valid color depth (`PNG` 8/16-bit, `OPEN_EXR` 16/32-bit), and logs the actually applied values. During `Validating`, a dedicated asynchronous probe opens the scene under the same safeguards and `ValidationTimeoutMinutes` limit to inspect effective settings and verify external assets. If required textures, libraries, or caches are missing, the job returns to `Draft` listing the missing relative paths.

### 7.4 Progress, Timeouts, and Cancellation

`stdout` and `stderr` are read concurrently, written to per-attempt logs, and rate-limited for live UI updates. Log parsing drives UI progress only; task success is verified independently of log phrasing.

| Pattern | Interpretation |
| :--- | :--- |
| `Fra:\s*(?<frame>\d+).*Sample\s+(?<cur>\d+)/(?<total>\d+)` | Frame and sample progress (including spaced `Fra: 1`). Only requested frames and positive totals are accepted. |
| `Saved:\s+'(?<path>.+)'` | Trigger to inspect the expected frame output path. Never open arbitrary paths taken from logs. |
| `Time:\s+(?<time>[\d:.]+)` | Frame duration measurement used for ETA calculation. |

If sample lines are absent, the UI shows the last verified frame count. On process exit, the worker re-checks all expected output files; an exit code of `0` alone is never sufficient.

- **Total runtime:** `TaskTimeoutMinutes` bounds the total attempt duration including scene loading.
- **Stall detection:** `StallTimeoutMinutes` watches meaningful progress signals (phase changes, new samples, completed frames). Repeated identical log lines do not reset the timer. Configurable and disableable with `0` for scenes with long initialization or very expensive single samples.
- **Process termination:** Before rendering starts on Windows, the process is assigned to a Windows Job Object configured with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`. On cancellation or timeout, the entire process tree is terminated, waited on, and log streams are flushed. The server holds the sole handle to the Job Object so even a hard host crash cleans up child processes. User cancellation never triggers a retry.

### 7.5 Upload, ZIP Safety, and Disk Quotas

1. **Staging uploads.** Stream uploads into a fresh server-named temporary directory. Enforce both declared HTTP length and actual received bytes. Replace a previous upload only after full validation and DB commit. Clean up aborted transfers.
2. **File-type validation.** Verify the `.blend` header (including inner headers for Gzip- or Zstd-compressed `.blend` files under a decompression limit). File format validation confirms structure only, not scene trustworthiness.
3. **Path confinement.** Reject absolute paths, drive letters, UNC paths, `..` traversal segments, alternate data streams (`:`), reserved Windows device names, symlinks, and reparse points. Normalize both destination and root with `Path.GetFullPath`, append a trailing directory separator to the root, and verify `targetPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)`. Reject duplicate names and case collisions. Create entries strictly as new regular files or directories.
4. **Archive limits.** Count archive entries and actual written uncompressed bytes continuously while extracting. Abort and discard temporary files immediately upon exceeding limits. Preserve relative asset paths (e.g., `//textures/...`). Do not auto-extract nested archives.
5. **Entry-scene selection.** Auto-select when only one `.blend` candidate exists. With multiple candidates, `entryBlend` must exactly match a validated relative path from the candidate list; otherwise the job remains in `Draft`. External resources must reside inside the uploaded scene package.
6. **Disk monitoring.** Uploads, packages, extracted working trees, outputs, previews, and logs count toward the job quota. Check free space with concurrent reservations before uploads, extraction, and task execution. Monitor consumption during writes and abort cleanly with the violated limit named in the error message.

### 7.6 Outputs and Preview Images

The worker derives expected output paths from the frame list and format. Before publishing, it verifies that the file is complete, regular, readable, valid for the target format, and matches the expected resolution, then computes size and SHA-256. Each attempt writes into its own isolated directory. Verified originals are moved atomically on the same volume to immutable paths and registered in SQLite. Startup recovery reconciles crashes between disk moves and DB commits.

Resized PNG previews are generated in a separate directory. To preserve Blender color management (e.g., AgX / Filmic) without adding native OpenEXR/OCIO libraries, the server-side Blender override script generates resized PNG previews for `OPEN_EXR` (and optionally `PNG`) directly through Blender's own view-transform pipeline. Preview failures are recorded separately and never block original downloads. ZIP downloads include only valid registered originals in frame order. Deletion is locked while downloads are active.

Further technical references: [Blender CLI Argument Order](https://docs.blender.org/manual/en/5.0/advanced/command_line/arguments.html), [Compositor File Output](https://docs.blender.org/manual/en/4.5/compositing/types/output/file_output.html), [.NET ZipArchiveEntry Path Validation](https://learn.microsoft.com/en-us/dotnet/api/system.io.compression.ziparchiveentry.fullname?view=net-10.0), and [Windows Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects).

---

## 8. Persistence and Crash Recovery

SQLite with EF Core 10 stores all job state. Connections initialize `PRAGMA journal_mode=WAL;`, `PRAGMA busy_timeout=5000;`, and `PRAGMA foreign_keys=ON;` so the web host, workers, and cleanup services operate concurrently without spurious lock errors. Binary files reside in local job storage. All timestamps are stored in UTC; storage paths are relative to the job root.

> [!NOTE]
> The circular reference between `RENDER_TASK.ActiveAttemptId` and `RENDER_ATTEMPT.TaskId` is modeled as a nullable foreign key with `ON DELETE SET NULL` (plus explicit clearing prior to deletion) so job deletion never fails SQLite foreign-key constraints.

```mermaid
erDiagram
    RENDER_JOB ||--o{ RENDER_TASK : contains
    RENDER_JOB ||--o{ JOB_EVENT : logs
    RENDER_JOB ||--o{ JOB_ARTIFACT : produces
    RENDER_TASK ||--o{ RENDER_ATTEMPT : has
    RENDER_ATTEMPT ||--o{ JOB_ARTIFACT : publishes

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

### 8.1 Consistency and Retries

- **Claiming.** `UNIQUE(JobId, SequenceNumber)` prevents duplicate tasks. Selecting a task, conditionally transitioning `Queued` to `Running`, creating the attempt, and setting `ActiveAttemptId` happen inside one short transaction. Only the winning caller launches Blender. No transaction stays open during rendering.
- **Publishing.** `UNIQUE(JobId, FrameNumber)` prevents duplicate originals. Publishing and completion verify both the active attempt ID and cancellation state. Paths are unique per attempt and upload; concurrent reports never overwrite an already valid original. Status transitions and `JOB_EVENT` records commit together. Sample lines stay in logs.
- **Completion.** Regular success requires exit code `0` and the complete frame list. On failure, valid frames remain preserved. A subsequent attempt computes the difference between the task's expected frames and already valid artifacts; if empty, the task completes without re-rendering. Historical errors remain recorded in attempt history.
- **Retries.** Only transient failures (process crash, timeout, host shutdown) retry automatically. `MaxRetries` counts extra attempts after the initial run. Once exhausted, the task transitions to `Failed`. Invalid inputs, missing mandatory hardware, or version mismatches require user intervention. Manual retry resets retry budgets for selected tasks while keeping full history.

### 8.2 Server Startup Recovery and Retention Cleanup

Before accepting new work on startup, the server executes:

1. Reset interrupted uploads to `Draft` (preserving committed revisions) and reconcile interrupted validations and open cancellations (`Cancelling` → `Cancelled`).
2. Mark orphaned local attempts as `Interrupted`. Reconcile database artifacts against disk (path, image format integrity, SHA-256). Quarantine or mark locked corrupted artifacts as `QuarantinePending` so they can never be downloaded or treated as valid. Discard unfinished attempt/validation/staging directories.
3. Re-evaluate all non-cancelled tasks across active jobs: complete tasks whose frames are all valid, requeue incomplete tasks within budget, or mark them `Failed`. Recalculate job status. Cancelled jobs stay cancelled.

Automatic retention cleanup purges `Completed`, `Failed`, and `Cancelled` jobs older than `RetentionDays` since completion. Manual deletion also supports `Draft`. Deletion is deferred during active downloads or active processing and is mutually exclusive with retries. Interrupted deletions can be safely resumed on the next cleanup sweep.

---

## 9. Implementation Plan and Acceptance Criteria

| Step | Deliverable and Verification |
| :--- | :--- |
| 1. Solution | Create projects, `.slnx`, `Directory.Build.props`, and `Directory.Packages.props`. `dotnet build` succeeds cleanly. |
| 2. Domain & Contracts | State machine, frame planning, validation, DTOs, and interfaces. Verify boundary values, invalid transitions, and uneven chunks via unit tests. |
| 3. Blender Runner | Render a test scene with Cycles on CPU as PNG and EXR. Verify frame selection, format, resolution rounding, log parser, missing assets, and device selection. |
| 4. Persistent Queue | SQLite migrations, atomic claiming, and startup recovery. Test concurrent claims, mid-task cancellation, timeouts, and crashes before/after artifact registration. |
| 5. Storage & Uploads | Large streams, multi-blend selection, malicious archive paths, size limits, free-space checks, previews, ZIP downloads, and concurrent cleanup. |
| 6. Web Host | HTTPS, API key auth, cookie login, OpenAPI/Scalar, SSE, and health checks. Test missing/invalid credentials, login rate limiting, antiforgery, and reconnection. |
| 7. Dashboard | End-to-end upload-to-download for stills and sequences, cancellation, per-task retry, partial results, EXR previews, and system status. |
| 8. Windows Service & System Test | Verify device detection, NTFS ACLs, and Job Object process cleanup under a dedicated service account; run full `dotnet build`, `dotnet test`, and LAN end-to-end jobs. |

**End-to-end restart test.** Using the example from Section 4.2, stop the server after frames 1 and 3 are registered while frame 5 is rendering. After restart, only frames 5, 7, and 9 are rendered; the ZIP contains exactly five originals; checksums and artifact IDs of frames 1 and 3 remain unchanged. Restarting during a cancelled job must never spawn a new render process.
