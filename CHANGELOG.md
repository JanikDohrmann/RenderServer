# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Fixed

- Normalized path separators in `BlenderProcessRunner.TryExtractFrameNumberFromPath` so Windows-style frame paths parse reliably on Linux/Ubuntu runners.

## [1.2.5] - 2026-12-27

### Changed

- Made the `JobDetail.razor` rendered frames gallery pagination dynamically fill **2 full rows** regardless of viewport width (`2 × computed CSS grid columns` via `ResizeObserver` in `upload.js`), preserving the first visible frame when resizing the browser window instead of fixing pagination to 10 frames.

## [1.2.4] - 2026-12-27

### Fixed

- **Immediate Per-Frame Live Publishing & EXR Preview Generation in Blender 5.x:**
  - Switched `render_override.py` from `bpy.app.handlers.render_post` (which fired *before* Blender wrote the frame to disk and silently aborted in headless Blender 5.3 when `Render Result` was unavailable) to `bpy.app.handlers.render_write` (which fires directly *after* the frame file is written) with direct fallback loading of the saved EXR/PNG file to generate AgX/Filmic color-managed 8-bit PNG previews and emit stdout readiness markers reliably.
  - Updated `BlenderProcessRunner` to publish each completed frame immediately on both `RenderServerPreview`/`RenderServerPreviewError` and Blender's own `Saved:` / next-frame (`Fra:`) transitions so finished frames inside multi-frame chunks are uploaded and persisted right away instead of being held until process exit.

### Changed

- Increased default `MultiNode:LeaseDurationSeconds` from `60` to `120` seconds (with `SelfFenceSafetyMarginSeconds = 10` and `NodeOfflineThresholdSeconds = 60`) so active remote nodes survive routine controller updates and restarts cleanly without losing their lease.

## [1.2.3] - 2026-12-27

### Added

- Added client-side pagination to `JobDetail.razor`:
  - **Rendered Frames gallery:** paginated at **10 frames per page** in a **2-row × 5-column** grid (`.gallery` responsive layout in `app.css`) with top and bottom page navigation controls.
  - **Tasks & Attempts table:** paginated at **50 tasks per page** with top and bottom page navigation controls and automatic page clamping during live updates.

## [1.2.2] - 2026-12-23

### Added

- Exposed multi-node `BackendConsistencyPolicy` (`StrictSameBackend` vs. `AllowPerNodeBackend`, e.g. mixed HIP GPU + CPU rendering) and `BlenderVersionMatchPolicy` (`Exact` vs. `AllowPatchDifference`) selectors in `CreateJob.razor`.
- Displayed each registered node's reported `AgentVersion` (`vX.Y.Z`) on `/nodes`.

### Fixed

- Resolved `NodeAgentOptions.AgentVersion` dynamically from assembly metadata instead of a hardcoded `"1.0.0"` string so `/nodes` accurately reflects each node's installed version.

## [1.2.1] - 2026-12-23

### Changed

- Replaced the fixed 120-minute per-task timeout default (`Blender:TaskTimeoutMinutes`) with per-frame timeout scaling (`Blender:PerFrameTimeoutMinutes = 360`, `TaskTimeoutMinutes = 0`) paired with the existing 30-minute stall watchdog (`StallTimeoutMinutes`), preventing healthy multi-frame CPU render chunks from being killed mid-frame after 2 hours while still aborting genuinely hung Blender processes.

## [1.2.0] - 2026-12-23

### Added

- **Live Queue Prioritization (`Create` & `Update`):**
  - Added `PUT /api/jobs/{id}/priority` (`UpdateJobPriorityRequest`, `-100` to `+100`) and `IJobService.UpdateJobPriorityAsync` with audit `JobEvent` logging and live `StatusChanged` broadcast for jobs in `Draft`, `Uploading`, `Validating`, `Queued`, `Running`, or `Failed` states.
  - Added quick priority presets (`Niedrig -50`, `Normal 0`, `Hoch +50`, `Dringend +100`) to `CreateJob.razor`, inline queue reordering controls (`⬆` Move to Top, `+10`/`-10`, preset dropdown) and color-coded priority badges to `Home.razor`, and an inline priority editor bar to `JobDetail.razor`.

## [1.1.0] - 2026-12-23

