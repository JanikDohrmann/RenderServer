# Multi-Node Architecture Concept for the Blender RenderServer (.NET 10)

This document builds directly on the single-node concept ([CONCEPT.md](CONCEPT.md)) and existing implementation. It specifies how the RenderServer scales into a distributed render farm consisting of one central controller and any number of Windows or Linux worker nodes without compromising any existing data-integrity or consistency guarantees.

---

## 1. Goals, Guiding Principles, and Boundaries

| Area | Decision |
| :--- | :--- |
| Topology | **1 central Controller** (`RenderServer.Web`) + **N Render Nodes** (`RenderServer.NodeAgent`). The controller can run either with an optional local in-process worker (`Hybrid`) or **completely without a local Blender installation (`Controller-Only`)**. |
| Communication | **Pull-based over HTTPS** (nodes connect out to the controller). No SMB/UNC network shares and no direct database access from worker nodes are required. |
| Database & Storage | **SQLite (WAL)** and central **Job Storage** stay exclusively on the controller. Moving to PostgreSQL + S3/object storage is only needed beyond ~20 concurrent nodes or for multi-controller high availability. |
| Operating Systems | The controller runs on Windows (or Linux); render nodes can be **mixed across Windows and Linux** (e.g., Windows GPU workstations + Linux GPU servers). |
| Integrity & Fencing | All existing guarantees (PNG CRC-32, OpenEXR validation, resolution checks, SHA-256, `ArtifactIntegrityStatus`, quarantine) remain **enforced centrally on the controller**, strengthened with **filesystem and database fencing** via immutable per-attempt/per-upload paths and `LeaseToken`. |
| Consistency Guarantee | By default, **exact Blender version** (`Exact`) and **`StrictSameBackend`** remain active (matching v1). Relaxations (patch-version differences, per-node backends) must be explicitly opted into per job. |
| Backward Compatibility | Existing single-node installations upgrade via standard EF Core migrations with a **mandatory verified WAL backup** and continue working without configuration changes. |

**Why pull over HTTPS instead of SMB shares?**
1. **No cross-platform friction:** Windows and Linux nodes consume identical HTTP streams instead of mixed UNC/CIFS mounts and path mappings.
2. **No network file locking issues:** The controller is the sole writer to final job storage, keeping atomicity, quarantine, and cleanup fully under its control.
3. **Stronger isolation:** Nodes never require SQLite file access and can only download scenes for jobs on which they hold an active valid lease.

---

## 2. Decoupling the Controller for Controller-Only Operation

The existing codebase already provides task chunking (`RenderJob` → `RenderTask` → `RenderAttempt` → `JobArtifact`), clean application abstractions (`IRenderTaskQueue`, `IRenderExecutor`, `IJobStorage`, `IRenderProgressReporter`), and persistent artifact integrity (`ArtifactIntegrityStatus`).

True **Controller-Only operation without a local Blender installation** requires decoupling four components:

| Existing Component | Prior Coupling | Required Decoupling |
| :--- | :--- | :--- |
| `DependencyInjection.cs` | `RenderServer:DisableBackgroundWorkers` disabled *all* background workers including validation and retention cleanup. | Split into **controller core services** (`ControllerBootstrapHostedService`, `LeaseExpirationWorker`, `JobValidationWorker`, `RetentionCleanupWorker` — always active on the controller) and **local execution** (`RenderServer:EnableLocalRenderWorker`, default `true`; `false` for Controller-Only). |
| `RenderBackgroundWorkers.cs` | Database migration and startup recovery lived inside `InProcessRenderWorker`. | Extract into a dedicated `ControllerBootstrapHostedService` running before all other hosted services regardless of whether a local worker is enabled. |
| `JobService.cs` | Job creation validated profiles exclusively against locally installed Blender profiles via `IBlenderProfileResolver`. | Introduce **`IBlenderProfileCatalog`** merging local profiles (when `EnableLocalRenderWorker = true`) **and** profiles reported by registered nodes (`Connectivity == Online && SchedulingMode == Enabled`). |
| `HealthEndpoints.cs` | `/health/ready` returned `503 Service Unavailable` whenever no local Blender profile existed. | `/health/ready` returns `200 OK` whenever database, storage, **and at least one executable profile source** (local **or** active remote node) are available — or optionally degrades gracefully via `MultiNode:RequireExecutionCapacityForReadiness`. |

---

## 3. Extended Solution & Project Structure (`.slnx`)

To keep `RenderServer.NodeAgent` lightweight with **zero EF Core or SQLite dependencies**, pure Blender execution, probing, and file-validation components are extracted into a shared `RenderServer.Execution` library:

```text
RenderServer/
├── RenderServer.slnx
├── docs/
│   ├── CONCEPT.md
│   └── CONCEPT_MULTI_NODE.md
├── src/
│   ├── RenderServer.Contracts/        # Existing client DTOs + Node API DTOs (capabilities, lease, heartbeat, validation)
│   ├── RenderServer.Domain/           # + RenderNode, RenderValidationAttempt, NodeConnectivity, NodeSchedulingMode, policies
│   ├── RenderServer.Application/      # + INodeRegistryService, IBlenderProfileCatalog, INodeTaskCoordinator, BackendResolutionHelper
│   ├── RenderServer.Execution/        # NEW (extracted): BlenderProcessRunner, ManagedBlenderProcess,
│   │                                  #   BlenderProfileResolver, BlenderOutputParser, WindowsJobObject,
│   │                                  #   SafeZipExtractor, BlendFileValidator, ImageHeaderInspector, render_override.py
│   ├── RenderServer.Infrastructure/   # EF Core 10 (SQLite), LocalJobStorage (fenced immutable paths), Queue,
│   │                                  #   ControllerBootstrapHostedService, LeaseExpirationWorker (uses Execution)
│   ├── RenderServer.Web/              # Controller: Dashboard (+ /nodes), Client API, Node API (/api/nodes/**)
│   └── RenderServer.NodeAgent/        # NEW: Standalone worker host (Windows Service / Linux systemd, uses Execution)
└── tests/
    ├── RenderServer.UnitTests/        # + CapabilityMatcher, lease rules, timing validation, canonical cache, EF model drift
    └── RenderServer.IntegrationTests/ # + Fenced publishing, lease expiry, controller restart, Controller-Only, 2-node E2E
```

