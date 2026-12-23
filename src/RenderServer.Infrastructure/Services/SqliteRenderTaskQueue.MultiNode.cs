using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Services;
using RenderServer.Contracts.Events;
using RenderServer.Contracts.Nodes;
using RenderServer.Domain.Entities;
using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;
using RenderServer.Domain.Planning;
using RenderServer.Domain.Scheduling;
using RenderServer.Infrastructure.Persistence;

namespace RenderServer.Infrastructure.Services;

public sealed partial class SqliteRenderTaskQueue
{
    public async Task EnsureScenePackageAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
            ?? throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");

        await EnsureScenePackageInternalAsync(db, job, cancellationToken);
    }

    private async Task EnsureScenePackageInternalAsync(
        RenderServerDbContext db,
        RenderJob job,
        CancellationToken cancellationToken)
    {
        if (job.ScenePackageType == ScenePackageType.None)
        {
            throw new DomainValidationException($"Job '{job.Id}' besitzt kein Szenenpaket.");
        }

        if (!string.IsNullOrWhiteSpace(job.ScenePackageSha256))
        {
            if (string.IsNullOrWhiteSpace(job.ScenePackageRelativePath))
            {
                throw new DomainConflictException(
                    $"Integritätsfehler: Für Job '{job.Id}' (Revision {job.SceneRevision}) ist eine SHA-256-Prüfsumme registriert, aber kein Paketpfad vorhanden.");
            }

            // Verify the registered immutable package strictly matches its stored SHA-256.
            // NEVER overwrite an existing registered hash!
            StoredScenePackageInfo pkgCheck;
            try
            {
                pkgCheck = await _storage.EnsureImmutableScenePackageAsync(
                    job.StorageDirectory,
                    job.ScenePackageType,
                    Math.Max(1, job.SceneRevision),
                    job.ScenePackageRelativePath,
                    job.SceneEntryRelativePath,
                    cancellationToken);
            }
            catch (DomainNotFoundException ex)
            {
                _logger.LogError(ex, "Integritätsfehler: Registriertes Szenenpaket für Job {JobId} fehlt auf dem Datenträger.", job.Id);
                throw new DomainConflictException(
                    $"Integritätsfehler: Das registrierte Szenenpaket für Job '{job.Id}' (Revision {job.SceneRevision}) fehlt auf dem Datenträger.");
            }

            if (!string.Equals(pkgCheck.PackageSha256, job.ScenePackageSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(pkgCheck.PackageRelativePath, job.ScenePackageRelativePath, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogError(
                    "Integritätsfehler: Szenenpaket für Job {JobId} (Revision {Rev}) wurde verändert (erwartet: {Expected}, tatsächlich: {Actual}). Ausführung blockiert.",
                    job.Id, job.SceneRevision, job.ScenePackageSha256, pkgCheck.PackageSha256);

                throw new DomainConflictException(
                    $"Integritätsfehler: Das Szenenpaket für Job '{job.Id}' (Revision {job.SceneRevision}) weicht von der registrierten SHA-256-Prüfsumme ab.");
            }

            return;
        }

        // First-time migration of a legacy v1 job that had no registered ScenePackageSha256 yet.
        // Snapshot the original revision/package state BEFORE disk migration so a stale migration
        // can NEVER overwrite a newer concurrent upload.
        var originalSceneRevision = job.SceneRevision;
        var originalPackageType = job.ScenePackageType;
        var originalPackageRelativePath = job.ScenePackageRelativePath;
        var originalEntryPath = job.SceneEntryRelativePath;
        var originalStatus = job.Status;

        StoredScenePackageInfo migrated;
        try
        {
            migrated = await _storage.EnsureImmutableScenePackageAsync(
                job.StorageDirectory,
                job.ScenePackageType,
                Math.Max(1, job.SceneRevision),
                job.ScenePackageRelativePath,
                job.SceneEntryRelativePath,
                cancellationToken);
        }
        catch (Exception ex) when (ex is DomainNotFoundException or FileNotFoundException or DirectoryNotFoundException)
        {
            _logger.LogError(ex, "Integritätsfehler bei Bestandsmigration für Job {JobId}: Ursprüngliche Szenendaten fehlen.", job.Id);
            throw new DomainConflictException(
                $"Integritätsfehler: Die ursprünglichen Szenendaten für die Bestandsmigration von Job '{job.Id}' fehlen auf dem Datenträger ({ex.Message}).");
        }

        // Coordinate DB commit and legacy cleanup with concurrent uploads using the shared per-job scene lock,
        // and verify atomically that the job's original revision/package state is STILL unchanged!
        using (await _lifecycleCoordinator.AcquireJobSceneLockAsync(job.Id, cancellationToken))
        {
            await using var commitDb = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var effectiveEntry = string.IsNullOrWhiteSpace(originalEntryPath)
                ? migrated.SceneEntryRelativePath
                : originalEntryPath;

            var affected = await commitDb.Jobs
                .Where(j => j.Id == job.Id
                    && j.SceneRevision == originalSceneRevision
                    && j.ScenePackageType == originalPackageType
                    && j.ScenePackageSha256 == null
                    && j.ScenePackageRelativePath == originalPackageRelativePath
                    && j.Status == originalStatus
                    && j.Status != RenderJobStatus.Uploading)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.SceneRevision, migrated.SceneRevision)
                    .SetProperty(j => j.ScenePackageRelativePath, migrated.PackageRelativePath)
                    .SetProperty(j => j.ScenePackageSha256, migrated.PackageSha256)
                    .SetProperty(j => j.ScenePackageSizeBytes, migrated.PackageSizeBytes)
                    .SetProperty(j => j.SceneEntryRelativePath, effectiveEntry),
                    cancellationToken);

            if (affected == 0)
            {
                _logger.LogWarning(
                    "Verspätete Bestandsmigration für Job {JobId} verworfen, da sich Revisions- oder Paketstatus zwischenzeitlich geändert hat.",
                    job.Id);
                throw new DomainConflictException(
                    $"Bestandsmigration für Job '{job.Id}' abgebrochen, da die Szene zwischenzeitlich aktualisiert oder verändert wurde.");
            }

            job.SceneRevision = migrated.SceneRevision;
            job.ScenePackageRelativePath = migrated.PackageRelativePath;
            job.ScenePackageSha256 = migrated.PackageSha256;
            job.ScenePackageSizeBytes = migrated.PackageSizeBytes;
            job.SceneEntryRelativePath = effectiveEntry;

            // Once the migrated immutable package & SHA-256 are durably persisted in SQLite,
            // purge the redundant legacy scene/ directory so local execution does not hold 3 copies!
            try
            {
                await _storage.CommitSceneRevisionAsync(
                    job.StorageDirectory,
                    migrated.SceneRevision,
                    removeLegacySceneTree: true,
                    CancellationToken.None);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx,
                    "Legacy-Szenenverzeichnis für migrierten Job {JobId} konnte nach Paketmigration nicht vollständig bereinigt werden.",
                    job.Id);
            }
        }
    }

    public async Task<bool> TryClaimLocalValidationAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        NodeCapabilitiesDto? localCaps = null;
        if (_localProfileResolver is not null)
        {
            var localProfiles = await _localProfileResolver.GetProfilesAsync(forceRefresh: false, cancellationToken);
            localCaps = new NodeCapabilitiesDto(
                localProfiles
                    .Where(p => p.IsAvailable && !string.IsNullOrWhiteSpace(p.DetectedVersion))
                    .Select(p => new NodeProfileCapabilityDto(p.Key, p.DisplayName, p.DetectedVersion, p.AvailableBackends, p.Devices))
                    .ToList(),
                []);
        }

        // Pre-check outside global reservation lock and verify/ensure immutable scene package!
        int expectedRevision;
        await using (var preDb = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            if (!await IsLocalWorkerAllowedAsync(preDb, DateTime.UtcNow, cancellationToken))
            {
                return false;
            }

            var snap = await preDb.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
            if (snap is null || snap.Status != RenderJobStatus.Validating || snap.ActiveValidationAttemptId.HasValue)
            {
                return false;
            }

            if (localCaps is not null && !CapabilityMatcher.CanNodeValidateJob(localCaps, snap))
            {
                return false;
            }

            expectedRevision = snap.SceneRevision;
        }

        try
        {
            await EnsureScenePackageAsync(jobId, cancellationToken);
        }
        catch (DomainConflictException ex)
        {
            await _reservationLock.WaitAsync(cancellationToken);
            try
            {
                await using var failDb = await _dbFactory.CreateDbContextAsync(cancellationToken);
                await using var failTx = await failDb.Database.BeginTransactionAsync(cancellationToken);
                var j = await failDb.Jobs.FirstOrDefaultAsync(
                    x => x.Id == jobId
                         && x.Status == RenderJobStatus.Validating
                         && x.ActiveValidationAttemptId == null
                         && x.SceneRevision == expectedRevision,
                    cancellationToken);
                if (j is not null)
                {
                    ReturnValidatingJobToDraftLocked(failDb, j, ex.Message, DateTime.UtcNow);
                    await failDb.SaveChangesAsync(cancellationToken);
                    await failTx.CommitAsync(cancellationToken);
                }
                else
                {
                    await failTx.RollbackAsync(cancellationToken);
                }
            }
            finally
            {
                _reservationLock.Release();
            }

            return false;
        }

        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

            if (!await IsLocalWorkerAllowedAsync(db, DateTime.UtcNow, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return false;
            }

            var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
            if (job is null ||
                job.Status != RenderJobStatus.Validating ||
                job.ActiveValidationAttemptId.HasValue ||
                (expectedRevision > 0 && job.SceneRevision != expectedRevision))
            {
                await tx.RollbackAsync(cancellationToken);
                return false;
            }

            if (localCaps is not null && !CapabilityMatcher.CanNodeValidateJob(localCaps, job))
            {
                await tx.RollbackAsync(cancellationToken);
                return false;
            }

            var now = DateTime.UtcNow;
            var valAttempt = new RenderValidationAttempt
            {
                Id = Guid.NewGuid(),
                JobId = job.Id,
                SceneRevision = Math.Max(1, job.SceneRevision),
                ScenePackageSha256 = job.ScenePackageSha256 ?? string.Empty,
                NodeId = null,
                NodeNameSnapshot = "LocalController",
                LeaseToken = Guid.NewGuid(),
                LeaseExpiresAtUtc = null,
                LastHeartbeatAtUtc = now,
                Status = RenderAttemptStatus.Running,
                StartedAtUtc = now
            };

            db.ValidationAttempts.Add(valAttempt);
            job.ActiveValidationAttemptId = valAttempt.Id;
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return true;
        }
        finally
        {
            _reservationLock.Release();
        }
    }

    public async Task<ClaimedRemoteRenderTaskDto?> ClaimNextRemoteRenderTaskAsync(
        Guid nodeId,
        CancellationToken cancellationToken = default)
    {
        // Step 1: Discover node & eligible candidates WITHOUT holding the global _reservationLock!
        NodeCapabilitiesDto nodeCaps;
        List<(Guid TaskId, Guid JobId, int SceneRevision)> eligibleCandidates;

        await using (var readDb = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var readNow = DateTime.UtcNow;
            var node = await readDb.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken);
            if (node is null)
            {
                throw new DomainNotFoundException($"Render-Node '{nodeId}' wurde nicht gefunden.");
            }

            node.Connectivity = NodeConnectivity.Online;
            node.LastHeartbeatAtUtc = readNow;
            await readDb.SaveChangesAsync(cancellationToken);

            if (!WorkerScheduleEvaluator.IsWorkerAllowedAt(node.SchedulingMode, node.ScheduleJson, readNow))
            {
                return null;
            }

            if (await GetOccupiedNodeSlotsAsync(readDb, nodeId, cancellationToken) >= node.MaxConcurrentTasks)
            {
                return null;
            }

            nodeCaps = CapabilityMatcher.ParseCapabilities(node.CapabilitiesJson);

            var rawCandidates = await readDb.Tasks
                .AsNoTracking()
                .Include(t => t.Job)
                .Where(t => t.Status == RenderTaskStatus.Queued
                            && t.Job != null
                            && (t.Job.Status == RenderJobStatus.Queued || t.Job.Status == RenderJobStatus.Running))
                .OrderByDescending(t => t.Job!.Priority)
                .ThenBy(t => t.Job!.QueuedAtUtc)
                .ThenBy(t => t.SequenceNumber)
                .ToListAsync(cancellationToken);

            eligibleCandidates = rawCandidates
                .Where(c => c.Job is not null && CapabilityMatcher.CanNodeRenderJob(nodeCaps, c.Job))
                .Select(c => (c.Id, c.JobId, c.Job!.SceneRevision))
                .ToList();
        }

        if (eligibleCandidates.Count == 0)
        {
            return null;
        }

        foreach (var (candidateTaskId, candidateJobId, expectedRevision) in eligibleCandidates)
        {
            // Step 2: Verify/migrate immutable scene package COMPLETELY OUTSIDE _reservationLock!
            // Heartbeats, uploads, watchdogs, and other nodes are never blocked by slow disk I/O.
            try
            {
                await EnsureScenePackageAsync(candidateJobId, cancellationToken);
            }
            catch (DomainConflictException ex)
            {
                await _reservationLock.WaitAsync(cancellationToken);
                try
                {
                    await using var failDb = await _dbFactory.CreateDbContextAsync(cancellationToken);
                    await using var failTx = await failDb.Database.BeginTransactionAsync(cancellationToken);
                    var failNow = DateTime.UtcNow;
                    var badTask = await failDb.Tasks
                        .Include(t => t.Job)
                        .FirstOrDefaultAsync(
                            t => t.Id == candidateTaskId
                                 && t.Status == RenderTaskStatus.Queued
                                 && t.Job != null
                                 && t.Job.SceneRevision == expectedRevision,
                            cancellationToken);
                    if (badTask?.Job is not null)
                    {
                        badTask.Status = RenderTaskStatus.Failed;
                        badTask.CompletedAtUtc = failNow;
                        badTask.ErrorMessage = ex.Message;
                        badTask.Job.ErrorMessage = ex.Message;
                        await UpdateJobStatusAfterTaskChangeAsync(failDb, badTask.Job, failNow, ex.Message, cancellationToken);
                        await failDb.SaveChangesAsync(cancellationToken);
                        await failTx.CommitAsync(cancellationToken);
                    }
                    else
                    {
                        await failTx.RollbackAsync(cancellationToken);
                    }
                }
                finally
                {
                    _reservationLock.Release();
                }

                continue;
            }

            // Step 3: Re-acquire _reservationLock, re-verify everything, and compute Lease using FRESH claimNow!
            ClaimedRemoteRenderTaskDto? claimedDto = null;
            JobLiveEventDto? statusEvent = null;

            await _reservationLock.WaitAsync(cancellationToken);
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

                var claimNow = DateTime.UtcNow;

                var freshNode = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken);
                if (freshNode is null || !WorkerScheduleEvaluator.IsWorkerAllowedAt(freshNode.SchedulingMode, freshNode.ScheduleJson, claimNow))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return null;
                }

                if (await GetOccupiedNodeSlotsAsync(db, nodeId, cancellationToken) >= freshNode.MaxConcurrentTasks)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return null;
                }

                var freshTask = await db.Tasks
                    .Include(t => t.Job)
                    .FirstOrDefaultAsync(t => t.Id == candidateTaskId && t.Status == RenderTaskStatus.Queued, cancellationToken);
                if (freshTask?.Job is null ||
                    (freshTask.Job.Status != RenderJobStatus.Queued && freshTask.Job.Status != RenderJobStatus.Running) ||
                    (expectedRevision > 0 && freshTask.Job.SceneRevision != expectedRevision) ||
                    string.IsNullOrWhiteSpace(freshTask.Job.ScenePackageSha256))
                {
                    await tx.RollbackAsync(cancellationToken);
                    continue;
                }

                var freshJob = freshTask.Job;
                var freshCaps = CapabilityMatcher.ParseCapabilities(freshNode.CapabilitiesJson);
                if (!CapabilityMatcher.CanNodeRenderJob(freshCaps, freshJob))
                {
                    await tx.RollbackAsync(cancellationToken);
                    continue;
                }

                var allTaskFrames = freshTask.GetFrameNumbers();
                var taskArtifacts = await db.Artifacts
                    .Where(a => a.JobId == freshJob.Id && allTaskFrames.Contains(a.FrameNumber))
                    .ToListAsync(cancellationToken);

                var nonValidArtifacts = taskArtifacts.Where(a => a.IntegrityStatus != ArtifactIntegrityStatus.Valid).ToList();
                if (nonValidArtifacts.Count > 0)
                {
                    var stillBlocked = new List<int>();
                    foreach (var bad in nonValidArtifacts)
                    {
                        var isolated = await _storage.QuarantinePublishedArtifactAsync(
                            freshJob.StorageDirectory,
                            bad.RelativePath,
                            bad.PreviewRelativePath,
                            "remote_claim_quarantine_retry",
                            cancellationToken);

                        if (isolated)
                        {
                            db.Artifacts.Remove(bad);
                        }
                        else
                        {
                            bad.IntegrityStatus = ArtifactIntegrityStatus.QuarantinePending;
                            bad.IntegrityError = "Datei ist weiterhin gesperrt – Quarantäne fehlgeschlagen.";
                            stillBlocked.Add(bad.FrameNumber);
                        }
                    }

                    if (stillBlocked.Count > 0)
                    {
                        freshTask.Status = RenderTaskStatus.Failed;
                        freshTask.CompletedAtUtc = claimNow;
                        freshTask.ErrorMessage = $"Beschädigtes Artefakt (Frame {string.Join(", ", stillBlocked)}) ist weiterhin gesperrt.";
                        freshJob.ErrorMessage = freshTask.ErrorMessage;
                        await UpdateJobStatusAfterTaskChangeAsync(db, freshJob, claimNow, freshTask.ErrorMessage, cancellationToken);
                        await db.SaveChangesAsync(cancellationToken);
                        await tx.CommitAsync(cancellationToken);
                        continue;
                    }
                }

                var existingValidFrames = taskArtifacts
                    .Where(a => a.IntegrityStatus == ArtifactIntegrityStatus.Valid)
                    .Select(a => a.FrameNumber)
                    .ToHashSet();

                var pendingFrames = allTaskFrames.Where(f => !existingValidFrames.Contains(f)).ToList();
                if (pendingFrames.Count == 0)
                {
                    freshTask.Status = RenderTaskStatus.Completed;
                    freshTask.ProgressPercent = 100.0;
                    freshTask.CompletedAtUtc = claimNow;
                    freshTask.ActiveAttemptId = null;
                    await UpdateJobStatusAfterTaskChangeAsync(db, freshJob, claimNow, "Alle Frames bereits veröffentlicht.", cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    continue;
                }

                var attemptId = Guid.NewGuid();
                var leaseToken = Guid.NewGuid();
                var leaseSeconds = _multiNodeOptions.LeaseDurationSeconds;
                var leaseExpires = claimNow.AddSeconds(leaseSeconds);
                var logPath = _storage.GetAttemptLogPath(freshJob.StorageDirectory, freshTask.Id, attemptId);

                var attempt = new RenderAttempt
                {
                    Id = attemptId,
                    TaskId = freshTask.Id,
                    NodeId = freshNode.Id,
                    NodeNameSnapshot = freshNode.Name,
                    LeaseToken = leaseToken,
                    LeaseExpiresAtUtc = leaseExpires,
                    LastHeartbeatAtUtc = claimNow,
                    Status = RenderAttemptStatus.Running,
                    BlenderVersion = freshJob.BlenderVersion ?? string.Empty,
                    LogFilePath = Path.GetRelativePath(_storage.GetJobRootPath(freshJob.StorageDirectory), logPath).Replace('\\', '/'),
                    StartedAtUtc = claimNow,
                    LastProgressAtUtc = claimNow
                };

                db.Attempts.Add(attempt);
                freshTask.Status = RenderTaskStatus.Running;
                freshTask.ActiveAttemptId = attempt.Id;
                freshTask.StartedAtUtc ??= claimNow;
                freshTask.ErrorMessage = null;

                if (freshJob.Status == RenderJobStatus.Queued)
                {
                    freshJob.StartedAtUtc ??= claimNow;
                    var ev = freshJob.RecordStatusChange(
                        RenderJobStatus.Running,
                        $"Task #{freshTask.SequenceNumber} an Node '{freshNode.Name}' vergeben.",
                        claimNow);
                    db.Events.Add(ev);
                }

                freshNode.Connectivity = NodeConnectivity.Online;
                freshNode.LastHeartbeatAtUtc = claimNow;

                var alreadyPublishedJobFrames = await db.Artifacts
                    .Where(a => a.JobId == freshJob.Id && a.IntegrityStatus == ArtifactIntegrityStatus.Valid)
                    .Select(a => a.FrameNumber)
                    .Distinct()
                    .CountAsync(cancellationToken);

                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);

                statusEvent = BuildStatusEvent(freshJob, freshTask.Id, attempt.Id, claimNow, $"Task #{freshTask.SequenceNumber} auf Node '{freshNode.Name}' gestartet.");
                claimedDto = new ClaimedRemoteRenderTaskDto(
                    freshJob.Id,
                    freshTask.Id,
                    attempt.Id,
                    leaseToken,
                    leaseSeconds,
                    leaseExpires,
                    freshJob.Name,
                    freshJob.BlenderProfileKey,
                    freshJob.BlenderVersion ?? string.Empty,
                    freshJob.BlenderVersionMatchPolicy.ToString(),
                    EnumParsers.FormatComputeDevice(freshJob.ComputeDevice),
                    freshJob.ResolvedBackend ?? "CPU",
                    freshJob.BackendConsistencyPolicy.ToString(),
                    EnumParsers.FormatOutputFormat(freshJob.OutputFormat),
                    freshJob.ColorDepth,
                    freshJob.RequestedOverridesJson,
                    Math.Max(1, freshJob.SceneRevision),
                    freshJob.ScenePackageType.ToString(),
                    freshJob.ScenePackageSha256 ?? string.Empty,
                    freshJob.ScenePackageSizeBytes,
                    freshJob.SceneEntryRelativePath ?? string.Empty,
                    pendingFrames,
                    freshJob.TotalRequestedFrameCount,
                    alreadyPublishedJobFrames,
                    freshJob.ExpectedWidth,
                    freshJob.ExpectedHeight,
                    _multiNodeOptions.HeartbeatIntervalSeconds,
                    _multiNodeOptions.SelfFenceSafetyMarginSeconds);
            }
            finally
            {
                _reservationLock.Release();
            }

            if (claimedDto is not null)
            {
                if (statusEvent is not null)
                {
                    await _progressReporter.PublishAsync(statusEvent, CancellationToken.None);
                }

                return claimedDto;
            }
        }

        return null;
    }

    public async Task<ClaimedRemoteValidationTaskDto?> ClaimNextRemoteValidationTaskAsync(
        Guid nodeId,
        CancellationToken cancellationToken = default)
    {
        // Step 1: Discover eligible validating jobs WITHOUT holding _reservationLock
        List<(Guid JobId, int SceneRevision)> eligibleJobIds;
        await using (var readDb = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var readNow = DateTime.UtcNow;
            var node = await readDb.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken)
                ?? throw new DomainNotFoundException($"Render-Node '{nodeId}' wurde nicht gefunden.");

            node.Connectivity = NodeConnectivity.Online;
            node.LastHeartbeatAtUtc = readNow;
            await readDb.SaveChangesAsync(cancellationToken);

            if (!WorkerScheduleEvaluator.IsWorkerAllowedAt(node.SchedulingMode, node.ScheduleJson, readNow))
            {
                return null;
            }

            if (await GetOccupiedNodeSlotsAsync(readDb, nodeId, cancellationToken) >= node.MaxConcurrentTasks)
            {
                return null;
            }

            var nodeCaps = CapabilityMatcher.ParseCapabilities(node.CapabilitiesJson);

            var rawJobs = await readDb.Jobs
                .AsNoTracking()
                .Where(j => j.Status == RenderJobStatus.Validating && j.ActiveValidationAttemptId == null)
                .OrderByDescending(j => j.Priority)
                .ThenBy(j => j.ValidationQueuedAtUtc ?? j.CreatedAtUtc)
                .ToListAsync(cancellationToken);

            eligibleJobIds = rawJobs
                .Where(j => CapabilityMatcher.CanNodeValidateJob(nodeCaps, j))
                .Select(j => (j.Id, j.SceneRevision))
                .ToList();
        }

        if (eligibleJobIds.Count == 0)
        {
            return null;
        }

        foreach (var (candidateJobId, expectedRevision) in eligibleJobIds)
        {
            // Step 2: Verify/ensure immutable scene package OUTSIDE _reservationLock!
            try
            {
                await EnsureScenePackageAsync(candidateJobId, cancellationToken);
            }
            catch (DomainConflictException ex)
            {
                await _reservationLock.WaitAsync(cancellationToken);
                try
                {
                    await using var failDb = await _dbFactory.CreateDbContextAsync(cancellationToken);
                    await using var failTx = await failDb.Database.BeginTransactionAsync(cancellationToken);
                    var badJob = await failDb.Jobs.FirstOrDefaultAsync(
                        j => j.Id == candidateJobId
                             && j.Status == RenderJobStatus.Validating
                             && j.ActiveValidationAttemptId == null
                             && j.SceneRevision == expectedRevision,
                        cancellationToken);
                    if (badJob is not null)
                    {
                        ReturnValidatingJobToDraftLocked(failDb, badJob, ex.Message, DateTime.UtcNow);
                        await failDb.SaveChangesAsync(cancellationToken);
                        await failTx.CommitAsync(cancellationToken);
                    }
                    else
                    {
                        await failTx.RollbackAsync(cancellationToken);
                    }
                }
                finally
                {
                    _reservationLock.Release();
                }

                continue;
            }

            // Step 3: Re-acquire _reservationLock, re-verify, and issue Lease with FRESH claimNow!
            await _reservationLock.WaitAsync(cancellationToken);
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

                var claimNow = DateTime.UtcNow;

                var freshNode = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken);
                if (freshNode is null || !WorkerScheduleEvaluator.IsWorkerAllowedAt(freshNode.SchedulingMode, freshNode.ScheduleJson, claimNow))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return null;
                }

                if (await GetOccupiedNodeSlotsAsync(db, nodeId, cancellationToken) >= freshNode.MaxConcurrentTasks)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return null;
                }

                var freshJob = await db.Jobs.FirstOrDefaultAsync(
                    j => j.Id == candidateJobId && j.Status == RenderJobStatus.Validating && j.ActiveValidationAttemptId == null,
                    cancellationToken);

                if (freshJob is null ||
                    (expectedRevision > 0 && freshJob.SceneRevision != expectedRevision) ||
                    string.IsNullOrWhiteSpace(freshJob.ScenePackageSha256))
                {
                    await tx.RollbackAsync(cancellationToken);
                    continue;
                }

                var freshCaps = CapabilityMatcher.ParseCapabilities(freshNode.CapabilitiesJson);
                if (!CapabilityMatcher.CanNodeValidateJob(freshCaps, freshJob))
                {
                    await tx.RollbackAsync(cancellationToken);
                    continue;
                }

                var valAttemptId = Guid.NewGuid();
                var leaseToken = Guid.NewGuid();
                var leaseSeconds = _multiNodeOptions.LeaseDurationSeconds;
                var leaseExpires = claimNow.AddSeconds(leaseSeconds);

                var valAttempt = new RenderValidationAttempt
                {
                    Id = valAttemptId,
                    JobId = freshJob.Id,
                    SceneRevision = Math.Max(1, freshJob.SceneRevision),
                    ScenePackageSha256 = freshJob.ScenePackageSha256 ?? string.Empty,
                    NodeId = freshNode.Id,
                    NodeNameSnapshot = freshNode.Name,
                    LeaseToken = leaseToken,
                    LeaseExpiresAtUtc = leaseExpires,
                    LastHeartbeatAtUtc = claimNow,
                    Status = RenderAttemptStatus.Running,
                    StartedAtUtc = claimNow
                };

                db.ValidationAttempts.Add(valAttempt);
                freshJob.ActiveValidationAttemptId = valAttemptId;
                freshNode.Connectivity = NodeConnectivity.Online;
                freshNode.LastHeartbeatAtUtc = claimNow;

                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);

                return new ClaimedRemoteValidationTaskDto(
                    freshJob.Id,
                    valAttemptId,
                    leaseToken,
                    leaseSeconds,
                    leaseExpires,
                    freshJob.BlenderProfileKey,
                    EnumParsers.FormatComputeDevice(freshJob.ComputeDevice),
                    EnumParsers.FormatOutputFormat(freshJob.OutputFormat),
                    freshJob.ColorDepth,
                    freshJob.RequestedOverridesJson,
                    Math.Max(1, freshJob.SceneRevision),
                    freshJob.ScenePackageType.ToString(),
                    freshJob.ScenePackageSha256 ?? string.Empty,
                    freshJob.ScenePackageSizeBytes,
                    freshJob.SceneEntryRelativePath ?? string.Empty,
                    _multiNodeOptions.HeartbeatIntervalSeconds,
                    _multiNodeOptions.SelfFenceSafetyMarginSeconds);
            }
            finally
            {
                _reservationLock.Release();
            }
        }

        return null;
    }

    public async Task<AttemptHeartbeatResponse> HeartbeatRenderAttemptAsync(
        Guid nodeId,
        Guid attemptId,
        AttemptHeartbeatRequest request,
        CancellationToken cancellationToken = default)
    {
        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var now = DateTime.UtcNow;

            var attempt = await db.Attempts
                .Include(a => a.Task)
                .ThenInclude(t => t!.Job)
                .FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken)
                ?? throw new DomainNotFoundException($"Render-Attempt '{attemptId}' wurde nicht gefunden.");

            if (attempt.NodeId != nodeId || attempt.LeaseToken != request.LeaseToken)
            {
                throw new DomainConflictException("Ungültiger Node oder ungültiges LeaseToken (lease_token_mismatch).");
            }

            var task = attempt.Task;
            var job = task?.Job;

            // Never resurrect an expired or non-active lease!
            if (attempt.Status != RenderAttemptStatus.Running ||
                task is null ||
                job is null ||
                task.ActiveAttemptId != attempt.Id ||
                !attempt.LeaseExpiresAtUtc.HasValue ||
                attempt.LeaseExpiresAtUtc.Value <= now)
            {
                throw new DomainConflictException("Lease für diesen Render-Attempt ist abgelaufen oder nicht mehr aktiv (lease_expired).");
            }

            // Sliding monotonic renewal (NEVER additive, and NEVER pull back an already-promised expiry!)
            var candidateExpiry = now.AddSeconds(_multiNodeOptions.LeaseDurationSeconds);
            var newExpiry = attempt.LeaseExpiresAtUtc.Value > candidateExpiry
                ? attempt.LeaseExpiresAtUtc.Value
                : candidateExpiry;
            attempt.LeaseExpiresAtUtc = newExpiry;
            attempt.LastHeartbeatAtUtc = now;
            attempt.LastProgressAtUtc = now;

            // Attempt heartbeats MUST also keep the node's own connectivity/heartbeat fresh
            var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken);
            if (node is not null)
            {
                node.Connectivity = NodeConnectivity.Online;
                node.LastHeartbeatAtUtc = now;

                if (WorkerScheduleEvaluator.ShouldHardStopNow(node.SchedulingMode, node.ScheduleJson, now))
                {
                    var preemptEv = await PreemptRemoteRenderAttemptLockedAsync(
                        db,
                        attempt,
                        now,
                        node.SchedulingMode == NodeSchedulingMode.Disabled
                            ? $"Node '{node.Name}' wurde deaktiviert (Hard-Stop) – Task zurück in Queue."
                            : $"Zeitfenster von Node '{node.Name}' beendet (Hard-Stop) – Task zurück in Queue.",
                        cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    if (preemptEv is not null)
                    {
                        await _progressReporter.PublishAsync(preemptEv, CancellationToken.None);
                    }

                    throw new DomainConflictException("Worker wurde durch Zeitplan oder Deaktivierung gestoppt (schedule_hard_stop).");
                }
            }

            if (request.CurrentFrame.HasValue)
            {
                task.CurrentFrame = request.CurrentFrame.Value;
            }

            await db.SaveChangesAsync(cancellationToken);

            var shouldCancel = job.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled;
            var cancelReason = shouldCancel ? "UserRequested" : null;

            if (request.CurrentFrame.HasValue && request.CurrentSample.HasValue && request.TotalSamples.HasValue)
            {
                if (request.LastFrameSeconds.HasValue && request.LastFrameSeconds.Value > 0)
                {
                    _progressReporter.RecordFrameDuration(job.Id, request.LastFrameSeconds.Value);
                }

                await _progressReporter.PublishAsync(new JobLiveEventDto(
                    LiveEventTypes.Progress,
                    job.Id,
                    task.Id,
                    attempt.Id,
                    now,
                    JobStatus: job.Status.ToString(),
                    FrameNumber: request.CurrentFrame,
                    CurrentSample: request.CurrentSample,
                    TotalSamples: request.TotalSamples), cancellationToken);
            }

            if (request.LogLines is { Count: > 0 })
            {
                foreach (var line in request.LogLines)
                {
                    await _progressReporter.PublishAsync(new JobLiveEventDto(
                        LiveEventTypes.Log,
                        job.Id,
                        task.Id,
                        attempt.Id,
                        now,
                        LogLine: line), cancellationToken);
                }
            }

            return new AttemptHeartbeatResponse(
                shouldCancel,
                cancelReason,
                newExpiry,
                now,
                _multiNodeOptions.HeartbeatIntervalSeconds,
                _multiNodeOptions.SelfFenceSafetyMarginSeconds);
        }
        finally
        {
            _reservationLock.Release();
        }
    }

    public async Task<AttemptHeartbeatResponse> HeartbeatValidationAttemptAsync(
        Guid nodeId,
        Guid validationAttemptId,
        AttemptHeartbeatRequest request,
        CancellationToken cancellationToken = default)
    {
        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var now = DateTime.UtcNow;

            var valAttempt = await db.ValidationAttempts
                .Include(v => v.Job)
                .FirstOrDefaultAsync(v => v.Id == validationAttemptId, cancellationToken)
                ?? throw new DomainNotFoundException($"Validation-Attempt '{validationAttemptId}' wurde nicht gefunden.");

            if (valAttempt.NodeId != nodeId || valAttempt.LeaseToken != request.LeaseToken)
            {
                throw new DomainConflictException("Ungültiger Node oder ungültiges LeaseToken (lease_token_mismatch).");
            }

            var job = valAttempt.Job;
            if (valAttempt.Status != RenderAttemptStatus.Running ||
                job is null ||
                job.ActiveValidationAttemptId != valAttempt.Id ||
                !valAttempt.LeaseExpiresAtUtc.HasValue ||
                valAttempt.LeaseExpiresAtUtc.Value <= now)
            {
                throw new DomainConflictException("Lease für diesen Validierungs-Attempt ist abgelaufen oder nicht mehr aktiv (lease_expired).");
            }

            var candidateExpiry = now.AddSeconds(_multiNodeOptions.LeaseDurationSeconds);
            var newExpiry = valAttempt.LeaseExpiresAtUtc.Value > candidateExpiry
                ? valAttempt.LeaseExpiresAtUtc.Value
                : candidateExpiry;
            valAttempt.LeaseExpiresAtUtc = newExpiry;
            valAttempt.LastHeartbeatAtUtc = now;

            var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken);
            if (node is not null)
            {
                node.Connectivity = NodeConnectivity.Online;
                node.LastHeartbeatAtUtc = now;

                if (WorkerScheduleEvaluator.ShouldHardStopNow(node.SchedulingMode, node.ScheduleJson, now))
                {
                    PreemptRemoteValidationAttemptLocked(
                        valAttempt,
                        now,
                        node.SchedulingMode == NodeSchedulingMode.Disabled
                            ? $"Node '{node.Name}' wurde deaktiviert (Hard-Stop) – Validierung zurück in Queue."
                            : $"Zeitfenster von Node '{node.Name}' beendet (Hard-Stop) – Validierung zurück in Queue.");
                    await db.SaveChangesAsync(cancellationToken);
                    throw new DomainConflictException("Worker wurde durch Zeitplan oder Deaktivierung gestoppt (schedule_hard_stop).");
                }
            }

            await db.SaveChangesAsync(cancellationToken);

            var shouldCancel = job.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled;
            return new AttemptHeartbeatResponse(
                shouldCancel,
                shouldCancel ? "UserRequested" : null,
                newExpiry,
                now,
                _multiNodeOptions.HeartbeatIntervalSeconds,
                _multiNodeOptions.SelfFenceSafetyMarginSeconds);
        }
        finally
        {
            _reservationLock.Release();
        }
    }

    public async Task<UploadFrameResponse> UploadRemoteFrameAsync(
        Guid nodeId,
        Guid attemptId,
        int frameNumber,
        Guid leaseToken,
        string? expectedSha256,
        Stream frameStream,
        long? frameLength,
        Stream? previewStream,
        long? previewLength,
        CancellationToken cancellationToken = default)
    {
        // Step 1: Fail-fast pre-fencing BEFORE streaming body to disk
        Guid jobId;
        Guid taskId;
        string storageDirectory;
        RenderOutputFormat outputFormat;
        int? expectedWidth;
        int? expectedHeight;

        await using (var preDb = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            var preNow = DateTime.UtcNow;
            var attempt = await preDb.Attempts
                .AsNoTracking()
                .Include(a => a.Task)
                .ThenInclude(t => t!.Job)
                .FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken)
                ?? throw new DomainNotFoundException($"Render-Attempt '{attemptId}' wurde nicht gefunden.");

            ValidateActiveRemoteRenderFence(attempt, nodeId, leaseToken, frameNumber, preNow);

            jobId = attempt.Task!.Job!.Id;
            taskId = attempt.Task.Id;
            storageDirectory = attempt.Task.Job.StorageDirectory;
            outputFormat = attempt.Task.Job.OutputFormat;
            expectedWidth = attempt.Task.Job.ExpectedWidth;
            expectedHeight = attempt.Task.Job.ExpectedHeight;
        }

        // Step 2: Register fresh unique uploadId BEFORE writing any file to protect against concurrent cleanup
        var uploadId = Guid.NewGuid();
        var committed = false;
        var commitAttempted = false;
        PublishedArtifactInfo? published = null;

        using var activeGuard = _activeUploadRegistry.Register(uploadId, jobId, attemptId);
        try
        {
            // Step 3: Stage, verify PNG/EXR/resolution/SHA-256, and move into immutable upload-unique path
            published = await _storage.StageAndVerifyRemoteFrameStreamAsync(
                storageDirectory,
                attemptId,
                uploadId,
                frameNumber,
                outputFormat,
                frameStream,
                frameLength,
                previewStream,
                previewLength,
                expectedWidth,
                expectedHeight,
                expectedSha256,
                cancellationToken);

            if (published is null)
            {
                throw new DomainValidationException(
                    $"Frame {frameNumber} hat die zentrale Bild-, Auflösungs- oder SHA-256-Prüfung nicht bestanden.");
            }

            // Step 4: Transactional Final-Fencing & DB Commit
            Guid committedArtifactId;
            bool wasDuplicate;
            DateTime commitNow;

            await _reservationLock.WaitAsync(cancellationToken);
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
                commitNow = DateTime.UtcNow;

                var attempt = await db.Attempts
                    .Include(a => a.Task)
                    .ThenInclude(t => t!.Job)
                    .FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken)
                    ?? throw new DomainNotFoundException($"Render-Attempt '{attemptId}' wurde nicht gefunden.");

                ValidateActiveRemoteRenderFence(attempt, nodeId, leaseToken, frameNumber, commitNow);

                var job = attempt.Task!.Job!;
                var task = attempt.Task!;

                var existing = await db.Artifacts
                    .FirstOrDefaultAsync(a => a.JobId == job.Id && a.FrameNumber == frameNumber, cancellationToken);

                if (existing is not null)
                {
                    if (existing.IntegrityStatus == ArtifactIntegrityStatus.Valid &&
                        existing.AttemptId == attemptId)
                    {
                        if (string.Equals(existing.Sha256, published.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            // Idempotent duplicate retry after lost HTTP response: delete ONLY losing uploadId
                            await tx.RollbackAsync(cancellationToken);
                            await _storage.DeleteUploadArtifactsAsync(storageDirectory, attemptId, uploadId, CancellationToken.None);
                            committed = true; // The authoritative DB row is already committed!
                            return new UploadFrameResponse(existing.Id, frameNumber, existing.Sha256, WasIdempotentDuplicate: true);
                        }

                        await tx.RollbackAsync(cancellationToken);
                        throw new DomainConflictException(
                            $"Abweichende SHA-256-Prüfsumme bei wiederholtem Upload für Frame {frameNumber} (artifact_checksum_mismatch).");
                    }

                    await tx.RollbackAsync(cancellationToken);
                    throw new DomainConflictException(
                        $"Frame {frameNumber} wurde bereits durch einen anderen autorisierten Attempt veröffentlicht.");
                }

                var artifact = new JobArtifact
                {
                    Id = Guid.NewGuid(),
                    JobId = job.Id,
                    AttemptId = attemptId,
                    FrameNumber = published.FrameNumber,
                    FileName = published.FileName,
                    RelativePath = published.RelativePath,
                    ContentType = published.ContentType,
                    SizeBytes = published.SizeBytes,
                    Sha256 = published.Sha256,
                    Width = published.Width,
                    Height = published.Height,
                    PreviewStatus = published.PreviewStatus,
                    PreviewRelativePath = published.PreviewRelativePath,
                    PreviewError = published.PreviewError,
                    IntegrityStatus = ArtifactIntegrityStatus.Valid,
                    IntegrityError = null,
                    CreatedAtUtc = commitNow
                };

                db.Artifacts.Add(artifact);

                attempt.LastProgressAtUtc = commitNow;
                attempt.LastHeartbeatAtUtc = commitNow;
                var candidateUploadExpiry = commitNow.AddSeconds(_multiNodeOptions.LeaseDurationSeconds);
                attempt.LeaseExpiresAtUtc = attempt.LeaseExpiresAtUtc.HasValue && attempt.LeaseExpiresAtUtc.Value > candidateUploadExpiry
                    ? attempt.LeaseExpiresAtUtc.Value
                    : candidateUploadExpiry;

                var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken);
                if (node is not null)
                {
                    node.Connectivity = NodeConnectivity.Online;
                    node.LastHeartbeatAtUtc = commitNow;
                }

                var taskFrames = task.GetFrameNumbers();
                var publishedInTask = await db.Artifacts
                    .Where(a => a.JobId == job.Id && a.IntegrityStatus == ArtifactIntegrityStatus.Valid && taskFrames.Contains(a.FrameNumber))
                    .Select(a => a.FrameNumber)
                    .Distinct()
                    .CountAsync(cancellationToken) + 1;

                task.CurrentFrame = frameNumber;
                task.ProgressPercent = taskFrames.Count > 0
                    ? Math.Min(99.9, Math.Round((double)publishedInTask / taskFrames.Count * 100.0, 1))
                    : 0.0;

                commitAttempted = true;
                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);

                committed = true;
                committedArtifactId = artifact.Id;
                wasDuplicate = false;
            }
            finally
            {
                _reservationLock.Release();
            }

            await _progressReporter.PublishAsync(new JobLiveEventDto(
                LiveEventTypes.ArtifactPublished,
                jobId,
                taskId,
                attemptId,
                commitNow,
                FrameNumber: frameNumber,
                ArtifactId: committedArtifactId,
                Message: $"Frame {frameNumber} von Node verifiziert und veröffentlicht."), CancellationToken.None);

            return new UploadFrameResponse(committedArtifactId, frameNumber, published.Sha256, wasDuplicate);
        }
        catch
        {
            // Step 5: Protect committed artifacts from request abort/error cleanup!
            if (!committed)
            {
                var safeToDelete = !commitAttempted;
                if (commitAttempted && published is not null)
                {
                    // Ambiguous commit outcome: re-verify SQLite BEFORE deleting anything
                    try
                    {
                        await using var checkDb = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
                        var referenced = await checkDb.Artifacts.AnyAsync(
                            a => a.JobId == jobId && a.RelativePath == published.RelativePath,
                            CancellationToken.None);
                        safeToDelete = !referenced;
                    }
                    catch
                    {
                        // DB unreachable — never risk deleting a potentially committed file; orphan cleanup will handle it
                        safeToDelete = false;
                    }
                }

                if (safeToDelete)
                {
                    await _storage.DeleteUploadArtifactsAsync(storageDirectory, attemptId, uploadId, CancellationToken.None);
                }
            }

            throw;
        }
    }

    public async Task CompleteRemoteRenderAttemptAsync(
        Guid nodeId,
        Guid attemptId,
        CompleteRemoteAttemptRequest request,
        CancellationToken cancellationToken = default)
    {
        JobLiveEventDto? liveEvent = null;

        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var now = DateTime.UtcNow;

            var attempt = await db.Attempts
                .Include(a => a.Task)
                .ThenInclude(t => t!.Job)
                .FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken)
                ?? throw new DomainNotFoundException($"Render-Attempt '{attemptId}' wurde nicht gefunden.");

            if (attempt.NodeId != nodeId || attempt.LeaseToken != request.LeaseToken)
            {
                await tx.RollbackAsync(cancellationToken);
                throw new DomainConflictException("Ungültiger Node oder ungültiges LeaseToken (lease_token_mismatch).");
            }

            var task = attempt.Task
                ?? throw new DomainNotFoundException("Zugehöriger Task wurde nicht gefunden.");
            var job = task.Job
                ?? throw new DomainNotFoundException("Zugehöriger Job wurde nicht gefunden.");

            var expectedTerminalStatus = DetermineExpectedRenderAttemptStatus(request, job.Status);

            // Idempotent complete retry after lost HTTP response
            if (attempt.Status != RenderAttemptStatus.Running)
            {
                await tx.RollbackAsync(cancellationToken);
                if (attempt.Status == expectedTerminalStatus)
                {
                    return;
                }

                throw new DomainConflictException(
                    $"Attempt ist bereits im Status '{attempt.Status}' abgeschlossen (erwartet: '{expectedTerminalStatus}').");
            }

            // Lease & ActiveAttemptId MUST still be valid within the SAME write transaction!
            if (task.ActiveAttemptId != attempt.Id ||
                !attempt.LeaseExpiresAtUtc.HasValue ||
                attempt.LeaseExpiresAtUtc.Value <= now)
            {
                await tx.RollbackAsync(cancellationToken);
                throw new DomainConflictException("Lease für diesen Render-Attempt ist bereits abgelaufen (lease_expired).");
            }

            if (!string.IsNullOrEmpty(request.LogContent))
            {
                await _storage.WriteAttemptLogAsync(job.StorageDirectory, task.Id, attempt.Id, request.LogContent, cancellationToken);
            }

            var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken);
            if (node is not null)
            {
                node.Connectivity = NodeConnectivity.Online;
                node.LastHeartbeatAtUtc = now;
            }

            var execResult = new RenderExecutionResult(
                request.Succeeded,
                request.WasCancelled,
                request.IsTransientFailure,
                request.ExitCode,
                request.DeviceInfoJson,
                request.EffectiveSettingsJson,
                request.ErrorMessage,
                request.WasHostShutdown);

            liveEvent = await CompleteAttemptCoreLockedAsync(db, job, task, attempt, execResult, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            _reservationLock.Release();
        }

        if (liveEvent is not null)
        {
            await _progressReporter.PublishAsync(liveEvent, CancellationToken.None);
        }
    }

    public async Task CompleteRemoteValidationAttemptAsync(
        Guid nodeId,
        Guid validationAttemptId,
        CompleteRemoteValidationRequest request,
        CancellationToken cancellationToken = default)
    {
        JobLiveEventDto? liveEvent = null;

        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var now = DateTime.UtcNow;

            var valAttempt = await db.ValidationAttempts
                .Include(v => v.Job)
                .ThenInclude(j => j!.Tasks)
                .FirstOrDefaultAsync(v => v.Id == validationAttemptId, cancellationToken)
                ?? throw new DomainNotFoundException($"Validation-Attempt '{validationAttemptId}' wurde nicht gefunden.");

            if (valAttempt.NodeId != nodeId || valAttempt.LeaseToken != request.LeaseToken)
            {
                throw new DomainConflictException("Ungültiger Node oder ungültiges LeaseToken (lease_token_mismatch).");
            }

            var job = valAttempt.Job
                ?? throw new DomainNotFoundException("Zugehöriger Job wurde nicht gefunden.");

            var expectedStatus = DetermineExpectedValidationAttemptStatus(request, job.Status);

            // Idempotent complete retry after lost HTTP response
            if (valAttempt.Status != RenderAttemptStatus.Running)
            {
                if (valAttempt.Status == expectedStatus)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return;
                }

                await tx.RollbackAsync(cancellationToken);
                throw new DomainConflictException(
                    $"Validation-Attempt ist bereits im Status '{valAttempt.Status}' abgeschlossen.");
            }

            if (job.ActiveValidationAttemptId != valAttempt.Id ||
                !valAttempt.LeaseExpiresAtUtc.HasValue ||
                valAttempt.LeaseExpiresAtUtc.Value <= now)
            {
                await tx.RollbackAsync(cancellationToken);
                throw new DomainConflictException("Lease für diesen Validierungs-Attempt ist abgelaufen (lease_expired).");
            }

            if (!string.IsNullOrWhiteSpace(request.ScenePackageSha256) &&
                !string.IsNullOrWhiteSpace(job.ScenePackageSha256) &&
                !string.Equals(request.ScenePackageSha256, job.ScenePackageSha256, StringComparison.OrdinalIgnoreCase))
            {
                await tx.RollbackAsync(cancellationToken);
                throw new DomainConflictException("Validierungsergebnis gehört zu einer veralteten Szenenrevision (scene_hash_mismatch).");
            }

            var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId, cancellationToken);
            if (node is not null)
            {
                node.Connectivity = NodeConnectivity.Online;
                node.LastHeartbeatAtUtc = now;
            }

            valAttempt.EndedAtUtc = now;
            valAttempt.DetectedBlenderVersion = request.DetectedBlenderVersion;
            valAttempt.ResolvedBackend = request.ResolvedBackend;
            valAttempt.FallbackReason = request.FallbackReason;
            valAttempt.SceneWidth = request.SceneWidth;
            valAttempt.SceneHeight = request.SceneHeight;
            valAttempt.EffectiveSettingsJson = request.EffectiveSettingsJson;
            valAttempt.MissingAssetsJson = request.MissingAssets is { Count: > 0 }
                ? JsonSerializer.Serialize(request.MissingAssets)
                : null;
            valAttempt.ErrorMessage = request.ErrorMessage;
            job.ActiveValidationAttemptId = null;

            if (job.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled || request.WasCancelled)
            {
                valAttempt.Status = RenderAttemptStatus.Cancelled;
                job.ValidationQueuedAtUtc = null;
                job.CompletedAtUtc ??= now;
                if (job.Status != RenderJobStatus.Cancelled)
                {
                    var ev = job.RecordStatusChange(RenderJobStatus.Cancelled, "Validierung auf Benutzerwunsch abgebrochen.", now);
                    db.Events.Add(ev);
                }

                liveEvent = new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, null, null, now, JobStatus: RenderJobStatus.Cancelled.ToString(), Message: "Validierung abgebrochen.");
            }
            else if (request.WasHostShutdown)
            {
                // Node shutdown during validation: re-queue cleanly without burning validation budget
                valAttempt.Status = RenderAttemptStatus.Interrupted;
                job.ValidationQueuedAtUtc = now;
            }
            else if (!request.IsValid)
            {
                valAttempt.Status = RenderAttemptStatus.Failed;
                var err = request.ErrorMessage ?? "Remote-Szenenvalidierung fehlgeschlagen.";
                job.ErrorMessage = err;
                job.MissingAssetsJson = valAttempt.MissingAssetsJson;
                job.ValidationQueuedAtUtc = null;
                var ev = job.RecordStatusChange(RenderJobStatus.Draft, $"Prüflauf fehlgeschlagen: {err}", now);
                db.Events.Add(ev);

                liveEvent = new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, null, null, now, JobStatus: RenderJobStatus.Draft.ToString(), Message: ev.Reason);
            }
            else
            {
                valAttempt.Status = RenderAttemptStatus.Completed;
                if (job.Status == RenderJobStatus.Validating && job.Tasks.Count == 0)
                {
                    var frames = FramePlanner.BuildFrameList(job.FrameStart, job.FrameEnd, job.FrameStep, _blenderOptions.MaxFramesPerJob);
                    var chunks = FramePlanner.SplitIntoChunks(frames, job.ChunkSize);

                    job.BlenderVersion = request.DetectedBlenderVersion;
                    job.ResolvedBackend = request.ResolvedBackend ?? "CPU";
                    job.DeviceFallbackReason = request.FallbackReason;
                    job.EffectiveSettingsJson = request.EffectiveSettingsJson;
                    job.ExpectedWidth = request.SceneWidth;
                    job.ExpectedHeight = request.SceneHeight;
                    job.QueuedAtUtc = now;
                    job.ValidationQueuedAtUtc = null;
                    job.ErrorMessage = null;
                    job.MissingAssetsJson = null;

                    for (var i = 0; i < chunks.Count; i++)
                    {
                        db.Tasks.Add(new RenderTask
                        {
                            Id = Guid.NewGuid(),
                            JobId = job.Id,
                            SequenceNumber = i + 1,
                            FrameNumbersJson = JsonSerializer.Serialize(chunks[i]),
                            Status = RenderTaskStatus.Queued
                        });
                    }

                    var ev = job.RecordStatusChange(
                        RenderJobStatus.Queued,
                        $"Remote-Prüflauf auf '{valAttempt.NodeNameSnapshot}' erfolgreich ({job.BlenderVersion}, Backend: {job.ResolvedBackend}, {chunks.Count} Tasks).",
                        now);
                    db.Events.Add(ev);

                    liveEvent = new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, null, null, now, JobStatus: RenderJobStatus.Queued.ToString(), Message: ev.Reason);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            _reservationLock.Release();
        }

        if (liveEvent is not null)
        {
            await _progressReporter.PublishAsync(liveEvent, CancellationToken.None);
        }
    }

    public async Task<(Stream Stream, string FileName, string ContentType, string Sha256, long SizeBytes, IDisposable? DeletionLock)?> OpenScenePackageForNodeAsync(
        Guid nodeId,
        Guid jobId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;

        var hasActiveRenderLease = await db.Attempts
            .AsNoTracking()
            .AnyAsync(a => a.NodeId == nodeId
                           && a.Status == RenderAttemptStatus.Running
                           && a.LeaseExpiresAtUtc != null
                           && a.LeaseExpiresAtUtc > now
                           && a.Task != null
                           && a.Task.JobId == jobId, cancellationToken);

        var hasActiveValidationLease = !hasActiveRenderLease && await db.ValidationAttempts
            .AsNoTracking()
            .AnyAsync(v => v.NodeId == nodeId
                           && v.JobId == jobId
                           && v.Status == RenderAttemptStatus.Running
                           && v.LeaseExpiresAtUtc != null
                           && v.LeaseExpiresAtUtc > now, cancellationToken);

        if (!hasActiveRenderLease && !hasActiveValidationLease)
        {
            return null;
        }

        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        if (job is null)
        {
            return null;
        }

        await EnsureScenePackageInternalAsync(db, job, cancellationToken);

        var deletionLock = _storage.TryAcquireDeletionLock(jobId);
        try
        {
            var stream = _storage.OpenScenePackageReadStream(job.StorageDirectory, job.ScenePackageRelativePath!);
            var fileName = Path.GetFileName(job.ScenePackageRelativePath!);
            var contentType = job.ScenePackageType == ScenePackageType.ZipArchive
                ? "application/zip"
                : "application/octet-stream";

            return (stream, fileName, contentType, job.ScenePackageSha256!, job.ScenePackageSizeBytes, deletionLock);
        }
        catch
        {
            deletionLock?.Dispose();
            throw;
        }
    }

    public async Task RunLeaseWatchdogSweepAsync(CancellationToken cancellationToken = default)
    {
        var publishedEvents = new List<JobLiveEventDto>();
        List<Guid> localWakeupJobs = [];

        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var now = DateTime.UtcNow;

            // 1. Expire stale RenderAttempts
            var expiredRenderAttempts = await db.Attempts
                .Include(a => a.Task)
                .ThenInclude(t => t!.Job)
                .Where(a => a.NodeId != null
                            && a.Status == RenderAttemptStatus.Running
                            && a.LeaseExpiresAtUtc != null
                            && a.LeaseExpiresAtUtc <= now)
                .ToListAsync(cancellationToken);

            foreach (var attempt in expiredRenderAttempts)
            {
                var task = attempt.Task;
                var job = task?.Job;
                if (task is null || job is null)
                {
                    attempt.Status = RenderAttemptStatus.Interrupted;
                    attempt.EndedAtUtc = now;
                    continue;
                }

                if (task.ActiveAttemptId == attempt.Id)
                {
                    task.ActiveAttemptId = null;
                }

                // Binding 4-step decision priority:
                // 1) Cancellation requested -> Cancelled
                if (job.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled)
                {
                    attempt.Status = RenderAttemptStatus.Cancelled;
                    attempt.EndedAtUtc = now;
                    attempt.ErrorMessage = "Lease während Job-Abbruch abgelaufen.";
                    task.Status = RenderTaskStatus.Cancelled;
                    task.CompletedAtUtc ??= now;
                    await UpdateJobStatusAfterTaskChangeAsync(db, job, now, "Abbruch nach Lease-Ablauf abgeschlossen.", cancellationToken);
                    publishedEvents.Add(new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, task.Id, attempt.Id, now, JobStatus: job.Status.ToString(), Message: "Abbruch abgeschlossen."));
                    continue;
                }

                attempt.Status = RenderAttemptStatus.Interrupted;
                attempt.EndedAtUtc = now;
                attempt.ErrorMessage = $"Lease abgelaufen – Node '{attempt.NodeNameSnapshot}' nicht mehr erreichbar.";

                var taskFrames = task.GetFrameNumbers();
                var validCount = await db.Artifacts
                    .Where(a => a.JobId == job.Id
                                && a.IntegrityStatus == ArtifactIntegrityStatus.Valid
                                && taskFrames.Contains(a.FrameNumber))
                    .Select(a => a.FrameNumber)
                    .Distinct()
                    .CountAsync(cancellationToken);

                // 2) All expected frames are demonstrably Valid -> Completed (do NOT burn LeaseRecoveryCount!)
                if (taskFrames.Count > 0 && validCount >= taskFrames.Count)
                {
                    task.Status = RenderTaskStatus.Completed;
                    task.ProgressPercent = 100.0;
                    task.CompletedAtUtc ??= now;
                    task.ErrorMessage = null;
                    await UpdateJobStatusAfterTaskChangeAsync(
                        db,
                        job,
                        now,
                        $"Task #{task.SequenceNumber} nach Lease-Ablauf anhand vollständiger gültiger Frames abgeschlossen.",
                        cancellationToken);
                    publishedEvents.Add(new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, task.Id, attempt.Id, now, JobStatus: job.Status.ToString(), Message: $"Task #{task.SequenceNumber} abgeschlossen."));
                    continue;
                }

                // 3) Missing frames & budget available (check-before-increment: Max=N allows exactly N recoveries)
                if (task.LeaseRecoveryCount < _multiNodeOptions.MaxLeaseRecoveriesPerTask)
                {
                    task.LeaseRecoveryCount++;
                    task.Status = RenderTaskStatus.Queued;
                    task.ProgressPercent = taskFrames.Count > 0
                        ? Math.Round((double)validCount / taskFrames.Count * 100.0, 1)
                        : 0.0;
                    task.ErrorMessage = $"Lease abgelaufen – Wiederherstellung {task.LeaseRecoveryCount}/{_multiNodeOptions.MaxLeaseRecoveriesPerTask} eingereiht.";
                    await UpdateJobStatusAfterTaskChangeAsync(db, job, now, task.ErrorMessage, cancellationToken);
                    publishedEvents.Add(new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, task.Id, attempt.Id, now, JobStatus: job.Status.ToString(), Message: task.ErrorMessage));
                    continue;
                }

                // 4) Missing frames & budget exhausted -> Failed
                task.Status = RenderTaskStatus.Failed;
                task.CompletedAtUtc = now;
                task.ErrorMessage = "Maximale Anzahl an Lease-Wiederherstellungen überschritten.";
                job.ErrorMessage = task.ErrorMessage;
                await UpdateJobStatusAfterTaskChangeAsync(db, job, now, task.ErrorMessage, cancellationToken);
                publishedEvents.Add(new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, task.Id, attempt.Id, now, JobStatus: job.Status.ToString(), Message: task.ErrorMessage));
            }

            // 2. Expire stale RenderValidationAttempts (identical check-before-increment budget!)
            var expiredValidations = await db.ValidationAttempts
                .Include(v => v.Job)
                .Where(v => v.NodeId != null
                            && v.Status == RenderAttemptStatus.Running
                            && v.LeaseExpiresAtUtc != null
                            && v.LeaseExpiresAtUtc <= now)
                .ToListAsync(cancellationToken);

            foreach (var valAttempt in expiredValidations)
            {
                var job = valAttempt.Job;
                valAttempt.EndedAtUtc = now;

                if (job is null)
                {
                    valAttempt.Status = RenderAttemptStatus.Interrupted;
                    continue;
                }

                if (job.ActiveValidationAttemptId == valAttempt.Id)
                {
                    job.ActiveValidationAttemptId = null;
                }

                if (job.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled)
                {
                    valAttempt.Status = RenderAttemptStatus.Cancelled;
                    valAttempt.ErrorMessage = "Validierungs-Lease während Job-Abbruch abgelaufen.";
                    job.ValidationQueuedAtUtc = null;
                    job.CompletedAtUtc ??= now;
                    if (job.Status != RenderJobStatus.Cancelled)
                    {
                        var ev = job.RecordStatusChange(RenderJobStatus.Cancelled, "Validierungsabbruch nach Lease-Ablauf abgeschlossen.", now);
                        db.Events.Add(ev);
                        publishedEvents.Add(new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, null, null, now, JobStatus: RenderJobStatus.Cancelled.ToString(), Message: ev.Reason));
                    }

                    continue;
                }

                valAttempt.Status = RenderAttemptStatus.Interrupted;
                valAttempt.ErrorMessage = $"Validierungs-Lease abgelaufen – Node '{valAttempt.NodeNameSnapshot}' nicht mehr erreichbar.";

                if (job.Status == RenderJobStatus.Validating)
                {
                    var returnedToDraft = ApplyExpiredValidationBudgetLocked(db, job, now);
                    if (returnedToDraft)
                    {
                        publishedEvents.Add(new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, null, null, now, JobStatus: RenderJobStatus.Draft.ToString(), Message: job.ErrorMessage));
                    }
                }
            }

            // 3. Enforce MaxValidationQueueWaitSeconds for unclaimed Validating jobs
            //    (Pause timeout when all configured local / online remote workers are intentionally
            //    paused by schedule or disabled, so jobs submitted before an overnight render window stay queued.)
            var waitCutoff = now.AddSeconds(-_multiNodeOptions.MaxValidationQueueWaitSeconds);
            var timedOutValidations = await db.Jobs
                .Where(j => j.Status == RenderJobStatus.Validating
                            && j.ActiveValidationAttemptId == null
                            && j.ValidationQueuedAtUtc != null
                            && j.ValidationQueuedAtUtc <= waitCutoff)
                .ToListAsync(cancellationToken);

            if (timedOutValidations.Count > 0)
            {
                var localSettingsForTimeout = await db.LocalWorkerSettings
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == LocalWorkerSettings.SingletonId, cancellationToken);
                var localModeForTimeout = localSettingsForTimeout?.SchedulingMode ?? NodeSchedulingMode.Enabled;
                var localAllowedForTimeout = _multiNodeOptions.EnableLocalRenderWorker &&
                    WorkerScheduleEvaluator.IsWorkerAllowedAt(localModeForTimeout, localSettingsForTimeout?.ScheduleJson, now);
                var localIntentionallyPaused = _multiNodeOptions.EnableLocalRenderWorker && !localAllowedForTimeout;

                var onlineNodesForTimeout = await db.Nodes
                    .AsNoTracking()
                    .Where(n => n.Connectivity == NodeConnectivity.Online)
                    .ToListAsync(cancellationToken);

                var anyRemoteAllowed = onlineNodesForTimeout.Any(n =>
                    WorkerScheduleEvaluator.IsWorkerAllowedAt(n.SchedulingMode, n.ScheduleJson, now));
                var anyRemoteIntentionallyPaused = onlineNodesForTimeout.Any(n =>
                    !WorkerScheduleEvaluator.IsWorkerAllowedAt(n.SchedulingMode, n.ScheduleJson, now));

                var allWorkersIntentionallyPaused =
                    !localAllowedForTimeout && !anyRemoteAllowed && (localIntentionallyPaused || anyRemoteIntentionallyPaused);

                foreach (var job in timedOutValidations)
                {
                    if (allWorkersIntentionallyPaused)
                    {
                        // Postpone validation queue wait while the farm is intentionally paused by schedule/disabled
                        job.ValidationQueuedAtUtc = now;
                        continue;
                    }

                    ReturnValidatingJobToDraftLocked(
                        db,
                        job,
                        $"Kein passender Render-Node innerhalb des Validierungs-Wartezeitlimits ({_multiNodeOptions.MaxValidationQueueWaitSeconds} s) verfügbar.",
                        now);
                    publishedEvents.Add(new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, null, null, now, JobStatus: RenderJobStatus.Draft.ToString(), Message: job.ErrorMessage));
                }
            }

            // 4. Mark silent nodes Offline (without altering SchedulingMode)
            var offlineCutoff = now.AddSeconds(-_multiNodeOptions.NodeOfflineThresholdSeconds);
            var staleNodes = await db.Nodes
                .Where(n => n.Connectivity == NodeConnectivity.Online && n.LastHeartbeatAtUtc < offlineCutoff)
                .ToListAsync(cancellationToken);

            foreach (var node in staleNodes)
            {
                node.Connectivity = NodeConnectivity.Offline;
                _logger.LogWarning("Render-Node '{NodeName}' ({NodeId}) als Offline markiert (letzter Heartbeat: {LastHb:O}).", node.Name, node.Id, node.LastHeartbeatAtUtc);
            }

            // 5. Enforce Hard-Stop schedule cutoffs & manual disables for both local and remote workers
            localWakeupJobs = await EnforceWorkerSchedulesAndHardStopsLockedAsync(db, now, publishedEvents, cancellationToken);

            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _reservationLock.Release();
        }

        if (localWakeupJobs.Count > 0 && _validationQueue is not null)
        {
            foreach (var wakeJobId in localWakeupJobs)
            {
                await _validationQueue.EnqueueForValidationAsync(wakeJobId, cancellationToken);
            }
        }

        foreach (var ev in publishedEvents)
        {
            await _progressReporter.PublishAsync(ev, CancellationToken.None);
        }
    }

    public async Task EnforceWorkerSchedulesAndHardStopsAsync(CancellationToken cancellationToken = default)
    {
        var publishedEvents = new List<JobLiveEventDto>();
        List<Guid> localWakeupJobs;

        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var now = DateTime.UtcNow;

            localWakeupJobs = await EnforceWorkerSchedulesAndHardStopsLockedAsync(db, now, publishedEvents, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _reservationLock.Release();
        }

        if (localWakeupJobs.Count > 0 && _validationQueue is not null)
        {
            foreach (var wakeJobId in localWakeupJobs)
            {
                await _validationQueue.EnqueueForValidationAsync(wakeJobId, cancellationToken);
            }
        }

        foreach (var ev in publishedEvents)
        {
            await _progressReporter.PublishAsync(ev, CancellationToken.None);
        }
    }

    private async Task<List<Guid>> EnforceWorkerSchedulesAndHardStopsLockedAsync(
        RenderServerDbContext db,
        DateTime now,
        List<JobLiveEventDto> publishedEvents,
        CancellationToken cancellationToken)
    {
        var localWakeupJobs = new List<Guid>();

        // 1. Local Controller Worker Hard-Stop & validation wake-up
        var localSettings = await db.LocalWorkerSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == LocalWorkerSettings.SingletonId, cancellationToken);
        var localMode = localSettings?.SchedulingMode ?? NodeSchedulingMode.Enabled;

        if (_multiNodeOptions.EnableLocalRenderWorker &&
            WorkerScheduleEvaluator.ShouldHardStopNow(localMode, localSettings?.ScheduleJson, now))
        {
            PreemptLocalRunningAttempts();
        }
        else if (_multiNodeOptions.EnableLocalRenderWorker &&
                 _validationQueue is not null &&
                 WorkerScheduleEvaluator.IsWorkerAllowedAt(localMode, localSettings?.ScheduleJson, now))
        {
            var waitingValidations = await db.Jobs
                .AsNoTracking()
                .Where(j => j.Status == RenderJobStatus.Validating && j.ActiveValidationAttemptId == null)
                .OrderByDescending(j => j.Priority)
                .ThenBy(j => j.ValidationQueuedAtUtc ?? j.CreatedAtUtc)
                .Select(j => j.Id)
                .ToListAsync(cancellationToken);

            localWakeupJobs.AddRange(waitingValidations);
        }

        // 2. Remote Nodes Hard-Stop preemption (re-queues tasks cleanly WITHOUT burning LeaseRecoveryCount!)
        var allNodes = await db.Nodes.AsNoTracking().ToListAsync(cancellationToken);
        var hardStopNodes = allNodes
            .Where(n => WorkerScheduleEvaluator.ShouldHardStopNow(n.SchedulingMode, n.ScheduleJson, now))
            .ToDictionary(n => n.Id, n => n);

        if (hardStopNodes.Count > 0)
        {
            var hardStopIds = hardStopNodes.Keys.ToList();

            var runningRemoteRenderAttempts = await db.Attempts
                .Include(a => a.Task)
                .ThenInclude(t => t!.Job)
                .Where(a => a.NodeId != null && hardStopIds.Contains(a.NodeId.Value) && a.Status == RenderAttemptStatus.Running)
                .ToListAsync(cancellationToken);

            foreach (var attempt in runningRemoteRenderAttempts)
            {
                var node = hardStopNodes[attempt.NodeId!.Value];
                var reason = node.SchedulingMode == NodeSchedulingMode.Disabled
                    ? $"Node '{node.Name}' wurde deaktiviert (Hard-Stop) – Task zurück in Queue."
                    : $"Zeitfenster von Node '{node.Name}' beendet (Hard-Stop) – Task zurück in Queue.";

                var ev = await PreemptRemoteRenderAttemptLockedAsync(db, attempt, now, reason, cancellationToken);
                if (ev is not null)
                {
                    publishedEvents.Add(ev);
                }
            }

            var runningRemoteValAttempts = await db.ValidationAttempts
                .Include(v => v.Job)
                .Where(v => v.NodeId != null && hardStopIds.Contains(v.NodeId.Value) && v.Status == RenderAttemptStatus.Running)
                .ToListAsync(cancellationToken);

            foreach (var valAttempt in runningRemoteValAttempts)
            {
                var node = hardStopNodes[valAttempt.NodeId!.Value];
                var reason = node.SchedulingMode == NodeSchedulingMode.Disabled
                    ? $"Node '{node.Name}' wurde deaktiviert (Hard-Stop) – Validierung zurück in Queue."
                    : $"Zeitfenster von Node '{node.Name}' beendet (Hard-Stop) – Validierung zurück in Queue.";

                PreemptRemoteValidationAttemptLocked(valAttempt, now, reason);
            }
        }

        return localWakeupJobs;
    }

    private async Task<JobLiveEventDto?> PreemptRemoteRenderAttemptLockedAsync(
        RenderServerDbContext db,
        RenderAttempt attempt,
        DateTime now,
        string reason,
        CancellationToken cancellationToken)
    {
        var task = attempt.Task;
        var job = task?.Job;

        attempt.Status = RenderAttemptStatus.Interrupted;
        attempt.EndedAtUtc = now;
        attempt.ErrorMessage = reason;

        if (task is null || job is null)
        {
            return null;
        }

        if (task.ActiveAttemptId == attempt.Id)
        {
            task.ActiveAttemptId = null;
        }

        if (job.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled)
        {
            attempt.Status = RenderAttemptStatus.Cancelled;
            task.Status = RenderTaskStatus.Cancelled;
            task.CompletedAtUtc ??= now;
            await UpdateJobStatusAfterTaskChangeAsync(db, job, now, "Abbruch abgeschlossen.", cancellationToken);
            return new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, task.Id, attempt.Id, now, JobStatus: job.Status.ToString(), Message: "Abbruch abgeschlossen.");
        }

        var taskFrames = task.GetFrameNumbers();
        var validCount = await db.Artifacts
            .Where(a => a.JobId == job.Id
                        && a.IntegrityStatus == ArtifactIntegrityStatus.Valid
                        && taskFrames.Contains(a.FrameNumber))
            .Select(a => a.FrameNumber)
            .Distinct()
            .CountAsync(cancellationToken);

        if (taskFrames.Count > 0 && validCount >= taskFrames.Count)
        {
            task.Status = RenderTaskStatus.Completed;
            task.ProgressPercent = 100.0;
            task.CompletedAtUtc ??= now;
            task.ErrorMessage = null;
            await UpdateJobStatusAfterTaskChangeAsync(db, job, now, $"Task #{task.SequenceNumber} anhand vollständiger Frames abgeschlossen.", cancellationToken);
            return new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, task.Id, attempt.Id, now, JobStatus: job.Status.ToString(), Message: $"Task #{task.SequenceNumber} abgeschlossen.");
        }

        // Schedule Hard-Stop is an intentional preemption — re-queue cleanly WITHOUT burning LeaseRecoveryCount or RetryCount!
        task.Status = RenderTaskStatus.Queued;
        task.ProgressPercent = taskFrames.Count > 0
            ? Math.Round((double)validCount / taskFrames.Count * 100.0, 1)
            : 0.0;
        task.ErrorMessage = null;
        await UpdateJobStatusAfterTaskChangeAsync(db, job, now, reason, cancellationToken);
        return new JobLiveEventDto(LiveEventTypes.StatusChanged, job.Id, task.Id, attempt.Id, now, JobStatus: job.Status.ToString(), Message: reason);
    }

    private static void PreemptRemoteValidationAttemptLocked(
        RenderValidationAttempt valAttempt,
        DateTime now,
        string reason)
    {
        valAttempt.Status = RenderAttemptStatus.Interrupted;
        valAttempt.EndedAtUtc = now;
        valAttempt.ErrorMessage = reason;

        var job = valAttempt.Job;
        if (job is not null && job.ActiveValidationAttemptId == valAttempt.Id)
        {
            job.ActiveValidationAttemptId = null;
            if (job.Status == RenderJobStatus.Validating)
            {
                job.ValidationQueuedAtUtc = now;
            }
        }
    }

    public async Task RunOrphanUploadSweepAsync(bool includeRecent, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await RunOrphanUploadSweepInternalAsync(db, includeRecent, cancellationToken);
    }

    private async Task RunOrphanUploadSweepInternalAsync(
        RenderServerDbContext db,
        bool includeRecent,
        CancellationToken cancellationToken)
    {
        var minAge = includeRecent
            ? TimeSpan.Zero
            : TimeSpan.FromMinutes(Math.Max(0, _multiNodeOptions.OrphanUploadMinAgeMinutes));

        var jobs = await db.Jobs
            .AsNoTracking()
            .Select(j => new { j.Id, j.StorageDirectory })
            .ToListAsync(cancellationToken);

        foreach (var job in jobs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Re-query SQLite right before sweeping this job's orphaned upload folders
            var artifactPaths = await db.Artifacts
                .AsNoTracking()
                .Where(a => a.JobId == job.Id)
                .Select(a => new { a.RelativePath, a.PreviewRelativePath })
                .ToListAsync(cancellationToken);

            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in artifactPaths)
            {
                if (!string.IsNullOrWhiteSpace(a.RelativePath))
                {
                    referenced.Add(a.RelativePath);
                }

                if (!string.IsNullOrWhiteSpace(a.PreviewRelativePath))
                {
                    referenced.Add(a.PreviewRelativePath);
                }
            }

            await _storage.SweepOrphanUploadsAsync(
                job.StorageDirectory,
                referenced,
                uploadId => _activeUploadRegistry.IsActive(uploadId),
                minAge,
                cancellationToken);
        }
    }

    private bool ApplyExpiredValidationBudgetLocked(RenderServerDbContext db, RenderJob job, DateTime now)
    {
        // Identical check-before-increment rule as RenderTask: Max=N permits exactly N recoveries
        if (job.ValidationLeaseRecoveryCount < _multiNodeOptions.MaxLeaseRecoveriesPerValidation)
        {
            job.ValidationLeaseRecoveryCount++;
            job.ValidationQueuedAtUtc = now;
            return false;
        }

        ReturnValidatingJobToDraftLocked(
            db,
            job,
            "Maximale Anzahl an Validierungs-Lease-Wiederherstellungen überschritten – bitte Auftrag erneut einreihen.",
            now);
        return true;
    }

    private static void ReturnValidatingJobToDraftLocked(
        RenderServerDbContext db,
        RenderJob job,
        string reason,
        DateTime now)
    {
        job.ErrorMessage = reason;
        job.ActiveValidationAttemptId = null;
        job.ValidationQueuedAtUtc = null;
        var ev = job.RecordStatusChange(RenderJobStatus.Draft, reason, now);
        db.Events.Add(ev);
    }

    private static async Task<int> GetOccupiedNodeSlotsAsync(
        RenderServerDbContext db,
        Guid nodeId,
        CancellationToken cancellationToken)
    {
        var activeRenders = await db.Attempts
            .CountAsync(a => a.NodeId == nodeId && a.Status == RenderAttemptStatus.Running, cancellationToken);
        var activeValidations = await db.ValidationAttempts
            .CountAsync(v => v.NodeId == nodeId && v.Status == RenderAttemptStatus.Running, cancellationToken);
        return activeRenders + activeValidations;
    }

    private static void ValidateActiveRemoteRenderFence(
        RenderAttempt attempt,
        Guid nodeId,
        Guid leaseToken,
        int frameNumber,
        DateTime now)
    {
        if (attempt.NodeId != nodeId || attempt.LeaseToken != leaseToken)
        {
            throw new DomainConflictException("Ungültiger Node oder ungültiges LeaseToken (lease_token_mismatch).");
        }

        var task = attempt.Task;
        var job = task?.Job;

        if (attempt.Status != RenderAttemptStatus.Running ||
            task is null ||
            job is null ||
            task.ActiveAttemptId != attempt.Id ||
            !attempt.LeaseExpiresAtUtc.HasValue ||
            attempt.LeaseExpiresAtUtc.Value <= now)
        {
            throw new DomainConflictException("Lease für diesen Render-Attempt ist abgelaufen oder nicht mehr aktiv (lease_expired).");
        }

        if (job.Status is not (RenderJobStatus.Queued or RenderJobStatus.Running))
        {
            throw new DomainConflictException($"Job befindet sich im Status '{job.Status}' und akzeptiert keine Frames mehr (job_not_active).");
        }

        if (!task.GetFrameNumbers().Contains(frameNumber))
        {
            throw new DomainValidationException($"Frame {frameNumber} gehört nicht zu Task '{task.Id}'.");
        }
    }

    private static RenderAttemptStatus DetermineExpectedRenderAttemptStatus(
        CompleteRemoteAttemptRequest request,
        RenderJobStatus jobStatus)
    {
        if (jobStatus is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled || request.WasCancelled)
        {
            return RenderAttemptStatus.Cancelled;
        }

        if (request.WasHostShutdown)
        {
            return RenderAttemptStatus.Interrupted;
        }

        return request.Succeeded ? RenderAttemptStatus.Completed : RenderAttemptStatus.Failed;
    }

    private static RenderAttemptStatus DetermineExpectedValidationAttemptStatus(
        CompleteRemoteValidationRequest request,
        RenderJobStatus jobStatus)
    {
        if (jobStatus is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled || request.WasCancelled)
        {
            return RenderAttemptStatus.Cancelled;
        }

        if (request.WasHostShutdown)
        {
            return RenderAttemptStatus.Interrupted;
        }

        return request.IsValid ? RenderAttemptStatus.Completed : RenderAttemptStatus.Failed;
    }
}