### Added

- **Worker Time Windows, Runtime Disable & Soft/Hard Cutoff (`Controller` + `Remote Nodes`):**
  - Added weekly local-timezone render schedules (`WorkerScheduleEvaluator`) supporting weekday selections, overnight wrap-around windows (e.g. `19:00–07:00`), full-day windows (`00:00–24:00`), and DST-safe next-transition calculation.
  - Added persistent `LocalWorkerSettings` table and `RenderNodes.ScheduleJson` column via EF Core migration `20261223140000_AddWorkerSchedulingAndTimeWindows`, enabling runtime `Enabled` / `Draining` / `Disabled` control and scheduling for the local controller worker without restarts.
  - Added configurable `SoftStop` (finish active frame, then pause) and `HardStop` (immediately interrupt active local or remote attempts and re-queue frames cleanly without consuming `LeaseRecoveryCount` or `RetryCount`) cutoff policies.
  - Protected waiting `Validating` jobs from `MaxValidationQueueWaitSeconds` timeouts while all configured local and online remote workers are intentionally paused by schedule or disabled, and automatically re-enqueued waiting validations when a worker becomes active again.
  - Added REST API endpoints (`/api/system/local-worker`, `/api/system/local-worker/scheduling`, `/api/system/local-worker/schedule`, `/api/system/nodes/{nodeId}/scheduling`, `/api/system/nodes/{nodeId}/schedule`) and a full schedule editor with quick presets on `/nodes`.

## [1.0.2] - 2026-12-23

### Added

- Allowed manual retry of individual or all `Failed` tasks while a multi-node job is still `Running` or `Queued` (`JobService.RetryJobAsync`, `SqliteRenderTaskQueue.RequeueFailedTasksAsync`, and `JobDetail.razor`), keeping active sibling tasks untouched and preserving `Running` job state atomically under `_reservationLock`.
- Added rich single-line timestamped console progress logging to `RenderServer.NodeAgent` covering startup configuration, detected Blender profiles/backends, idle waiting status, task/validation claiming, cache hit/miss, live scene download progress (MB, %, MB/s), SHA-256 verification and ZIP extraction timing, Blender launch, throttled live sample/frame progress, frame upload status, and completion summaries.

### Fixed

- Replaced 4 KiB default `SHA256.HashDataAsync(Stream)` reads with 1 MiB sequential `IncrementalHash` streaming in `LocalJobStorage`, `NodeSceneCache`, and `NodeControllerClient` to prevent multi-GB `.blend` verification and frame uploads from stalling under heavy local CPU load.

## [1.0.1] - 2026-12-23

### Added

- **Live Multi-Worker Dashboard Visualization:**
  - Added per-worker live progress cards (`ActiveAttemptSummaryDto`) to the main dashboard (`Home.razor`) and job detail view (`JobDetail.razor`) showing each active local and remote worker (`Local` vs. `Remote` badge), current frame, live sample progress bar, and combined multi-worker job progress.
  - Persisted latest per-attempt sample progress snapshots in `IRenderProgressReporter` so live worker progress stays visible across page reloads and navigation.

### Changed

- Unified the default Blender profile key in `RenderServer.NodeAgent/appsettings.json` to `"5.3"` so it matches `RenderServer.Web/appsettings.json` out of the box.

### Fixed

- **Large OpenEXR Header Validation:** Rewrote `ImageHeaderInspector.InspectExrFullAsync` to stream OpenEXR header attributes directly from disk (supporting arbitrarily large metadata/Cryptomatte/preview attributes, multi-part EXR headers, and OpenEXR 3.4 HTJ2K compressions) instead of capping header reads at 128 KiB, which previously caused valid Blender 5.3 production EXR frames to be rejected with `OpenEXR-Headerattribut abgeschnitten.`.
- **Windows Scene Cache Commit Resilience:** Shortened `NodeSceneCache` staging directory names (`.tmp_<8hex>`), added escalating retry backoff on `Directory.Move` when Windows Defender or Windows Search Indexer briefly holds file handles, added a safe copy-then-`.ready`-commit fallback, and added automatic cleanup of stale `.tmp_*` directories.
- **Dashboard Progress Bar Locale Bug:** Formatted CSS progress bar widths using `CultureInfo.InvariantCulture` in `Home.razor` and `JobDetail.razor` so non-English locales (e.g., `de-DE` decimal commas like `width:4,5%`) no longer cause progress bars to render at 100% width.