---

## 4. System Architecture

```mermaid
flowchart LR
    subgraph Clients["LAN Clients"]
        Browser["Browser (Blazor Dashboard)"]
        ApiClient["REST / SSE Clients"]
    end

    subgraph Controller["Controller: RenderServer.Web (.NET 10)"]
        Auth["Auth: Cookie / X-Api-Key / X-Node-Token"]
        Dashboard["Dashboard incl. /nodes"]
        ClientApi["Client API (/api/**)"]
        NodeApi["Node API (/api/nodes/**)"]
        Bootstrap["ControllerBootstrapHostedService\n(Migration + WAL Backup + Recovery)"]
        Queue["SqliteRenderTaskQueue & CapabilityMatcher"]
        Watchdog["LeaseExpirationWorker (every 15 s)"]
        LocalWorker["Optional: InProcessRenderWorker"]
        DB[("SQLite WAL (EF Core 10)")]
        Store[("Central Job Storage\n(Immutable Packages & Attempt Artifacts)")]
    end

    subgraph Node1["Render Node 1 (Windows / RTX GPU)"]
        Agent1["RenderServer.NodeAgent"]
        Cache1[("Local Scene Cache (SHA-256)")]
        Blender1["Blender 5.3.1 / 4.x (OptiX/CUDA)"]
    end

    subgraph Node2["Render Node 2 (Linux / GPU or CPU)"]
        Agent2["RenderServer.NodeAgent"]
        Cache2[("Local Scene Cache (SHA-256)")]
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

    Agent1 <-->|"HTTPS + X-Node-Token\n(Register, Claim, Heartbeat, Scene Pull, Frame Push)"| Auth
    Agent2 <-->|"HTTPS + X-Node-Token"| Auth
    Auth --> NodeApi

    Agent1 --> Cache1
    Agent1 --> Blender1
    Agent2 --> Cache2
    Agent2 --> Blender2
```

---

## 5. Data Model, States, and Migration Safety

### 5.1 Separating Connectivity and Administration (`RenderNode`)

Connectivity and administrative scheduling state are modeled as **two independent enums** so a node can simultaneously be `Offline` and `Draining` (or `Disabled`), and re-registration after a restart never resets an administrative decision:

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

| Field (`RenderNode`) | Type | Description |
| :--- | :--- | :--- |
| `Id` | `Guid` | Unique node identifier. |
| `Name` | `string` | Unique display name shown in the dashboard (e.g., `workstation-rtx4090`). |
| `HostName` | `string` | OS host name. |
| `OperatingSystem` | `string` | e.g., `Windows 11 24H2` or `Ubuntu 24.04`. |
| `AgentVersion` | `string` | `RenderServer.NodeAgent` version. |
| `Connectivity` | `NodeConnectivity` | `Online` or `Offline` (strictly driven by heartbeats). |
| `SchedulingMode` | `NodeSchedulingMode` | `Enabled`, `Draining`, or `Disabled` (strictly administrative; preserved across re-registrations). |
| `MaxConcurrentTasks` | `int` | Maximum concurrent slots on this node (default `1`). |
| `CapabilitiesJson` | `string` | JSON describing installed Blender profiles, **exact versions** (e.g., `5.3.1`), Cycles backends (`OPTIX`, `CUDA`, `HIP`, `ONEAPI`, `CPU`), GPU names, and VRAM. |
| `TagsJson` | `string` | Optional labels (e.g., `["gpu-high-vram"]`). |
| `TokenId` | `string` | Reference to the bound node token in the secret store. |
| `RegisteredAtUtc` | `DateTime` | Initial registration timestamp. |
| `LastHeartbeatAtUtc` | `DateTime` | Latest liveness timestamp — refreshed by **every** idle, render-attempt, and validation-attempt heartbeat. |
| `DrainReason` | `string?` | Optional operator note when draining/disabled. |

**Mandatory `RenderNode` rules:**
- `POST /api/nodes/register` sets `Connectivity = Online` and updates `CapabilitiesJson`, `HostName`, `OperatingSystem`, `AgentVersion`, and `LastHeartbeatAtUtc`, while **never modifying `SchedulingMode`**.
- New render tasks and validations are dispatched exclusively to nodes where `Connectivity == Online && SchedulingMode == Enabled`.

### 5.2 Extensions to Existing Entities

- **`RenderTask`**:
  - `LeaseRecoveryCount` (`int`, tracked separately from `RetryCount` for actual Blender render failures).
- **`RenderAttempt`**:
  - `NodeId` (`Guid?`, `null` = local in-process worker, otherwise FK to `RenderNode`).
  - `NodeNameSnapshot` (`string?`, preserved for historical reporting even if a node is later removed).
  - `LeaseToken` (`Guid`, unique **fencing token** per execution attempt).
  - `LeaseExpiresAtUtc` (`DateTime?`, absolute lease expiration timestamp for remote attempts).
  - `LastHeartbeatAtUtc` (`DateTime?`).
