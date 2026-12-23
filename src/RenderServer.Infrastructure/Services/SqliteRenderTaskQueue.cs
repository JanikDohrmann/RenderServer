using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Contracts.Events;
using RenderServer.Domain.Entities;
using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;
using RenderServer.Domain.Planning;
using RenderServer.Domain.Scheduling;
using RenderServer.Infrastructure.Persistence;

namespace RenderServer.Infrastructure.Services;

public sealed partial class SqliteRenderTaskQueue : IRenderTaskQueue, INodeTaskCoordinator, IDisposable
{
    private readonly IDbContextFactory<RenderServerDbContext> _dbFactory;
    private readonly IJobStorage _storage;
    private readonly IRenderProgressReporter _progressReporter;
    private readonly BlenderOptions _blenderOptions;
    private readonly MultiNodeOptions _multiNodeOptions;
    private readonly IActiveUploadRegistry _activeUploadRegistry;
    private readonly IJobValidationQueue? _validationQueue;
    private readonly IBlenderProfileResolver? _localProfileResolver;
    private readonly IJobLifecycleCoordinator _lifecycleCoordinator;
    private readonly ILogger<SqliteRenderTaskQueue> _logger;
    private readonly SemaphoreSlim _reservationLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, CancellationTokenSource>> _runningCts = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _localPreemptCts = new();

    public void Dispose() => _reservationLock.Dispose();

    public SqliteRenderTaskQueue(
        IDbContextFactory<RenderServerDbContext> dbFactory,
        IJobStorage storage,
        IRenderProgressReporter progressReporter,
        IOptions<BlenderOptions> blenderOptions,
        ILogger<SqliteRenderTaskQueue> logger,
        IOptions<MultiNodeOptions>? multiNodeOptions = null,
        IActiveUploadRegistry? activeUploadRegistry = null,
        IJobValidationQueue? validationQueue = null,
        IBlenderProfileResolver? localProfileResolver = null,
        IJobLifecycleCoordinator? lifecycleCoordinator = null)
    {
        _dbFactory = dbFactory;
        _storage = storage;
        _progressReporter = progressReporter;
        _blenderOptions = blenderOptions.Value;
        _multiNodeOptions = multiNodeOptions?.Value ?? new MultiNodeOptions();
        _activeUploadRegistry = activeUploadRegistry ?? new Storage.ActiveUploadRegistry();
        _validationQueue = validationQueue;
        _localProfileResolver = localProfileResolver;
        _lifecycleCoordinator = lifecycleCoordinator ?? new JobLifecycleCoordinator();
        _logger = logger;
    }

    public void RegisterRunningAttemptCancellation(Guid jobId, Guid attemptId, CancellationTokenSource cts)
    {
        var map = _runningCts.GetOrAdd(jobId, _ => new ConcurrentDictionary<Guid, CancellationTokenSource>());
        map[attemptId] = cts;
    }

    public void UnregisterRunningAttemptCancellation(Guid jobId, Guid attemptId)
    {
        if (_runningCts.TryGetValue(jobId, out var map))
        {
            map.TryRemove(attemptId, out _);
            if (map.IsEmpty)
            {
                _runningCts.TryRemove(jobId, out _);
            }
        }
    }

    public void RegisterRunningAttemptPreemption(Guid attemptId, CancellationTokenSource cts)
    {
        _localPreemptCts[attemptId] = cts;
    }

    public void UnregisterRunningAttemptPreemption(Guid attemptId)
    {
        _localPreemptCts.TryRemove(attemptId, out _);
    }