## [1.0.0] - 2026-12-23

### Added

- **Core Single- & Multi-Node Architecture (.NET 10 `.slnx`):**
  - 9-project solution (`Contracts`, `Domain`, `Application`, `Execution`, `Infrastructure`, `Web`, `NodeAgent`, `UnitTests`, `IntegrationTests`) with centralized package management (`Directory.Packages.props`) and shared analyzer/build settings (`Directory.Build.props`).
  - Reusable `RenderServer.Execution` library decoupling Blender process execution, profile probing, output parsing, ZIP extraction, `.blend` header validation, and PNG/EXR image inspection from EF Core and SQLite.
- **Controller & REST / Node APIs (`RenderServer.Web`):**
  - Client REST API (`/api/jobs/**`, `/api/system/**`) protected by individually revocable `X-Api-Key` tokens, Server-Sent Events (`/api/jobs/{id}/events`), streaming scene uploads (`.blend` / `.zip`), single-frame and streaming ZIP downloads, and health endpoints (`/health/live`, `/health/ready`).
  - Publicly accessible interactive OpenAPI / Scalar documentation at `/docs` and `/openapi/v1.json`.
  - Multi-node pull-based Node API (`/api/nodes/**`) protected by `NodeOnly` (`X-Node-Token`, `rsn_` prefix) with atomic render and validation task claiming, shared per-node slot budgets, sliding monotonic lease renewal, fenced multipart frame uploads, and idempotent completion.
  - Controller-only deployment mode (`MultiNode:EnableLocalRenderWorker = false`) allowing the controller to run without any local Blender installation by resolving remote node profiles via `IBlenderProfileCatalog`.
- **Standalone Distributed Worker (`RenderServer.NodeAgent`):**
  - Cross-platform Windows Service / Linux `systemd` worker agent communicating exclusively over HTTPS.
  - Independent in-memory client-side lease watchdog with monotonic send-timestamp tracking, dynamic first-heartbeat scheduling, and live adoption of updated controller timing parameters (`LeaseDurationSeconds`, `HeartbeatIntervalSeconds`, `SelfFenceSafetyMarginSeconds`).
  - Content-addressed canonical LRU scene cache (`cache/<sha256>/scene.blend` and verified ZIP extraction) with download deduplication and per-attempt isolated working directories.
- **Blazor Interactive Server Dashboard:**
  - Team cookie-authenticated dashboard with live queue monitoring, job creation with streaming drag-and-drop uploads, job detail view with EXR/PNG preview gallery, filterable Blender logs, manual per-task retries, system status page, and `/nodes` fleet management (separate connectivity vs. scheduling mode, drain/resume/disable, and node token onboarding).
  - Local start time, end time, and duration display for historical jobs and individual tasks (with UTC tooltips).
- **Persistence, Integrity & Recovery:**
  - SQLite persistence with EF Core 10 (`WAL`, `busy_timeout`, `foreign_keys=ON`), explicit migrations, and mandatory verified native SQLite `BackupDatabase()` + `PRAGMA integrity_check` before every pending migration with backup rotation.
  - Persistent `ArtifactIntegrityStatus` (`Valid`, `Unverified`, `QuarantinePending`, `Quarantined`, `Missing`, `Corrupted`) enforced across downloads, ZIP exports, progress reporting, retries, and startup recovery.
  - Immutable per-attempt and per-upload artifact paths (`output/attempts/{attemptId}/{uploadId}/...`) with `ActiveUploadRegistry` orphan-cleanup protection and two-phase scene revision commits.
- **Blender 4.x & 5.x Integration:**
  - Versioned `render_override.py` supporting both Blender 4.x and 5.x compositor APIs, Cycles backend selection (`Auto`, `GPU`, `OPTIX`, `CUDA`, `HIP`, `ONEAPI`, `CPU`), color-managed PNG preview generation for OpenEXR frames, and strict version/backend consistency policies (`Exact` and `StrictSameBackend` by default, with opt-in `AllowPatchDifference` and `AllowPerNodeBackend`).