- **`RenderJob`**:
  - `SceneRevision` (`int`, monotonically incremented on each re-upload in `Draft`).
  - `ScenePackageRelativePath` (`string?`, path to the immutable distribution package inside job storage).
  - `ScenePackageSha256` (`string?`, SHA-256 computed over the **exact bytes** distributed to nodes).
  - `ScenePackageSizeBytes` (`long`, used for quota accounting and node disk checks).
  - `ActiveValidationAttemptId` (`Guid?`, points to the currently authorized validation attempt).
  - `ValidationQueuedAtUtc` (`DateTime?`, timestamp since the job has been waiting unclaimed in `Validating`; governs queue wait timeout).
  - `ValidationLeaseRecoveryCount` (`int`, persistent counter for expired validation leases; reset to `0` on re-enqueue from `Draft`).
  - `CanCancel` extended to cover `Validating`, `Queued`, and `Running`.
  - `BlenderVersionMatchPolicy` (`enum`: default **`Exact`**, optional `AllowPatchDifference` for `Major.Minor.*`).
  - `BackendConsistencyPolicy` (`enum`: default **`StrictSameBackend`**, optional `AllowPerNodeBackend`).

### 5.3 New Entity `RenderValidationAttempt` (Fenced Remote Validation)

Remote scene validation reuses the exact same lease and fencing design as render attempts:

| Field | Type | Description |
| :--- | :--- | :--- |
| `Id` | `Guid` | `ValidationAttemptId`. |
| `JobId` | `Guid` | Owning `RenderJob`. |
| `SceneRevision` | `int` | Scene revision at claim time. |
| `ScenePackageSha256` | `string` | Package hash at claim time. |
| `NodeId` | `Guid?` | Executing node (`null` for local controller validation). |
| `LeaseToken` | `Guid` | Unique fencing token. |
| `LeaseExpiresAtUtc` | `DateTime?` | Absolute lease expiry timestamp. |
| `LastHeartbeatAtUtc` | `DateTime?` | Last heartbeat timestamp. |
| `Status` | `RenderAttemptStatus` | `Running`, `Completed`, `Failed`, `Cancelled`, `Interrupted`. |
| `DetectedBlenderVersion` | `string?` | Exact Blender version reported by the executing node. |
| `ResolvedBackend` | `string?` | Actually resolved Cycles backend (`OPTIX`, `CUDA`, `HIP`, `ONEAPI`, `CPU`). |
| `FallbackReason` | `string?` | Reason for any CPU fallback under `ComputeDevice = Auto`. |
| `SceneWidth` / `SceneHeight` | `int?` | Effective expected output dimensions including scaling and crop/border. |
| `EffectiveSettingsJson` | `string?` | Effective Cycles settings. |
| `MissingAssetsJson` | `string?` | List of missing external asset paths. |
| `ErrorMessage` | `string?` | Diagnostic message on failure. |
| `StartedAtUtc` / `EndedAtUtc` | `DateTime` / `DateTime?` | Lifecycle timestamps. |

### 5.4 Mandatory WAL Backup Before Every EF Core Migration

`DatabaseMigrationHelper.MigrateSafelyAsync` runs before **any** pending EF Core migration (`(await db.Database.GetPendingMigrationsAsync()).Any()`):
- Creates a native online SQLite backup via `SqliteConnection.BackupDatabase()` (capturing uncheckpointed WAL pages) followed by `PRAGMA integrity_check`.
- Aborts startup immediately if backup creation or integrity verification fails so the server never starts with a half-migrated schema.
- Rotates historical migration backups to the latest `N` files (default: 5).

---

## 6. Immutable Scene Distribution Package (Storage Contract)

Instead of deleting uploaded `.zip` archives after extraction, every scene revision is stored as an immutable distribution package:

1. **Single `.blend` file:**
   - Retains its sanitized **original filename** under `package/rev_{SceneRevision}/{originalSafeFileName}.blend`; `ScenePackageSha256` is computed during streaming upload.
   - `SceneEntryRelativePath` is `{originalSafeFileName}.blend`.
2. **`.zip` scene archive:**
   - Streamed to staging while hashing (`SHA-256`) and validated via `SafeZipExtractor` (Zip-Slip, symlinks, ADS, reserved Windows names, entry/size limits, `.blend` header checks, candidate discovery).
   - Stored immutably at `package/rev_{SceneRevision}/scene_package.zip`; `ScenePackageSha256` matches the exact distributed bytes.
   - No redundant permanent `scene/` copy is retained for new uploads; both local hybrid workers and remote nodes materialize isolated per-attempt working copies strictly from the verified immutable package.
   - Two-phase revision commits ensure older revisions (`< committedRevision`) are purged only **after** SQLite commits the new revision, while failed uploads clean up only the uncommitted revision.
3. **Quota & disk accounting:**
   - `EnsureEnoughFreeSpaceForOperation`, `GetJobDiskUsageBytes`, and `MaterializeVerifiedSceneForLocalExecutionAsync` explicitly account for `package/`, temporary execution copies, `staging/`, and `output/`.
4. **Delivery to nodes:**
   - `ClaimedRemoteRenderTaskDto` and `ClaimedRemoteValidationTaskDto` include `SceneRevision`, `ScenePackageType`, `ScenePackageSha256`, `ScenePackageSizeBytes`, and `SceneEntryRelativePath`.
5. **Central legacy migration (`EnsureScenePackageAsync`):**
   - Executed outside the global reservation lock before every remote or local claim whenever a legacy v1 job has a scene (`ScenePackageType != None`) without a registered package hash (`ScenePackageSha256 == null`).
   - Covers all legacy states (`Draft`, `Validating`, `Queued`, `Running`, `Failed`) for both single `.blend` files (preserving original filename) and extracted `.zip` trees (building a deterministic ZIP with sorted paths and fixed timestamps).
   - Coordinated with concurrent uploads via a shared per-job scene lock and conditional database update; missing legacy sources are handled as job-scoped integrity failures (`DomainConflictException`) rather than HTTP 404 blockers; legacy `scene/` directories are purged only after SHA-256 verification and durable DB commit.

---

## 7. Fenced Artifact Publishing (Database AND Filesystem Fencing)