    public void PreemptLocalRunningAttempts()
    {
        foreach (var (_, cts) in _localPreemptCts)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignore disposed CTS
            }
        }
    }

    private async Task<bool> IsLocalWorkerAllowedAsync(RenderServerDbContext db, DateTime utcNow, CancellationToken cancellationToken)
    {
        if (!_multiNodeOptions.EnableLocalRenderWorker)
        {
            return false;
        }

        var settings = await db.LocalWorkerSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == LocalWorkerSettings.SingletonId, cancellationToken);

        var mode = settings?.SchedulingMode ?? NodeSchedulingMode.Enabled;
        return WorkerScheduleEvaluator.IsWorkerAllowedAt(mode, settings?.ScheduleJson, utcNow);
    }

    public async Task<ClaimedRenderTask?> ClaimNextTaskAsync(CancellationToken cancellationToken)
    {
        if (!_multiNodeOptions.EnableLocalRenderWorker)
        {
            return null;
        }

        Contracts.Nodes.NodeCapabilitiesDto? localCapabilities = null;
        if (_localProfileResolver is not null)
        {
            var localProfiles = await _localProfileResolver.GetProfilesAsync(forceRefresh: false, cancellationToken);
            var available = localProfiles
                .Where(p => p.IsAvailable && !string.IsNullOrWhiteSpace(p.DetectedVersion))
                .Select(p => new Contracts.Nodes.NodeProfileCapabilityDto(
                    p.Key, p.DisplayName, p.DetectedVersion, p.AvailableBackends, p.Devices))
                .ToList();
            localCapabilities = new Contracts.Nodes.NodeCapabilitiesDto(available, []);
        }

        // Step 1: Discover matching queued candidates WITHOUT holding _reservationLock
        List<(Guid TaskId, Guid JobId, int SceneRevision, bool HasScenePackage)> eligibleCandidates;
        await using (var readDb = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            if (!await IsLocalWorkerAllowedAsync(readDb, DateTime.UtcNow, cancellationToken))
            {
                return null;
            }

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
                .Where(c => c.Job is not null &&
                            (localCapabilities is null || CapabilityMatcher.CanNodeRenderJob(localCapabilities, c.Job)))
                .Select(c => (c.Id, c.JobId, c.Job!.SceneRevision, c.Job.ScenePackageType != ScenePackageType.None))
                .ToList();
        }

        foreach (var (candidateTaskId, candidateJobId, expectedRevision, hasScenePackage) in eligibleCandidates)
        {
            // Step 2: Verify/ensure immutable scene package OUTSIDE _reservationLock (unified with Remote!)
            if (hasScenePackage)
            {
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
            }

            // Step 3: Re-acquire _reservationLock & reserve atomically
            await _reservationLock.WaitAsync(cancellationToken);
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

                if (!await IsLocalWorkerAllowedAsync(db, DateTime.UtcNow, cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return null;
                }

                var candidate = await db.Tasks
                    .Include(t => t.Job)
                    .FirstOrDefaultAsync(t => t.Id == candidateTaskId && t.Status == RenderTaskStatus.Queued, cancellationToken);

                if (candidate is null ||
                    candidate.Job is null ||
                    (candidate.Job.Status != RenderJobStatus.Queued && candidate.Job.Status != RenderJobStatus.Running) ||
                    (expectedRevision > 0 && candidate.Job.SceneRevision != expectedRevision))
                {
                    await tx.RollbackAsync(cancellationToken);
                    continue;
                }

            var job = candidate.Job;
            var allTaskFrames = candidate.GetFrameNumbers();
            var taskArtifacts = await db.Artifacts
                .Where(a => a.JobId == job.Id && allTaskFrames.Contains(a.FrameNumber))
                .ToListAsync(cancellationToken);

            var now = DateTime.UtcNow;

            // If any artifact of this task is not Valid (e.g. QuarantinePending), attempt quarantine before claiming.
            var nonValidArtifacts = taskArtifacts.Where(a => a.IntegrityStatus != ArtifactIntegrityStatus.Valid).ToList();
            if (nonValidArtifacts.Count > 0)
            {
                var stillBlocked = new List<int>();
                foreach (var bad in nonValidArtifacts)
                {
                    var isolated = await _storage.QuarantinePublishedArtifactAsync(
                        job.StorageDirectory,
                        bad.RelativePath,
                        bad.PreviewRelativePath,
                        "claim_quarantine_retry",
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
                    candidate.Status = RenderTaskStatus.Failed;
                    candidate.ActiveAttemptId = null;
                    candidate.CompletedAtUtc = now;
                    candidate.ErrorMessage = $"Beschädigtes Artefakt (Frame {string.Join(", ", stillBlocked)}) ist weiterhin gesperrt – Quarantäne fehlgeschlagen.";
                    job.ErrorMessage = candidate.ErrorMessage;
                    await UpdateJobStatusAfterTaskChangeAsync(db, job, now, candidate.ErrorMessage, cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    return null;
                }

                await db.SaveChangesAsync(cancellationToken);
            }

            var alreadyPublishedFrames = await db.Artifacts
                .Where(a => a.JobId == job.Id && a.IntegrityStatus == ArtifactIntegrityStatus.Valid)
                .Select(a => a.FrameNumber)
                .ToListAsync(cancellationToken);

            var publishedSet = alreadyPublishedFrames.ToHashSet();
            var pendingFrames = allTaskFrames.Where(f => !publishedSet.Contains(f)).ToList();

            // If all frames of this task are already validated & published (e.g. after crash/retry), complete immediately without invoking Blender
            if (pendingFrames.Count == 0)
            {
                candidate.Status = RenderTaskStatus.Completed;
                candidate.ActiveAttemptId = null;
                candidate.ProgressPercent = 100.0;
                candidate.CompletedAtUtc = now;
                await UpdateJobStatusAfterTaskChangeAsync(db, job, now, "Alle Frames des Tasks waren bereits veröffentlicht.", cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
                return null;
            }

            // Conditional update ensures atomicity even across multiple processes
            var attemptId = Guid.NewGuid();
            var updatedRows = await db.Tasks
                .Where(t => t.Id == candidate.Id && t.Status == RenderTaskStatus.Queued)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(t => t.Status, RenderTaskStatus.Running)
                        .SetProperty(t => t.ActiveAttemptId, attemptId)
                        .SetProperty(t => t.StartedAtUtc, now)
                        .SetProperty(t => t.ErrorMessage, (string?)null),
                    cancellationToken);

            if (updatedRows == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return null;
            }

            var logPath = _storage.GetAttemptLogPath(job.StorageDirectory, candidate.Id, attemptId);
            var relativeLogPath = Path.GetRelativePath(_storage.GetJobRootPath(job.StorageDirectory), logPath).Replace('\\', '/');

            var attempt = new RenderAttempt
            {
                Id = attemptId,
                TaskId = candidate.Id,
                Status = RenderAttemptStatus.Running,
                BlenderVersion = job.BlenderVersion ?? string.Empty,
                LogFilePath = relativeLogPath,
                StartedAtUtc = now,
                LastProgressAtUtc = now
            };
            db.Attempts.Add(attempt);

            if (job.Status == RenderJobStatus.Queued)
            {
                job.StartedAtUtc ??= now;
                var ev = job.RecordStatusChange(RenderJobStatus.Running, $"Task #{candidate.SequenceNumber} gestartet.", now);
                db.Events.Add(ev);
            }

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            await _progressReporter.PublishAsync(new JobLiveEventDto(
                LiveEventTypes.StatusChanged,
                job.Id,
                candidate.Id,
                attemptId,
                now,
                JobStatus: job.Status.ToString(),
                Message: $"Task #{candidate.SequenceNumber} gestartet ({pendingFrames.Count} Frames)."), cancellationToken);

            return new ClaimedRenderTask(
                job.Id,
                candidate.Id,
                attemptId,
                job.Name,
                job.BlenderProfileKey,
                job.BlenderVersion ?? string.Empty,
                job.ComputeDevice,
                job.ResolvedBackend ?? "CPU",
                job.OutputFormat,
                job.ColorDepth,
                job.RequestedOverridesJson,
                job.StorageDirectory,
                job.SceneEntryRelativePath ?? string.Empty,
                pendingFrames,
                job.TotalRequestedFrameCount,
                publishedSet.Count,
                job.ExpectedWidth,
                job.ExpectedHeight,
                job.BackendConsistencyPolicy,
                job.BlenderVersionMatchPolicy,
                job.ScenePackageType,
                job.ScenePackageRelativePath,
                job.ScenePackageSha256);
            }
            finally
            {
                _reservationLock.Release();
            }
        }

        return null;
    }

    public async Task<bool> IsAttemptActiveAndNotCancelledAsync(
        Guid jobId,
        Guid taskId,
        Guid attemptId,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var state = await db.Tasks
            .Where(t => t.Id == taskId && t.JobId == jobId)
            .Select(t => new { t.Status, t.ActiveAttemptId, JobStatus = t.Job!.Status })
            .FirstOrDefaultAsync(cancellationToken);

        return state is not null
               && state.Status == RenderTaskStatus.Running
               && state.ActiveAttemptId == attemptId
               && state.JobStatus is not RenderJobStatus.Cancelling and not RenderJobStatus.Cancelled;
    }

    public async Task<Guid?> RegisterPublishedArtifactAsync(
        Guid jobId,
        Guid taskId,
        Guid attemptId,
        PublishedArtifactInfo artifact,
        CancellationToken cancellationToken)
    {
        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

            var task = await db.Tasks
                .Include(t => t.Job)
                .FirstOrDefaultAsync(t => t.Id == taskId && t.JobId == jobId, cancellationToken);

            if (task is null || task.Job is null || task.ActiveAttemptId != attemptId)
            {
                await tx.RollbackAsync(cancellationToken);
                return null;
            }

            if (task.Job.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled)
            {
                await tx.RollbackAsync(cancellationToken);
                return null;
            }

            // Never overwrite an already registered valid original; refuse if a QuarantinePending/non-valid blocker exists
            var existing = await db.Artifacts
                .FirstOrDefaultAsync(a => a.JobId == jobId && a.FrameNumber == artifact.FrameNumber, cancellationToken);

            if (existing is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return existing.IntegrityStatus == ArtifactIntegrityStatus.Valid ? existing.Id : null;
            }

            var now = DateTime.UtcNow;
            var entity = new JobArtifact
            {
                Id = Guid.NewGuid(),
                JobId = jobId,
                AttemptId = attemptId,
                FrameNumber = artifact.FrameNumber,
                FileName = artifact.FileName,
                RelativePath = artifact.RelativePath,
                ContentType = artifact.ContentType,
                SizeBytes = artifact.SizeBytes,
                Sha256 = artifact.Sha256,
                Width = artifact.Width,
                Height = artifact.Height,
                PreviewStatus = artifact.PreviewStatus,
                PreviewRelativePath = artifact.PreviewRelativePath,
                PreviewError = artifact.PreviewError,
                IntegrityStatus = ArtifactIntegrityStatus.Valid,
                CreatedAtUtc = now
            };
            db.Artifacts.Add(entity);

            var attempt = await db.Attempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
            if (attempt is not null)
            {
                attempt.LastProgressAtUtc = now;
            }

            var taskFrames = task.GetFrameNumbers();
            var publishedCountForTask = await db.Artifacts
                .CountAsync(a => a.JobId == jobId && a.IntegrityStatus == ArtifactIntegrityStatus.Valid && taskFrames.Contains(a.FrameNumber), cancellationToken) + 1;

            task.CurrentFrame = artifact.FrameNumber;
            task.ProgressPercent = taskFrames.Count > 0
                ? Math.Round(Math.Min(100.0, (double)publishedCountForTask / taskFrames.Count * 100.0), 1)
                : 0;

            var totalPublishedForJob = await db.Artifacts
                .CountAsync(a => a.JobId == jobId && a.IntegrityStatus == ArtifactIntegrityStatus.Valid, cancellationToken) + 1;

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            var jobPercent = FramePlanner.CalculateJobProgress(
                task.Job.Status,
                task.Job.TotalRequestedFrameCount,
                totalPublishedForJob,
                0);

            await _progressReporter.PublishAsync(new JobLiveEventDto(
                LiveEventTypes.ArtifactPublished,
                jobId,
                taskId,
                attemptId,
                now,
                JobStatus: task.Job.Status.ToString(),
                FrameNumber: artifact.FrameNumber,
                JobProgressPercent: jobPercent,
                EstimatedRemainingSeconds: _progressReporter.GetEstimatedRemainingSeconds(jobId, Math.Max(0, task.Job.TotalRequestedFrameCount - totalPublishedForJob)),
                ArtifactId: entity.Id,
                Message: $"Frame {artifact.FrameNumber} veröffentlicht."), cancellationToken);

            return entity.Id;
        }
        finally
        {
            _reservationLock.Release();
        }
    }

    public async Task UpdateAttemptProgressAsync(
        Guid jobId,
        Guid taskId,
        Guid attemptId,
        int frameNumber,
        int? currentSample,
        int? totalSamples,
        double? lastFrameSeconds,
        CancellationToken cancellationToken)
    {
        if (lastFrameSeconds.HasValue)
        {
            _progressReporter.RecordFrameDuration(jobId, lastFrameSeconds.Value);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTime.UtcNow;
        await db.Attempts
            .Where(a => a.Id == attemptId && a.Status == RenderAttemptStatus.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.LastProgressAtUtc, now), cancellationToken);

        await db.Tasks
            .Where(t => t.Id == taskId && t.ActiveAttemptId == attemptId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CurrentFrame, frameNumber), cancellationToken);
    }

    public async Task CompleteAttemptAsync(
        Guid jobId,
        Guid taskId,
        Guid attemptId,
        RenderExecutionResult result,
        CancellationToken cancellationToken)
    {
        JobLiveEventDto? liveEvent = null;

        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

            var task = await db.Tasks
                .Include(t => t.Job)
                .FirstOrDefaultAsync(t => t.Id == taskId && t.JobId == jobId, cancellationToken);

            var attempt = await db.Attempts.FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
            if (task is null || task.Job is null || attempt is null || task.ActiveAttemptId != attemptId)
            {
                await tx.RollbackAsync(cancellationToken);
                return;
            }

            liveEvent = await CompleteAttemptCoreLockedAsync(db, task.Job, task, attempt, result, DateTime.UtcNow, cancellationToken);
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

    private async Task<JobLiveEventDto> CompleteAttemptCoreLockedAsync(
        RenderServerDbContext db,
        RenderJob job,
        RenderTask task,
        RenderAttempt attempt,
        RenderExecutionResult result,
        DateTime now,
        CancellationToken cancellationToken)
    {
        attempt.EndedAtUtc = now;
        attempt.ExitCode = result.ExitCode;
        attempt.DeviceInfoJson = result.DeviceInfoJson;
        attempt.EffectiveSettingsJson = result.EffectiveSettingsJson;
        attempt.ErrorMessage = result.ErrorMessage;

        // Persisted Cancelling / user cancellation takes precedence over everything else
        if (job.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled || result.WasCancelled)
        {
            attempt.Status = RenderAttemptStatus.Cancelled;
            task.Status = RenderTaskStatus.Cancelled;
            task.ActiveAttemptId = null;
            task.CompletedAtUtc = now;
            task.ErrorMessage = "Abgebrochen.";

            await UpdateJobStatusAfterTaskChangeAsync(db, job, now, "Auftrag abgebrochen.", cancellationToken);
            return BuildStatusEvent(job, task.Id, attempt.Id, now, "Auftrag abgebrochen.");
        }

        // Graceful host shutdown must NOT cancel the task permanently — mark attempt Interrupted and re-queue
        if (result.WasHostShutdown)
        {
            attempt.Status = RenderAttemptStatus.Interrupted;
            attempt.ErrorMessage = result.ErrorMessage ?? "Durch regulären Server-Shutdown unterbrochen.";
            task.ActiveAttemptId = null;

            var existingFrames = await db.Artifacts
                .Where(a => a.JobId == job.Id && a.IntegrityStatus == ArtifactIntegrityStatus.Valid)
                .Select(a => a.FrameNumber)
                .ToListAsync(cancellationToken);
            var existingSet = existingFrames.ToHashSet();
            var framesOfTask = task.GetFrameNumbers();

            if (framesOfTask.All(f => existingSet.Contains(f)))
            {
                task.Status = RenderTaskStatus.Completed;
                task.ProgressPercent = 100.0;
                task.CompletedAtUtc = now;
                task.ErrorMessage = null;
            }
            else
            {
                task.Status = RenderTaskStatus.Queued;
                task.ErrorMessage = "Durch Server-Shutdown unterbrochen – für Neustart vorgemerkt.";
            }

            await UpdateJobStatusAfterTaskChangeAsync(db, job, now, "Server-Shutdown: Task für Neustart vorgemerkt.", cancellationToken);
            return BuildStatusEvent(job, task.Id, attempt.Id, now, "Server-Shutdown: Task für Neustart vorgemerkt.");
        }

        var taskFrames = task.GetFrameNumbers();
        var publishedFrames = await db.Artifacts
            .Where(a => a.JobId == job.Id && a.IntegrityStatus == ArtifactIntegrityStatus.Valid)
            .Select(a => a.FrameNumber)
            .ToListAsync(cancellationToken);

        var publishedSet = publishedFrames.ToHashSet();
        var allTaskFramesPresent = taskFrames.All(f => publishedSet.Contains(f));

        if (result.Succeeded && allTaskFramesPresent)
        {
            attempt.Status = RenderAttemptStatus.Completed;
            task.Status = RenderTaskStatus.Completed;
            task.ActiveAttemptId = null;
            task.ProgressPercent = 100.0;
            task.CompletedAtUtc = now;
            task.ErrorMessage = null;

            await UpdateJobStatusAfterTaskChangeAsync(db, job, now, $"Task #{task.SequenceNumber} abgeschlossen.", cancellationToken);
            return BuildStatusEvent(job, task.Id, attempt.Id, now, $"Task #{task.SequenceNumber} abgeschlossen.");
        }

        // Failure path: preserve original error in attempt history
        var failureReason = result.ErrorMessage ??
                            (allTaskFramesPresent ? "Unbekannter Fehler beim Rendern." : "Nicht alle angeforderten Frames wurden erzeugt.");
        attempt.Status = RenderAttemptStatus.Failed;
        attempt.ErrorMessage = failureReason;
        task.ActiveAttemptId = null;
        task.ErrorMessage = failureReason;

        if (result.IsTransientFailure && task.RetryCount < _blenderOptions.MaxRetries)
        {
            task.RetryCount++;
            task.Status = RenderTaskStatus.Queued;
            var retryMsg = $"Task #{task.SequenceNumber} fehlgeschlagen ({failureReason}). Automatischer Versuch {task.RetryCount}/{_blenderOptions.MaxRetries} eingereiht.";
            await UpdateJobStatusAfterTaskChangeAsync(db, job, now, retryMsg, cancellationToken);
            return BuildStatusEvent(job, task.Id, attempt.Id, now, retryMsg);
        }

        task.Status = RenderTaskStatus.Failed;
        task.CompletedAtUtc = now;
        job.ErrorMessage = failureReason;

        await UpdateJobStatusAfterTaskChangeAsync(db, job, now, $"Task #{task.SequenceNumber} fehlgeschlagen: {failureReason}", cancellationToken);
        return BuildStatusEvent(job, task.Id, attempt.Id, now, $"Task #{task.SequenceNumber} fehlgeschlagen.");
    }

    private static JobLiveEventDto BuildStatusEvent(RenderJob job, Guid taskId, Guid attemptId, DateTime utcNow, string message) =>
        new(
            LiveEventTypes.StatusChanged,
            job.Id,
            taskId,
            attemptId,
            utcNow,
            JobStatus: job.Status.ToString(),
            JobProgressPercent: job.Status == RenderJobStatus.Completed ? 100.0 : null,
            Message: message);

    public async Task RequestJobCancellationAsync(Guid jobId, string? reason, CancellationToken cancellationToken)
    {
        List<CancellationTokenSource> toCancel = [];
        RenderJobStatus finalStatus;
        var now = DateTime.UtcNow;

        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

            var job = await db.Jobs
                .Include(j => j.Tasks)
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
                ?? throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");

            // Repeated cancel is idempotent / no-op
            if (job.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled)
            {
                await tx.RollbackAsync(cancellationToken);
                return;
            }

            if (!job.CanCancel)
            {
                throw new DomainConflictException($"Job im Status '{job.Status}' kann nicht abgebrochen werden.");
            }

            var ev1 = job.RecordStatusChange(RenderJobStatus.Cancelling, reason ?? "Abbruch angefordert.", now);
            db.Events.Add(ev1);

            foreach (var queuedTask in job.Tasks.Where(t => t.Status == RenderTaskStatus.Queued))
            {
                queuedTask.Status = RenderTaskStatus.Cancelled;
                queuedTask.CompletedAtUtc = now;
                queuedTask.ErrorMessage = "Abgebrochen.";
            }

            var hasRunningTask = job.Tasks.Any(t => t.Status == RenderTaskStatus.Running);
            var hasRunningValidation = job.ActiveValidationAttemptId.HasValue;
            if (!hasRunningTask && !hasRunningValidation)
            {
                job.CompletedAtUtc = now;
                job.ValidationQueuedAtUtc = null;
                var ev2 = job.RecordStatusChange(RenderJobStatus.Cancelled, "Alle wartenden Tasks abgebrochen.", now);
                db.Events.Add(ev2);
            }

            finalStatus = job.Status;
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            if (_runningCts.TryGetValue(jobId, out var runningMap))
            {
                toCancel.AddRange(runningMap.Values);
            }
        }
        finally
        {
            _reservationLock.Release();
        }

        foreach (var cts in toCancel)
        {
            try { await cts.CancelAsync(); } catch { }
        }

        _progressReporter.ClearJobMetrics(jobId);
        await _progressReporter.PublishAsync(new JobLiveEventDto(
            LiveEventTypes.StatusChanged,
            jobId,
            null,
            null,
            now,
            JobStatus: finalStatus.ToString(),
            Message: reason ?? "Abbruch angefordert."), cancellationToken);
    }

    public async Task RunStartupRecoveryAsync(CancellationToken cancellationToken)
    {
        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var now = DateTime.UtcNow;

            // Step 1a: Reset interrupted Uploading jobs back to Draft
            var interruptedUploads = await db.Jobs
                .Where(j => j.Status == RenderJobStatus.Uploading)
                .ToListAsync(cancellationToken);

            foreach (var job in interruptedUploads)
            {
                job.ErrorMessage = "Vorgang 'Uploading' wurde durch einen Server-Neustart unterbrochen.";
                var ev = job.RecordStatusChange(RenderJobStatus.Draft, job.ErrorMessage, now);
                db.Events.Add(ev);
            }

            // Step 1b: Reconcile Validating jobs (preserve valid remote leases; re-enqueue unclaimed/local ones)
            var validatingJobs = await db.Jobs
                .AsSplitQuery()
                .Include(j => j.ValidationAttempts)
                .Where(j => j.Status == RenderJobStatus.Validating)
                .ToListAsync(cancellationToken);

            var jobsToRequeueLocalValidation = new List<Guid>();
            foreach (var job in validatingJobs)
            {
                var runningValidations = job.ValidationAttempts
                    .Where(v => v.Status == RenderAttemptStatus.Running)
                    .ToList();

                var hasValidRemoteLease = false;
                foreach (var valAttempt in runningValidations)
                {
                    var isRemote = valAttempt.NodeId.HasValue;
                    var isLeaseValid = isRemote && valAttempt.LeaseExpiresAtUtc.HasValue && valAttempt.LeaseExpiresAtUtc.Value > now;
                    if (isLeaseValid)
                    {
                        hasValidRemoteLease = true;
                        continue;
                    }

                    // Local validation attempt died with controller, OR remote validation lease already expired
                    valAttempt.Status = RenderAttemptStatus.Interrupted;
                    valAttempt.EndedAtUtc = now;
                    valAttempt.ErrorMessage = isRemote
                        ? "Validierungs-Lease während Server-Neustart abgelaufen."
                        : "Lokale Validierung durch Server-Neustart unterbrochen.";

                    if (job.ActiveValidationAttemptId == valAttempt.Id)
                    {
                        job.ActiveValidationAttemptId = null;
                    }

                    if (isRemote)
                    {
                        ApplyExpiredValidationBudgetLocked(db, job, now);
                    }
                    else
                    {
                        job.ValidationQueuedAtUtc = now;
                        await _storage.CleanupValidationAttemptDirectoryAsync(job.StorageDirectory, valAttempt.Id, cancellationToken);
                    }
                }

                if (job.Status == RenderJobStatus.Validating && !hasValidRemoteLease)
                {
                    job.ActiveValidationAttemptId = null;
                    job.ValidationQueuedAtUtc ??= now;

                    // Check validation queue wait timeout immediately if already exceeded
                    if (job.ValidationQueuedAtUtc.Value.AddSeconds(_multiNodeOptions.MaxValidationQueueWaitSeconds) <= now)
                    {
                        ReturnValidatingJobToDraftLocked(
                            db,
                            job,
                            "Kein passender Render-Node innerhalb des Validierungs-Wartezeitlimits verfügbar.",
                            now);
                    }
                    else if (_multiNodeOptions.EnableLocalRenderWorker)
                    {
                        jobsToRequeueLocalValidation.Add(job.Id);
                    }
                }
            }

            // Step 1c: Reconcile open Cancelling jobs (keep valid remote leases until next heartbeat/expiry)
            var openCancelling = await db.Jobs
                .AsSplitQuery()
                .Include(j => j.Tasks)
                .ThenInclude(t => t.Attempts)
                .Include(j => j.ValidationAttempts)
                .Where(j => j.Status == RenderJobStatus.Cancelling)
                .ToListAsync(cancellationToken);

            foreach (var job in openCancelling)
            {
                var stillHasValidRemoteAttempt = false;

                foreach (var valAttempt in job.ValidationAttempts.Where(v => v.Status == RenderAttemptStatus.Running))
                {
                    var isValidRemote = valAttempt.NodeId.HasValue
                        && valAttempt.LeaseExpiresAtUtc.HasValue
                        && valAttempt.LeaseExpiresAtUtc.Value > now;
                    if (isValidRemote)
                    {
                        stillHasValidRemoteAttempt = true;
                        continue;
                    }

                    valAttempt.Status = RenderAttemptStatus.Cancelled;
                    valAttempt.EndedAtUtc = now;
                    valAttempt.ErrorMessage = "Abbruch bei Server-Neustart abgeschlossen.";
                    if (job.ActiveValidationAttemptId == valAttempt.Id)
                    {
                        job.ActiveValidationAttemptId = null;
                    }

                    if (!valAttempt.NodeId.HasValue)
                    {
                        await _storage.CleanupValidationAttemptDirectoryAsync(job.StorageDirectory, valAttempt.Id, cancellationToken);
                    }
                }

                foreach (var task in job.Tasks.Where(t => t.Status is RenderTaskStatus.Queued or RenderTaskStatus.Running))
                {
                    var taskHasValidRemote = false;
                    foreach (var attempt in task.Attempts.Where(a => a.Status == RenderAttemptStatus.Running))
                    {
                        var isValidRemote = attempt.NodeId.HasValue
                            && attempt.LeaseExpiresAtUtc.HasValue
                            && attempt.LeaseExpiresAtUtc.Value > now;
                        if (isValidRemote)
                        {
                            taskHasValidRemote = true;
                            stillHasValidRemoteAttempt = true;
                            continue;
                        }

                        attempt.Status = RenderAttemptStatus.Cancelled;
                        attempt.EndedAtUtc = now;
                        attempt.ErrorMessage = "Abbruch bei Server-Neustart abgeschlossen.";
                    }

                    if (!taskHasValidRemote)
                    {
                        task.Status = RenderTaskStatus.Cancelled;
                        task.ActiveAttemptId = null;
                        task.CompletedAtUtc = now;
                    }
                }

                if (!stillHasValidRemoteAttempt)
                {
                    job.CompletedAtUtc ??= now;
                    job.ValidationQueuedAtUtc = null;
                    var ev = job.RecordStatusChange(RenderJobStatus.Cancelled, "Offener Abbruch bei Neustart abgeschlossen.", now);
                    db.Events.Add(ev);
                }
            }

            // Step 2b: Verify ALL migrated/legacy Unverified artifacts across EVERY job status
            // (including Completed, Failed, and Cancelled jobs) before allowing them to be downloaded or reused.
            var jobsWithUnverified = await db.Jobs
                .AsSplitQuery()
                .Include(j => j.Tasks)
                .Include(j => j.Artifacts)
                .Where(j => j.Status != RenderJobStatus.Running
                            && j.Status != RenderJobStatus.Queued
                            && j.Artifacts.Any(a => a.IntegrityStatus == ArtifactIntegrityStatus.Unverified))
                .ToListAsync(cancellationToken);

            foreach (var job in jobsWithUnverified)
            {
                var badFrames = new HashSet<int>();
                var toRemove = new List<JobArtifact>();

                foreach (var artifact in job.Artifacts.Where(a => a.IntegrityStatus == ArtifactIntegrityStatus.Unverified).ToList())
                {
                    var validOnDisk = await _storage.VerifyPublishedArtifactOnDiskAsync(
                        job.StorageDirectory,
                        artifact.RelativePath,
                        artifact.Sha256,
                        job.OutputFormat,
                        cancellationToken);

                    if (validOnDisk)
                    {
                        artifact.IntegrityStatus = ArtifactIntegrityStatus.Valid;
                        artifact.IntegrityError = null;
                        continue;
                    }

                    badFrames.Add(artifact.FrameNumber);
                    var isolated = await _storage.QuarantinePublishedArtifactAsync(
                        job.StorageDirectory,
                        artifact.RelativePath,
                        artifact.PreviewRelativePath,
                        "migration_unverified_sha256_mismatch",
                        cancellationToken);

                    if (isolated)
                    {
                        if (job.Status == RenderJobStatus.Cancelled)
                        {
                            artifact.IntegrityStatus = ArtifactIntegrityStatus.Quarantined;
                            artifact.IntegrityError = "Bestandsartefakt wich nach Migration von SHA-256 ab und wurde in Quarantäne verschoben.";
                        }
                        else
                        {
                            toRemove.Add(artifact);
                        }
                    }
                    else
                    {
                        artifact.IntegrityStatus = ArtifactIntegrityStatus.QuarantinePending;
                        artifact.IntegrityError = "Bestandsartefakt wich nach Migration von SHA-256 ab; Datei ist gesperrt (Quarantäne ausstehend).";
                    }
                }

                if (toRemove.Count > 0)
                {
                    db.Artifacts.RemoveRange(toRemove);
                    foreach (var removed in toRemove)
                    {
                        job.Artifacts.Remove(removed);
                    }
                }

                if (badFrames.Count > 0 && job.Status is RenderJobStatus.Completed or RenderJobStatus.Failed)
                {
                    var errMsg = $"Integritätsprüfung nach Upgrade fand beschädigte/fehlende Bestandsartefakte (Frames: {string.Join(", ", badFrames.OrderBy(f => f))}).";
                    foreach (var task in job.Tasks.Where(t => t.GetFrameNumbers().Any(badFrames.Contains)))
                    {
                        if (task.Status != RenderTaskStatus.Cancelled)
                        {
                            task.Status = RenderTaskStatus.Failed;
                            task.CompletedAtUtc ??= now;
                            task.ErrorMessage = errMsg;
                        }
                    }

                    job.ErrorMessage = errMsg;
                    if (job.Status == RenderJobStatus.Completed)
                    {
                        var ev = job.RecordStatusChange(RenderJobStatus.Failed, errMsg, now);
                        db.Events.Add(ev);
                    }
                }
            }

            // Step 3: Reconcile active Running/Queued jobs (including any Unverified artifacts they contain)
            var activeJobs = await db.Jobs
                .AsSplitQuery()
                .Include(j => j.Tasks)
                .ThenInclude(t => t.Attempts)
                .Include(j => j.Artifacts)
                .Where(j => j.Status == RenderJobStatus.Running || j.Status == RenderJobStatus.Queued)
                .ToListAsync(cancellationToken);

            foreach (var job in activeJobs)
            {
                var runningAttempts = job.Tasks
                    .SelectMany(t => t.Attempts)
                    .Where(a => a.Status == RenderAttemptStatus.Running)
                    .ToList();

                var preservedRemoteTaskIds = new HashSet<Guid>();
                var expiredRemoteTaskIds = new HashSet<Guid>();

                foreach (var attempt in runningAttempts)
                {
                    var isRemote = attempt.NodeId.HasValue;
                    var isValidRemoteLease = isRemote
                        && attempt.LeaseExpiresAtUtc.HasValue
                        && attempt.LeaseExpiresAtUtc.Value > now;

                    if (isValidRemoteLease)
                    {
                        // Remote node is still actively rendering within its lease window — preserve!
                        preservedRemoteTaskIds.Add(attempt.TaskId);
                        continue;
                    }

                    attempt.Status = RenderAttemptStatus.Interrupted;
                    attempt.EndedAtUtc = now;
                    attempt.ErrorMessage = isRemote
                        ? "Remote-Lease während Server-Neustart abgelaufen."
                        : "Versuch durch Server-Neustart unterbrochen.";

                    if (isRemote)
                    {
                        expiredRemoteTaskIds.Add(attempt.TaskId);
                    }
                }

                // Reconcile existing published artifacts against disk (path, format, SHA-256).
                // Promote Unverified artifacts to Valid if they pass disk/SHA-256 verification.
                var corruptedArtifacts = new List<JobArtifact>();
                var quarantineBlockedFrames = new HashSet<int>();
                foreach (var artifact in job.Artifacts)
                {
                    var canVerify = artifact.IntegrityStatus is ArtifactIntegrityStatus.Valid or ArtifactIntegrityStatus.Unverified;
                    var valid = canVerify
                                && await _storage.VerifyPublishedArtifactOnDiskAsync(
                                    job.StorageDirectory,
                                    artifact.RelativePath,
                                    artifact.Sha256,
                                    job.OutputFormat,
                                    cancellationToken);

                    if (valid)
                    {
                        if (artifact.IntegrityStatus == ArtifactIntegrityStatus.Unverified)
                        {
                            artifact.IntegrityStatus = ArtifactIntegrityStatus.Valid;
                            artifact.IntegrityError = null;
                        }

                        continue;
                    }

                    _logger.LogWarning(
                        "Recovery: Artefakt {ArtifactId} (Frame {Frame}) für Job {JobId} fehlt oder weicht von SHA-256 ab – verschiebe in Quarantäne.",
                        artifact.Id, artifact.FrameNumber, job.Id);

                    var isolated = await _storage.QuarantinePublishedArtifactAsync(
                        job.StorageDirectory,
                        artifact.RelativePath,
                        artifact.PreviewRelativePath,
                        "sha256_or_integrity_mismatch",
                        cancellationToken);

                    if (isolated)
                    {
                        corruptedArtifacts.Add(artifact);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Recovery: Quarantäne für Frame {Frame} (Job {JobId}) fehlgeschlagen – markiere persistent als QuarantinePending.",
                            artifact.FrameNumber, job.Id);
                        artifact.IntegrityStatus = ArtifactIntegrityStatus.QuarantinePending;
                        artifact.IntegrityError = "SHA-256- oder Integritätsabweichung; Datei ist gesperrt und konnte nicht in Quarantäne verschoben werden.";
                        quarantineBlockedFrames.Add(artifact.FrameNumber);
                    }
                }

                if (corruptedArtifacts.Count > 0)
                {
                    db.Artifacts.RemoveRange(corruptedArtifacts);
                    foreach (var removed in corruptedArtifacts)
                    {
                        job.Artifacts.Remove(removed);
                    }
                }

                var validFrames = job.Artifacts
                    .Where(a => a.IntegrityStatus == ArtifactIntegrityStatus.Valid && !quarantineBlockedFrames.Contains(a.FrameNumber))
                    .Select(a => a.FrameNumber)
                    .ToHashSet();

                // Step 3: Re-evaluate ALL non-cancelled tasks (except remote tasks with active valid leases)
                foreach (var task in job.Tasks.Where(t => t.Status is RenderTaskStatus.Running or RenderTaskStatus.Completed or RenderTaskStatus.Queued))
                {
                    if (preservedRemoteTaskIds.Contains(task.Id))
                    {
                        // Leave remote task untouched while its valid lease continues across controller restart
                        continue;
                    }

                    var wasRunning = task.Status == RenderTaskStatus.Running;
                    var wasExpiredRemote = expiredRemoteTaskIds.Contains(task.Id);
                    var prevAttemptId = task.ActiveAttemptId;
                    task.ActiveAttemptId = null;

                    if (prevAttemptId.HasValue)
                    {
                        await _storage.CleanupAttemptWorkDirectoryAsync(job.StorageDirectory, task.Id, prevAttemptId.Value, cancellationToken);
                    }

                    var taskFrames = task.GetFrameNumbers();
                    var blockedFrames = taskFrames.Where(f => quarantineBlockedFrames.Contains(f)).ToList();
                    if (blockedFrames.Count > 0)
                    {
                        task.Status = RenderTaskStatus.Failed;
                        task.CompletedAtUtc = now;
                        task.ErrorMessage = $"Beschädigtes oder manipuliertes Artefakt (Frame {string.Join(", ", blockedFrames)}) konnte nicht in Quarantäne verschoben werden (Datei gesperrt).";
                        job.ErrorMessage = task.ErrorMessage;
                        continue;
                    }

                    var presentCount = taskFrames.Count(f => validFrames.Contains(f));
                    var allPresent = taskFrames.Count > 0 && presentCount == taskFrames.Count;

                    if (allPresent)
                    {
                        task.Status = RenderTaskStatus.Completed;
                        task.ProgressPercent = 100.0;
                        task.CompletedAtUtc ??= now;
                        task.ErrorMessage = null;
                    }
                    else if (task.Status == RenderTaskStatus.Completed)
                    {
                        // A previously Completed task lost one or more artifacts on disk — re-queue so missing frames are re-rendered
                        task.Status = RenderTaskStatus.Queued;
                        task.CompletedAtUtc = null;
                        task.ProgressPercent = taskFrames.Count > 0
                            ? Math.Round((double)presentCount / taskFrames.Count * 100.0, 1)
                            : 0.0;
                        task.ErrorMessage = "Fehlende oder beschädigte Frames beim Wiederanlauf erkannt – erneut eingereiht.";
                    }
                    else if (wasRunning && wasExpiredRemote)
                    {
                        // Apply identical check-before-increment lease recovery budget as LeaseExpirationWorker
                        if (task.LeaseRecoveryCount < _multiNodeOptions.MaxLeaseRecoveriesPerTask)
                        {
                            task.LeaseRecoveryCount++;
                            task.Status = RenderTaskStatus.Queued;
                            task.ProgressPercent = taskFrames.Count > 0
                                ? Math.Round((double)presentCount / taskFrames.Count * 100.0, 1)
                                : 0.0;
                            task.ErrorMessage = $"Remote-Lease bei Neustart abgelaufen – Wiederherstellung {task.LeaseRecoveryCount}/{_multiNodeOptions.MaxLeaseRecoveriesPerTask} eingereiht.";
                        }
                        else
                        {
                            task.Status = RenderTaskStatus.Failed;
                            task.CompletedAtUtc = now;
                            task.ErrorMessage = "Maximale Anzahl an Lease-Wiederherstellungen überschritten.";
                            job.ErrorMessage = task.ErrorMessage;
                        }
                    }
                    else if (wasRunning)
                    {
                        if (task.RetryCount < _blenderOptions.MaxRetries)
                        {
                            task.RetryCount++;
                            task.Status = RenderTaskStatus.Queued;
                            task.ProgressPercent = taskFrames.Count > 0
                                ? Math.Round((double)presentCount / taskFrames.Count * 100.0, 1)
                                : 0.0;
                            task.ErrorMessage = "Nach Server-Neustart erneut eingereiht.";
                        }
                        else
                        {
                            task.Status = RenderTaskStatus.Failed;
                            task.CompletedAtUtc = now;
                            task.ErrorMessage = "Durch Server-Neustart unterbrochen (Retry-Budget erschöpft).";
                        }
                    }
                }

                await UpdateJobStatusAfterTaskChangeAsync(db, job, now, "Wiederanlauf nach Server-Neustart.", cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);

            // Step 4: Sweep orphaned upload staging/output directories AND orphaned local work directories
            // (e.g. crashed local validation/, staging/, or attempts/ copies) before HTTP opens
            await RunOrphanUploadSweepInternalAsync(db, includeRecent: true, cancellationToken);

            var activeRenderIds = (await db.Attempts
                .AsNoTracking()
                .Where(a => a.Status == RenderAttemptStatus.Running)
                .Select(a => a.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();

            var activeValidationIds = (await db.ValidationAttempts
                .AsNoTracking()
                .Where(v => v.Status == RenderAttemptStatus.Running)
                .Select(v => v.Id)
                .ToListAsync(cancellationToken))
                .ToHashSet();

            var jobStorageEntries = await db.Jobs
                .AsNoTracking()
                .Where(j => !string.IsNullOrEmpty(j.StorageDirectory))
                .Select(j => new { j.Id, j.StorageDirectory, j.SceneRevision, j.ScenePackageRelativePath, j.ScenePackageSha256 })
                .ToListAsync(cancellationToken);

            var packageIntegrityErrors = new List<(Guid JobId, string Error)>();
            foreach (var entry in jobStorageEntries)
            {
                var integrityError = await _storage.ReconcileSceneRevisionsOnStartupAsync(
                    entry.StorageDirectory,
                    entry.SceneRevision,
                    entry.ScenePackageRelativePath,
                    entry.ScenePackageSha256,
                    cancellationToken);
                if (!string.IsNullOrWhiteSpace(integrityError))
                {
                    packageIntegrityErrors.Add((entry.Id, integrityError));
                }

                await _storage.CleanupOrphanLocalWorkDirectoriesAsync(
                    entry.StorageDirectory,
                    activeRenderIds,
                    activeValidationIds,
                    cancellationToken);
            }

            if (packageIntegrityErrors.Count > 0)
            {
                foreach (var (corruptJobId, error) in packageIntegrityErrors)
                {
                    await db.Jobs
                        .Where(j => j.Id == corruptJobId)
                        .ExecuteUpdateAsync(s => s.SetProperty(j => j.ErrorMessage, error), cancellationToken);
                }
            }

            _logger.LogInformation("Startup-Recovery abgeschlossen.");

            // Re-enqueue unclaimed Validating jobs for local validation outside DB transaction
            if (_validationQueue is not null)
            {
                foreach (var vJobId in jobsToRequeueLocalValidation)
                {
                    await _validationQueue.EnqueueForValidationAsync(vJobId, cancellationToken);
                }
            }
        }
        finally
        {
            _reservationLock.Release();
        }
    }

    public async Task RequeueFailedTasksAsync(
        Guid jobId,
        IReadOnlyCollection<Guid> taskIds,
        IReadOnlyCollection<Guid> artifactIdsToRemove,
        IReadOnlyCollection<Guid> verifiedArtifactIds,
        CancellationToken cancellationToken)
    {
        JobLiveEventDto? liveEvent = null;

        await _reservationLock.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

            var job = await db.Jobs
                .AsSplitQuery()
                .Include(j => j.Tasks)
                .Include(j => j.Artifacts)
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
                ?? throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");

            if (!job.CanRetry)
            {
                throw new DomainConflictException($"Retry ist nur im Status 'Failed', 'Running' oder 'Queued' erlaubt (aktuell: '{job.Status}').");
            }

            var targetIdSet = taskIds.ToHashSet();
            var retriedTasks = job.Tasks
                .Where(t => targetIdSet.Contains(t.Id) && t.Status == RenderTaskStatus.Failed)
                .ToList();

            if (retriedTasks.Count == 0)
            {
                throw new DomainConflictException("Es gibt keine fehlgeschlagenen Tasks zum Wiederholen.");
            }

            var verifiedSet = verifiedArtifactIds.ToHashSet();
            if (verifiedSet.Count > 0)
            {
                foreach (var art in job.Artifacts.Where(a => verifiedSet.Contains(a.Id) && a.IntegrityStatus == ArtifactIntegrityStatus.Unverified))
                {
                    art.IntegrityStatus = ArtifactIntegrityStatus.Valid;
                    art.IntegrityError = null;
                }
            }

            var removeSet = artifactIdsToRemove.ToHashSet();
            if (removeSet.Count > 0)
            {
                var toRemove = job.Artifacts.Where(a => removeSet.Contains(a.Id)).ToList();
                if (toRemove.Count > 0)
                {
                    db.Artifacts.RemoveRange(toRemove);
                }
            }

            var now = DateTime.UtcNow;
            foreach (var task in retriedTasks)
            {
                task.Status = RenderTaskStatus.Queued;
                task.RetryCount = 0; // Reset automatic retry budget while preserving attempt history
                task.LeaseRecoveryCount = 0; // Reset lease-recovery budget on manual retry
                task.ActiveAttemptId = null;
                task.CompletedAtUtc = null;
                task.ErrorMessage = null;
            }

            var hasRunningTasks = job.Tasks.Any(t => t.Status == RenderTaskStatus.Running);
            var targetStatus = hasRunningTasks ? RenderJobStatus.Running : RenderJobStatus.Queued;

            job.ErrorMessage = null;
            job.CompletedAtUtc = null;
            if (targetStatus == RenderJobStatus.Queued && job.Status != RenderJobStatus.Queued)
            {
                job.QueuedAtUtc = now;
            }

            string eventReason;
            if (job.Status != targetStatus)
            {
                eventReason = $"Manuelles Retry für {retriedTasks.Count} fehlgeschlagene(n) Task(s).";
                var ev = job.RecordStatusChange(targetStatus, eventReason, now);
                db.Events.Add(ev);
            }
            else
            {
                eventReason = $"Manuelles Retry für {retriedTasks.Count} fehlgeschlagene(n) Task(s) während aktivem Job.";
                db.Events.Add(new JobEvent
                {
                    Id = Guid.NewGuid(),
                    JobId = job.Id,
                    Status = job.Status,
                    Reason = eventReason,
                    CreatedAtUtc = now
                });
            }

            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);

            liveEvent = new JobLiveEventDto(
                LiveEventTypes.StatusChanged,
                job.Id,
                null,
                null,
                now,
                JobStatus: targetStatus.ToString(),
                Message: eventReason);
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

    private async Task UpdateJobStatusAfterTaskChangeAsync(
        RenderServerDbContext db,
        RenderJob job,
        DateTime utcNow,
        string reason,
        CancellationToken cancellationToken)
    {
        if (!db.Entry(job).Collection(j => j.Tasks).IsLoaded)
        {
            await db.Entry(job).Collection(j => j.Tasks).LoadAsync(cancellationToken);
        }

        var publishedUniqueCount = await db.Artifacts
            .Where(a => a.JobId == job.Id && a.IntegrityStatus == ArtifactIntegrityStatus.Valid)
            .Select(a => a.FrameNumber)
            .Distinct()
            .CountAsync(cancellationToken);

        var nextStatus = job.EvaluateStatusFromTasks(publishedUniqueCount);
        if (nextStatus != job.Status)
        {
            if (nextStatus is RenderJobStatus.Completed or RenderJobStatus.Failed or RenderJobStatus.Cancelled)
            {
                job.CompletedAtUtc = utcNow;
                _progressReporter.ClearJobMetrics(job.Id);
            }

            var ev = job.RecordStatusChange(nextStatus, reason, utcNow);
            db.Events.Add(ev);
        }
    }

    private async Task PublishStatusChangeAsync(
        RenderJob job,
        Guid taskId,
        Guid attemptId,
        DateTime utcNow,
        string message)
    {
        await _progressReporter.PublishAsync(new JobLiveEventDto(
            LiveEventTypes.StatusChanged,
            job.Id,
            taskId,
            attemptId,
            utcNow,
            JobStatus: job.Status.ToString(),
            JobProgressPercent: job.Status == RenderJobStatus.Completed ? 100.0 : null,
            Message: message));
    }
}