- **CI/CD & Testing:**
  - 87 automated unit and integration tests (43 unit + 44 integration), including multi-node fencing, lease recovery, legacy migration, crash recovery, EF Core model drift detection, and real Blender CLI rendering.
  - GitHub Actions workflows for cross-platform CI (`windows-latest` and `ubuntu-latest` with NuGet vulnerability auditing and `-warnaserror`), self-contained Windows/Linux release packaging (`SHA256SUMS.txt` + GitHub Releases), scheduled/manual Blender E2E smoke tests, and grouped `.NET 10`-pinned Dependabot updates.

### Changed

- Updated default relative storage and secret paths (`data/jobs`, `data/renderserver.db`, `secrets/auth.json`, `secrets/dp-keys`, `secrets/node-token.dat`) to forward slashes for cross-platform Windows and Linux compatibility.
- Eliminated redundant permanent `scene/` working copies for newly uploaded and migrated jobs so local hybrid execution materializes strictly from verified immutable distribution packages (`package/rev_{n}/...`).
- Enforced `MultiNodeOptions` timing ratio validation on startup (`ValidateOnStart()`).

### Fixed

- Distinguished graceful host shutdown from user cancellation so service restarts mark running attempts as `Interrupted` and requeue pending frames instead of permanently cancelling jobs.
- Prevented delayed post-commit cleanups, failed re-uploads, or stale legacy migrations from deleting or overwriting newer scene revisions or checksums.
- Prevented server-side lease renewals (heartbeats and frame uploads) from pulling back already-promised `LeaseExpiresAtUtc` timestamps after controller restarts with shorter lease settings.
- Verified migrated package SHA-256 checksums before removing legacy `scene/` directories during startup recovery, and treated missing legacy migration sources as job-scoped integrity failures rather than HTTP 404 blockers.
- Cleaned up orphaned local validation working directories (`validation/{attemptId}`) and superseded package revisions during startup recovery.
- Fixed quota error size formatting (`:F2`) and dashboard upload size display.
- Made the locked-file quarantine integration test cross-platform for Linux POSIX `rename()` semantics.

### Security

- Enforced instant live reload and revocation of API keys (`X-Api-Key`) and node tokens (`X-Node-Token`) across separate CLI and running server processes.
- Added dedicated Windows Blender execution account support with DPAPI-encrypted password storage (`CurrentUser` / `LocalMachine`), restricted process tokens (`CreateRestrictedToken`), mandatory Windows Job Object assignment (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), sanitized environment variables, and `--disable-autoexec`.
- Enforced full PNG (including CRC-32) and OpenEXR header/integrity validation, strict ZIP path traversal / symlink / ADS / reserved-name rejection, and live disk-quota tracking with concurrent reservations.
- Added optional TLS certificate SHA-256 thumbprint pinning in `RenderServer.NodeAgent` and protected local token storage (DPAPI on Windows, `chmod 600` on Linux).
- Upgraded NuGet packages to resolve known security advisories and enabled `NuGetAudit` (`moderate` and above) in CI.

[Unreleased]: https://github.com/JanikDohrmann/RenderServer/compare/v1.2.5...HEAD
[1.2.5]: https://github.com/JanikDohrmann/RenderServer/compare/v1.2.4...v1.2.5
[1.2.4]: https://github.com/JanikDohrmann/RenderServer/compare/v1.2.3...v1.2.4
[1.2.3]: https://github.com/JanikDohrmann/RenderServer/compare/v1.2.2...v1.2.3
[1.2.2]: https://github.com/JanikDohrmann/RenderServer/compare/v1.2.1...v1.2.2
[1.2.1]: https://github.com/JanikDohrmann/RenderServer/compare/v1.2.0...v1.2.1
[1.2.0]: https://github.com/JanikDohrmann/RenderServer/compare/v1.1.0...v1.2.0
[1.1.0]: https://github.com/JanikDohrmann/RenderServer/compare/v1.0.2...v1.1.0
[1.0.2]: https://github.com/JanikDohrmann/RenderServer/compare/v1.0.1...v1.0.2
[1.0.1]: https://github.com/JanikDohrmann/RenderServer/compare/v1.0.0...v1.0.1
[1.0.0]: https://github.com/JanikDohrmann/RenderServer/releases/tag/v1.0.0