To eliminate races where a stale node A writes into a shared `output/` directory and an authorized node B accidentally adopts node A's file, publishing uses **immutable paths scoped to both attempt and upload**:

### 7.1 Immutable Paths per Attempt and Upload (`uploadId`)

Every upload request receives a fresh server-generated `uploadId` (`Guid.NewGuid()`), preventing filesystem collisions even across concurrent retries of the same attempt:
- **Staging:** `staging/attempts/{attemptId}/{uploadId}/frame_{frame:D4}.tmp` (and `preview.tmp`).
- **Published original & preview (immutable, unique per upload):**
  - Original: `output/attempts/{attemptId}/{uploadId}/frame_{frame:D4}.{ext}`
  - Preview: `previews/attempts/{attemptId}/{uploadId}/frame_{frame:D4}.png`
- `JobArtifact.RelativePath` and `JobArtifact.PreviewRelativePath` point directly to these immutable paths.
- Single downloads (`Content-Disposition`) and ZIP exports continue serving clean filenames (`frame_0001.png` / `frame_0001.exr`).

### 7.2 Mandatory Frame-Upload Flow (`POST /api/nodes/attempts/{attemptId}/frames/{frame}`)

1. **Pre-fencing (fail-fast before streaming body):** Verify `(NodeId, AttemptId, LeaseToken)` is active, `LeaseExpiresAtUtc > UtcNow`, job is not `Cancelling`/`Cancelled`, and `frame` belongs to the task. Otherwise immediately return `409 Conflict`.
2. **Active-upload registration, staging & central validation:** Register `uploadId` in the process-wide `ActiveUploadRegistry` before any file write (released only in `finally` after commit/rollback). Stream original and optional preview with disk reservations, verify `SHA-256` against the node-supplied checksum (`400 Bad Request` on mismatch), and validate full PNG (including CRC-32) / OpenEXR integrity and `ExpectedWidth × ExpectedHeight`.
3. **Move to upload-unique immutable path:** Atomic `File.Move` to `output/attempts/{attemptId}/{uploadId}/...` (and preview path). Because `uploadId` is unique and registered in `ActiveUploadRegistry`, step 3 can neither collide with retries nor be swept by concurrent cleanup.
4. **Transactional final fencing & DB commit:** Inside a write transaction verify `Attempt.Id`, `NodeId`, `LeaseToken`, `Status == Running`, `LeaseExpiresAtUtc > UtcNow`, `Task.ActiveAttemptId == attemptId`, and job status `Queued`/`Running`:
   - **Idempotent duplicate check:** If a `Valid` artifact already exists for `(JobId, FrameNumber)`:
     - Same `AttemptId` and identical `Sha256` → delete the losing `{uploadId}` files and return the existing `ArtifactId` with **`200 OK`**.
     - Same `AttemptId` with different `Sha256` → **`409 Conflict` (`artifact_checksum_mismatch`)**, delete losing `{uploadId}`, never overwrite.
     - Different `AttemptId` → **`409 Conflict`**, delete losing `{uploadId}`.
   - Otherwise insert `JobArtifact` (`IntegrityStatus = Valid`), extend the attempt lease monotonically (`Max(existingExpiry, commitNow + LeaseDurationSeconds)`), and commit.
5. **Post-commit error safety & orphan cleanup:**
   - Once committed (`committed == true`), request error handlers (e.g., dropped HTTP response connection) **never** delete registered files; on ambiguous commit failures, the handler re-checks SQLite before deleting anything.
   - `RetentionCleanupWorker` skips any `uploadId` in `ActiveUploadRegistry`, enforces a minimum age threshold, and re-verifies SQLite references before removing unreferenced folders.
   - `ControllerBootstrapHostedService` sweeps all orphaned `staging/attempts/`, unreferenced `{uploadId}`, and crashed local `validation/`/`attempts/` directories before HTTP endpoints open.

---

## 8. Exact Lease, Heartbeat, and Lifecycle Protocol

### 8.1 Binding Lease Rules

- **Sliding, monotonic absolute renewal (never additive, never pulled back):**
  ```csharp
  var candidateExpiry = utcNow.AddSeconds(_multiNodeOptions.LeaseDurationSeconds);
  attempt.LeaseExpiresAtUtc = attempt.LeaseExpiresAtUtc.Value > candidateExpiry
      ? attempt.LeaseExpiresAtUtc.Value
      : candidateExpiry;
  attempt.LastHeartbeatAtUtc = utcNow;
  node.LastHeartbeatAtUtc = utcNow;
  node.Connectivity = NodeConnectivity.Online;
  ```
  With default settings (`HeartbeatIntervalSeconds = 15`, `LeaseDurationSeconds = 60`, `WatchdogIntervalSeconds = 15`), a failed node's task becomes **eligible for reassignment within ≤ 75 seconds** of its last heartbeat regardless of total prior render duration. Because renewals are monotonic, restarting the controller with a shorter `LeaseDurationSeconds` never prematurely invalidates an already-promised lease even if a heartbeat response is lost in transit.
- **Immediate heartbeat start:** Heartbeats start immediately after receiving a claim — covering scene download, extraction, Blender execution, and final frame/log uploads until `complete`.
- **No lease resurrection:** If `LeaseExpiresAtUtc <= utcNow`, `Status != Running`, or `ActiveAttemptId != attemptId`, the controller rejects the heartbeat with **`409 Conflict` (`lease_expired`)**.
- **Client-side self-fencing (`ClientSideLeaseGuard`):** The agent records `Stopwatch.GetTimestamp()` immediately **before sending** each claim or heartbeat (`requestSentAt`). On `200 OK`, it atomically updates the monotonic origin, the actually granted lease duration (`LeaseExpiresAtUtc - ServerUtcNow`), and any updated controller timing parameters (`SelfFenceSafetyMarginSeconds`, `HeartbeatIntervalSeconds`). An independent 250 ms in-memory watchdog (never blocked by hung HTTP sockets) terminates Blender strictly before controller lease expiry. Next heartbeat delays are dynamically computed from remaining safe lease time, and slow claims trigger an immediate confirmation heartbeat.
- **User cancellation:** Heartbeat replies `{ "shouldCancel": true, "reason": "UserRequested" }`; the agent terminates Blender and sends `complete` with `WasCancelled = true`.
- **Node host shutdown:** On graceful service stop, the agent stops Blender cleanly and sends `complete` with `WasHostShutdown = true` (bounded by a 5 s timeout). The controller marks the attempt `Interrupted` and requeues missing frames **without consuming retry budgets**.

### 8.2 Sequence Diagram

```mermaid
sequenceDiagram
    participant Node as RenderServer.NodeAgent
    participant Ctrl as Controller (/api/nodes)
    participant DB as SQLite (Queue)
    participant Store as Job Storage
    participant Blender as Blender CLI (on Node)

    Node->>Ctrl: POST /api/nodes/register (Capabilities, Version, Slots)
    Ctrl->>DB: Connectivity=Online (SchedulingMode preserved!)
    Ctrl-->>Node: 200 OK (NodeId, Heartbeat=15s, Lease=60s, SafetyMargin=5s)

    Node->>Ctrl: POST /api/nodes/{nodeId}/tasks/claim
    Ctrl->>DB: Atomic claim + LeaseExpiresAtUtc = UtcNow + 60s
    Ctrl-->>Node: 200 OK (AttemptId, LeaseToken, SceneSha256, PendingFrames, Timings)

    par Immediate Heartbeat Loop (from Claim through Complete)
        loop While attempt active
            Node->>Ctrl: POST /api/nodes/{nodeId}/attempts/{attemptId}/heartbeat (LeaseToken, Phase, Progress)
            Ctrl->>DB: Monotonic lease renewal; Node.LastHeartbeat = UtcNow
            Ctrl-->>Node: 200 OK ({ shouldCancel: false, leaseExpiresAtUtc, serverUtcNow, timings })
        end
    and Execution Flow (Download -> Render -> Fenced Upload -> Complete)
        alt Scene (ScenePackageSha256) not in local cache
            Node->>Ctrl: GET /api/nodes/jobs/{jobId}/scene (If-None-Match)
            Ctrl->>Store: Stream immutable package
            Ctrl-->>Node: 200 OK (Stream + X-Scene-Sha256)
            Node->>Node: Verify SHA-256 & materialize into canonical cache
        end

        Node->>Blender: Launch Blender (PendingFrames, policy-checked version & backend)

        loop Per rendered frame N
            Blender-->>Node: RenderServerPreview: frame=N
            Node->>Ctrl: POST /api/nodes/attempts/{attemptId}/frames/{N} (LeaseToken, Sha256, Stream)
            Ctrl->>Store: Stage -> verify PNG/EXR/Resolution/SHA-256 -> output/attempts/{attemptId}/{uploadId}/
            Ctrl->>DB: Transactional final fencing -> commit JobArtifact (Valid)
            Ctrl-->>Node: 200 OK (ArtifactId)
        end

        Blender-->>Node: ExitCode 0
        Node->>Ctrl: POST /api/nodes/attempts/{attemptId}/complete (LeaseToken, Result, Log)
        Ctrl->>DB: Finalize attempt & task, evaluate job status
        Ctrl-->>Node: 200 OK
    end
```

---

## 9. Node API Specification (`/api/nodes/**`)

When `Security:RequireHttps = true` (default in production), all endpoints strictly require **HTTPS** (unencrypted requests receive `426 Upgrade Required`; configurable to `false` only for local development/tests) plus a valid **`X-Node-Token`** (`NodeOnly` authorization policy). Client API keys (`X-Api-Key`) are rejected with `401`/`403`. Each `X-Node-Token` is bound to a single `NodeId` verified against every route and attempt.

**Shared slot budget (render and validation claims):** Because both render tasks and scene validations spawn Blender processes, both share the same atomic reservation lock and per-node slot budget:
```csharp
var occupiedSlots = activeRenderAttempts + activeValidationAttempts;
var canClaim = occupiedSlots < node.MaxConcurrentTasks;
```

| Method | Path | Purpose | Status Codes |
| :--- | :--- | :--- | :--- |
| `POST` | `/api/nodes/register` | Register/update node & capabilities; sets `Connectivity = Online`, preserves `SchedulingMode`. | `200`, `401`, `403`, `426` |
| `POST` | `/api/nodes/{nodeId}/heartbeat` | Idle liveness heartbeat (refreshes `LastHeartbeatAtUtc`, returns `SchedulingMode` and current timing parameters). | `200`, `401`, `403`, `404`, `426` |
| `POST` | `/api/nodes/{nodeId}/tasks/claim` | Atomically claim a matching render task (`Connectivity == Online && SchedulingMode == Enabled`, capability match, `occupiedSlots < MaxConcurrentTasks`, including `EnsureScenePackageAsync`). | `200`, `204`, `403`, `426` |
| `POST` | `/api/nodes/{nodeId}/attempts/{attemptId}/heartbeat` | Monotonic sliding lease renewal, progress/log tail, returns `shouldCancel`, `leaseExpiresAtUtc`, `serverUtcNow`, and current timings. Also refreshes `RenderNode.LastHeartbeatAtUtc`. | `200`, `409` |
| `GET` | `/api/nodes/jobs/{jobId}/scene` | Stream immutable distribution package (only with an active render or validation lease on `jobId`). Supports `If-None-Match` (`ScenePackageSha256`). | `200`, `304`, `403`, `404` |
| `POST` | `/api/nodes/attempts/{attemptId}/frames/{frame}` | Fenced multipart upload under unique `uploadId` (original + preview + `LeaseToken` + `Sha256`). Idempotent on identical attempt & hash (`200`), `409` on mismatch or expired lease. | `200`, `400`, `409` |
| `POST` | `/api/nodes/attempts/{attemptId}/complete` | Fenced completion report (`LeaseToken`, outcome, `WasHostShutdown`, `ExitCode`, `DeviceInfoJson`, log content). Idempotent on matching `(NodeId, AttemptId, LeaseToken)` and outcome (`200`), else `409`. | `200`, `409` |
| `POST` | `/api/nodes/{nodeId}/validations/claim` | Atomically claim a pending scene validation using the shared slot budget (`occupiedSlots < MaxConcurrentTasks`) and `EnsureScenePackageAsync`. | `200`, `204`, `403`, `426` |
| `POST` | `/api/nodes/{nodeId}/validations/{validationAttemptId}/heartbeat` | Monotonic sliding lease renewal for active remote validation; returns `shouldCancel` and current timings. Refreshes `RenderNode.LastHeartbeatAtUtc`. | `200`, `409` |
| `POST` | `/api/nodes/validations/{validationAttemptId}/complete` | Fenced remote validation completion (`LeaseToken`, `ScenePackageSha256`, `DetectedBlenderVersion`, `ResolvedBackend`, `SceneWidth`, `SceneHeight`, `MissingAssets`, `EffectiveSettingsJson`). Idempotent on matching `(NodeId, ValidationAttemptId, LeaseToken)` and outcome (`200`), else `409`. | `200`, `409` |

---

## 10. Controller Restart, Watchdog, Consistency & Scene Cache

### 10.1 Controller Restart (`ControllerBootstrapHostedService` / Startup Recovery)

Unlike single-node MVP, active remote attempts must **not** be aborted across a routine controller restart:

| State at Controller Restart | Mandatory Behavior |
| :--- | :--- |
| **Local render/validation attempt (`NodeId == null`)** | Mark `Interrupted` (local Blender process ended with the controller), clean up orphaned local work directories, and requeue pending frames/validation. |
| **Remote attempt (`NodeId != null`) with valid lease (`LeaseExpiresAtUtc > UtcNow`) and active job** | **Preserve as `Running`.** The node keeps rendering and resumes heartbeats once the controller returns. |
| **Remote attempt (`NodeId != null`) with expired lease (`LeaseExpiresAtUtc <= UtcNow`)** | Evaluate using the exact same priority order as `LeaseExpirationWorker` (Section 10.2): complete if all frames are valid, otherwise requeue missing frames/validation. |
| **Job in `Cancelling`** | Immediately finalize local and expired remote attempts as `Cancelled`; active remote attempts with valid leases receive `shouldCancel = true` on their next heartbeat (or finalize on expiry). Cancelled jobs are **never** reassigned. |
| **Unclaimed `Validating` job (`ActiveValidationAttemptId == null`)** | Re-expose persistently for local or remote validation (since the in-memory `JobValidationQueue` channel is volatile) and enforce `MaxValidationQueueWaitSeconds`. |
| **Unverified legacy artifacts (`IntegrityStatus == Unverified`)** | Validate globally across all job statuses against SHA-256 and image integrity before permitting downloads or reuse. |
| **Orphaned uploads, workdirs & superseded scene revisions** | Sweep before opening HTTP endpoints; verify migrated package SHA-256 before deleting any leftover legacy `scene/` directory. |

### 10.2 `LeaseExpirationWorker` (Controller, every 15 seconds)

- **Expired `RenderAttempt` rows (`Status == Running && LeaseExpiresAtUtc <= UtcNow`):**
  - Clears `Task.ActiveAttemptId` and evaluates expected frames against `Valid` `JobArtifacts` using **check-before-increment** (`MaxLeaseRecoveriesPerTask = N` allows exactly `N` recoveries):

    | Priority | Condition | Attempt Status | Task Status & Action |
    | :---: | :--- | :--- | :--- |
    | 1 | User cancellation requested (`Job.Status` is `Cancelling` or `Cancelled`) | `Cancelled` | **`Cancelled`** (finalize job if no active tasks remain) |
    | 2 | **All expected frames are `Valid`** *(e.g., node crashed right before `complete`)* | `Interrupted` *(audit trail)* | **`Completed`** (no `LeaseRecoveryCount` consumed; recalculate job status) |
    | 3 | Frames missing and `task.LeaseRecoveryCount < MaxLeaseRecoveriesPerTask` | `Interrupted` | `task.LeaseRecoveryCount++`, **`Queued`** (re-render only missing frames) |
    | 4 | Frames missing and `task.LeaseRecoveryCount >= MaxLeaseRecoveriesPerTask` | `Interrupted` | **`Failed`** (`"Maximum lease recoveries exceeded"`); recalculate job status |

  - **Manual task retry:** Resets both `task.RetryCount = 0` and **`task.LeaseRecoveryCount = 0`**.

- **Expired `RenderValidationAttempt` rows (`Status == Running && LeaseExpiresAtUtc <= UtcNow`):**
  - Clears `Job.ActiveValidationAttemptId` and marks the attempt `Interrupted` (or `Cancelled` if user-cancelled).
  - Applies the **exact same check-before-increment rule** (`MaxLeaseRecoveriesPerValidation = N` allows exactly `N` recoveries):
    - While `job.ValidationLeaseRecoveryCount < MaxLeaseRecoveriesPerValidation` (default `3`): increment counter, refresh `ValidationQueuedAtUtc`, keep job `Validating`.
    - **When exhausted:** Because no `RenderTask` rows exist yet, transition the job back to **`RenderJobStatus.Draft`** with diagnostics (`ValidationQueuedAtUtc = null`) so the user can re-enqueue via `POST /api/jobs/{id}/enqueue` (which resets `ValidationLeaseRecoveryCount = 0`).

- **Unclaimed `Validating` queue timeout & cancellation:**
  - If `Job.Status == Validating && ActiveValidationAttemptId == null` and `ValidationQueuedAtUtc + MaxValidationQueueWaitSeconds <= UtcNow` (default `300 s`), return the job to `Draft` with clear diagnostics.
  - User cancellation (`POST /api/jobs/{id}/cancel`) is explicitly supported during `Validating`.
- **Offline detection:** Marks `RenderNode.Connectivity = Offline` once `LastHeartbeatAtUtc < UtcNow - NodeOfflineThresholdSeconds` (default `45 s`) without altering `SchedulingMode`.

### 10.3 Blender Version and Cycles Backend Consistency Policies

| Setting | Default (v1-compatible) | Opt-in Relaxation (per Job) |
| :--- | :--- | :--- |
| **Blender Version** | **`Exact`** (exact version recorded during validation, e.g., `5.3.1`) | `AllowPatchDifference` (`5.3.x`, identical `Major.Minor`) |
| **Cycles Backend** | **`StrictSameBackend`** (all tasks use the validated backend, e.g., `OPTIX` or `CPU`) | `AllowPerNodeBackend` (under `ComputeDevice = Auto`, each executing node selects its best local backend) |

*Note:* Even under `Exact` + `StrictSameBackend`, differing GPU architectures or driver versions may introduce minor floating-point or denoiser variations; strict defaults guarantee that different backends or Blender versions are never mixed implicitly.

### 10.4 Local Scene Cache on Each Node

- **Content-addressed canonical storage:**
  - **Single `.blend` files (`SingleBlend`):** Stored canonically at `<NodeCacheDir>/<ScenePackageSha256>/scene.blend` regardless of original filename. When preparing an attempt workspace, the agent materializes `<AttemptWorkDir>/input/{originalSafeFileName}.blend`, allowing two jobs with identical bytes and different filenames (`product.blend` and `variant.blend`) to share one cache entry.
  - **`.zip` archives (`ZipArchive`):** Verified and extracted via `SafeZipExtractor` into `<NodeCacheDir>/<ScenePackageSha256>/extracted/`; `SceneEntryRelativePath` resolves relative to that directory.
- **Download deduplication:** Per-hash locking prevents concurrent slots (`MaxConcurrentTasks > 1`) from downloading the same package simultaneously.
- **Read-only cache + isolated attempt temp:** Cache directories are read-only during rendering; each attempt gets a fresh temporary workdir deleted immediately on completion.
- **LRU eviction:** Evicts least-recently-used unreferenced entries whenever cache size exceeds `MaxCacheSizeGb` or free disk drops below `MinFreeDiskSpaceGb`.

---

## 11. Security, Dashboard, and Operations

### Security
1. **Three-tier authentication:** Dashboard cookie (`DashboardCookie`), client API key (`X-Api-Key`, `ApiKeyOnly`), and node token (`X-Node-Token`, `rsn_` prefix, `NodeOnly`, bound to a single `NodeId`). Instant revocation without restart.
2. **HTTPS & certificate pinning:** Production enforces `Security:RequireHttps = true` on all `/api/nodes/**` endpoints (`426 Upgrade Required` over plain HTTP; disableable only for local development/tests). `NodeAgent` supports standard CA certificates as well as optional SHA-256 certificate thumbprint pinning (`TrustedCertificateThumbprint`) for simple LAN setups.
3. **Process isolation on nodes:** Windows nodes use `ManagedBlenderProcess` (optional dedicated restricted account, restricted access token, mandatory Windows Job Object, `--disable-autoexec`); Linux nodes run under an unprivileged user with `systemd` hardening and process-group termination.

### Dashboard (`/nodes`) & Client API
- **`/nodes` page:** Live fleet view displaying `Connectivity` and `SchedulingMode` separately, Blender profiles, GPUs/backends, slot usage, active job/frame, and actions (**Drain**, **Resume**, **Disable**, **Revoke/Rotate Token**, **Add Node**).
- **Job/Task view:** Displays the executing node (`NodeNameSnapshot`) and resolved backend per attempt.
- **Client API:** `GET /api/system/nodes` (with `X-Api-Key`) and node counts in `GET /api/system/status`.

---

## 12. Implementation Phases and Acceptance Test Matrix

| Phase | Scope | Core Deliverables |
| :--- | :--- | :--- |
| **Phase 1: Decoupling, Data Model & Fenced Storage** | Extract `RenderServer.Execution`; separate controller services from `InProcessRenderWorker` (`ControllerBootstrapHostedService`, `IBlenderProfileCatalog`, `/health/ready`); migrate `RenderNode`, `RenderValidationAttempt`, and lease fields (with mandatory WAL backup); immutable scene packages (`EnsureScenePackageAsync` across all job states); fenced upload-unique artifact paths (`output/attempts/{attemptId}/{uploadId}/`); `LeaseExpirationWorker`; controller-restart recovery. | Existing tests stay green; migration, WAL backup, fenced storage, and Controller-Only bootstrap verified by automated tests. |
| **Phase 2: Node API, Fenced Validation & Auth** | `NodeOnly` authentication (`X-Node-Token`, live revocation); all `/api/nodes/**` routes; strict consistency defaults (`Exact` + `StrictSameBackend`). | Full job lifecycle on a **Controller without local Blender** against HTTP nodes; fencing, idempotency, and lease edge cases verified. |
| **Phase 3: `RenderServer.NodeAgent`** | Standalone worker host (Windows Service & Linux `systemd`), immediate heartbeat loop, client-side lease guard & watchdog, canonical SHA-256 scene cache with LRU cleanup, upload retries, graceful host shutdown (`WasHostShutdown = true`). | End-to-end integration tests with **2 concurrent `NodeAgent` instances** against 1 controller (including real Blender CLI rendering). |
| **Phase 4: Dashboard, HTTPS & Rollout** | `/nodes` management UI, node display in job/task details, `GET /api/system/nodes`, LAN HTTPS configuration & service templates. | Practical LAN test across multiple physical machines with GPU rendering, drain mode, and service hosting. |

### Mandatory Acceptance Test Matrix (Automated Integration Tests)

All 19 scenarios are enforced as permanent automated regression tests:

| # | Test Scenario | Phase | Expected Outcome |
| :---: | :--- | :---: | :--- |
| 1 | **Lease expires during frame upload** | 1 / 2 | Stale attempt receives `409 Conflict`; neither DB nor disk adopts the stale image; newly authorized attempt publishes cleanly. |
| 2 | **Two nodes submit different images for the same frame** | 1 / 2 | Only the authorized attempt (`AttemptId` + `LeaseToken`) is published and registered; filesystem overwrites are impossible. |
| 3 | **Upload or complete succeeds, HTTP response is lost (retry)** | 2 | Retried frame upload from same attempt (fresh `uploadId`) with identical `SHA-256` avoids `File.Move` collision, returns the same `ArtifactId` (`200 OK`), and cleans up the duplicate; differing `SHA-256` returns `409 Conflict`. Retried `complete` with matching outcome returns `200 OK`. |
| 4 | **Node fails after 1 hour of rendering (lease math)** | 1 / 2 | `LeaseExpiresAtUtc` never grows cumulatively; watchdog releases the task for reassignment within **≤ 75 seconds** of the last heartbeat under default settings (`60 s` lease + `15 s` watchdog). |
| 5 | **Scene download takes 5 minutes (simulated)** | 2 / 3 | Immediate post-claim heartbeats keep the lease valid throughout and continuously refresh `RenderNode.LastHeartbeatAtUtc`. |
| 6 | **Controller restarts during active remote rendering or validation** | 1 / 2 | Local attempts become `Interrupted`; remote attempts with valid leases remain `Running` and deliver frames after restart; expired remote attempts are reassigned; unclaimed `Validating` jobs resume. |
| 7 | **User cancels during a network outage** | 2 / 3 | Job stays `Cancelling`/`Cancelled`; expired remote attempts finalize as `Cancelled` and the job is **never** reassigned. |
| 8 | **Two concurrent claims for one task or on a 1-slot node** | 1 / 2 | Atomic SQLite transaction awards the task exactly once (`204 No Content` for the second); concurrent render + validation claims on a 1-slot node occupy at most 1 slot (`occupiedSlots < MaxConcurrentTasks`). |
| 9 | **Controller running completely without Blender installed** | 1 / 2 | Controller starts with `/health/ready = 200`, accepts job creation via remote profiles, delegates fenced validation, and completes the entire job via remote nodes through ZIP download. |
| 10 | **Node restarts while `Draining` or `Disabled`** | 1 / 2 | Re-registration sets `Connectivity = Online` while preserving `SchedulingMode = Draining` / `Disabled`; no new tasks are assigned. |
| 11 | **Automatic WAL backup before migration & `EnsureScenePackageAsync`** | 1 | A `PRAGMA integrity_check`-verified backup including uncheckpointed WAL pages is created prior to pending EF Core migrations; legacy v1 jobs across all states (`Draft`, `Validating`, `Queued`, `Running`, `Failed`, single `.blend` with original filename, and extracted `.zip`) migrate consistently. |
| 12 | **Two concurrent `NodeAgent` instances + hard node crash + scene cache** | 3 | Frames render distributed across both nodes; each node downloads the immutable package once (SHA-256 cache); killing Node 1 mid-chunk seamlessly hands remaining frames to Node 2; Node 1 self-terminates Blender strictly before lease expiry on sustained network loss. |
| 13 | **Validation lease budget exhausted** | 1 / 2 | Once `ValidationLeaseRecoveryCount >= MaxLeaseRecoveriesPerValidation`, the job returns cleanly to `Draft` with diagnostics (not an unretryable `Failed`) and can be re-enqueued via `POST /api/jobs/{id}/enqueue`. |
| 14 | **Retention cleanup runs during active frame publishing** | 1 / 2 | An in-flight upload between `File.Move` and DB commit is protected by `ActiveUploadRegistry`; concurrent `RetentionCleanupWorker` leaves the file untouched and DB commit references an intact file. |
| 15 | **Node crashes after uploading final frame before `complete` (even with exhausted budget)** | 1 / 2 | When all expected frames are already registered as `Valid`, the watchdog marks the attempt `Interrupted` and completes the task as `Completed`. |
| 16 | **Identical `.blend` contents with different filenames in node cache** | 3 | Job A (`product.blend`) and Job B (`variant.blend`) sharing the same SHA-256 reuse one canonical cache entry (`cache/<sha256>/scene.blend`) and both render cleanly with their expected filename in their isolated attempt workspaces. |
| 17 | **No available node before validation claim (wait timeout & cancel in `Validating`)** | 1 / 2 | If the last matching node goes offline before validation claim, the job returns to `Draft` after `MaxValidationQueueWaitSeconds`; alternatively, user cancellation in `Validating` finalizes cleanly as `Cancelled`. |
| 18 | **Connection drops after successful DB commit on frame upload** | 1 / 2 | Error handling never deletes committed files; on ambiguous commit outcome it re-checks SQLite before deleting. The artifact remains intact and retries idempotently return the same `ArtifactId`. |
| 19 | **Lease budget parity (`Max = 1` and `Max = 3`) & manual task retry** | 1 / 2 | Identical recovery counts for rendering and validation (`Max = 1` → exactly `1` recovery; `Max = 3` → exactly `3` recoveries); manual task retry resets both `RetryCount` and `LeaseRecoveryCount` to `0`. |
