using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Application.Services;
using RenderServer.Contracts.Events;
using RenderServer.Contracts.Jobs;
using RenderServer.Contracts.System;
using RenderServer.Domain.Entities;
using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;
using RenderServer.Domain.Planning;
using RenderServer.Infrastructure.Persistence;

namespace RenderServer.Infrastructure.Services;

public sealed class JobService : IJobService
{
    private readonly IDbContextFactory<RenderServerDbContext> _dbFactory;
    private readonly IJobStorage _storage;
    private readonly IBlenderProfileResolver _profileResolver;
    private readonly IBlenderProfileCatalog _profileCatalog;
    private readonly IRenderExecutor _executor;
    private readonly IRenderTaskQueue _taskQueue;
    private readonly INodeTaskCoordinator _nodeCoordinator;
    private readonly IActiveUploadRegistry _activeUploadRegistry;
    private readonly IJobValidationQueue _validationQueue;
    private readonly IJobLifecycleCoordinator _lifecycleCoordinator;
    private readonly IRenderProgressReporter _progressReporter;
    private readonly BlenderOptions _blenderOptions;
    private readonly StorageOptions _storageOptions;
    private readonly MultiNodeOptions _multiNodeOptions;
    private readonly ILogger<JobService> _logger;

    public JobService(
        IDbContextFactory<RenderServerDbContext> dbFactory,
        IJobStorage storage,
        IBlenderProfileResolver profileResolver,
        IBlenderProfileCatalog profileCatalog,
        IRenderExecutor executor,
        IRenderTaskQueue taskQueue,
        INodeTaskCoordinator nodeCoordinator,
        IActiveUploadRegistry activeUploadRegistry,
        IJobValidationQueue validationQueue,
        IJobLifecycleCoordinator lifecycleCoordinator,
        IRenderProgressReporter progressReporter,
        IOptions<BlenderOptions> blenderOptions,
        IOptions<StorageOptions> storageOptions,
        IOptions<MultiNodeOptions> multiNodeOptions,
        ILogger<JobService> logger)
    {
        _dbFactory = dbFactory;
        _storage = storage;
        _profileResolver = profileResolver;
        _profileCatalog = profileCatalog;
        _executor = executor;
        _taskQueue = taskQueue;
        _nodeCoordinator = nodeCoordinator;
        _activeUploadRegistry = activeUploadRegistry;
        _validationQueue = validationQueue;
        _lifecycleCoordinator = lifecycleCoordinator;
        _progressReporter = progressReporter;
        _blenderOptions = blenderOptions.Value;
        _storageOptions = storageOptions.Value;
        _multiNodeOptions = multiNodeOptions.Value;
        _logger = logger;
    }

    public async Task<JobDetailDto> CreateJobAsync(CreateJobRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new DomainValidationException("Der Job-Name darf nicht leer sein.");
        }

        if (request.Name.Trim().Length > 200)
        {
            throw new DomainValidationException("Der Job-Name darf höchstens 200 Zeichen lang sein.");
        }

        var profileKey = string.IsNullOrWhiteSpace(request.BlenderProfileKey)
            ? _blenderOptions.DefaultProfile
            : request.BlenderProfileKey.Trim();

        BlenderProfileStatusDto? profile;
        if (string.IsNullOrWhiteSpace(profileKey))
        {
            var allProfiles = await _profileCatalog.GetAllProfilesAsync(forceRefresh: false, cancellationToken);
            profile = allProfiles.FirstOrDefault(p => p.IsAvailable);
            if (profile is null)
            {
                throw new DomainValidationException("Kein verfügbares lokales oder Remote-Blender-Profil vorhanden.");
            }
        }
        else
        {
            profile = await _profileCatalog.GetProfileAsync(profileKey, forceRefresh: false, cancellationToken);
            if (profile is null)
            {
                throw new DomainValidationException($"Blender-Profil '{profileKey}' ist nicht konfiguriert oder auf keinem aktiven Node verfügbar.");
            }

            if (!profile.IsAvailable)
            {
                throw new DomainValidationException(
                    $"Blender-Profil '{profileKey}' ist aktuell nicht verfügbar: {profile.ErrorMessage}");
            }
        }

        var computeDevice = EnumParsers.ParseComputeDevice(request.ComputeDevice);
        var outputFormat = EnumParsers.ParseOutputFormat(request.OutputFormat);
        var colorDepth = FramePlanner.ResolveColorDepth(outputFormat, request.ColorDepth);
        var versionPolicy = EnumParsers.ParseVersionMatchPolicy(request.BlenderVersionMatchPolicy);
        var backendPolicy = EnumParsers.ParseBackendConsistencyPolicy(request.BackendConsistencyPolicy);

        // Validate frame range and chunk size up front
        _ = FramePlanner.BuildFrameList(request.FrameStart, request.FrameEnd, request.FrameStep, _blenderOptions.MaxFramesPerJob);
        if (request.ChunkSize < 1)
        {
            throw new DomainValidationException("ChunkSize muss mindestens 1 sein.");
        }

        ValidateOverrides(request.Overrides);

        var now = DateTime.UtcNow;
        var jobId = Guid.NewGuid();
        var job = new RenderJob
        {
            Id = jobId,
            Name = request.Name.Trim(),
            Status = RenderJobStatus.Draft,
            Priority = Math.Clamp(request.Priority, -100, 100),
            BlenderProfileKey = profile.Key,
            ComputeDevice = computeDevice,
            BlenderVersionMatchPolicy = versionPolicy,
            BackendConsistencyPolicy = backendPolicy,
            FrameStart = request.FrameStart,
            FrameEnd = request.FrameEnd,
            FrameStep = request.FrameStep,
            ChunkSize = request.ChunkSize,
            OutputFormat = outputFormat,
            ColorDepth = colorDepth,
            RequestedOverridesJson = request.Overrides is not null ? JsonSerializer.Serialize(request.Overrides) : null,
            StorageDirectory = jobId.ToString("N"),
            CreatedAtUtc = now
        };
        job.RecordStatusChange(RenderJobStatus.Draft, "Auftrag als Entwurf angelegt.", now);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);

        return MapToDetail(job);
    }

    public async Task<UploadSceneResponse> UploadSceneAsync(
        Guid jobId,
        string fileName,
        Stream contentStream,
        long? contentLength,
        string? entryBlend,
        CancellationToken cancellationToken = default)
    {
        StoredUploadResult? stored = null;
        int nextRevision;
        Guid committedJobId;

        using (await _lifecycleCoordinator.AcquireJobSceneLockAsync(jobId, cancellationToken))
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

            // Lock Draft -> Uploading atomically
            var updated = await db.Jobs
                .Where(j => j.Id == jobId && j.Status == RenderJobStatus.Draft)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, RenderJobStatus.Uploading), cancellationToken);

            if (updated == 0)
            {
                var exists = await db.Jobs.Where(j => j.Id == jobId).Select(j => (RenderJobStatus?)j.Status).FirstOrDefaultAsync(cancellationToken);
                if (exists is null)
                {
                    throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");
                }

                throw new DomainConflictException($"Upload im Status '{exists}' nicht erlaubt (nur im Status 'Draft').");
            }

            var job = await db.Jobs.FirstAsync(j => j.Id == jobId, cancellationToken);
            nextRevision = job.SceneRevision + 1;
            var dbCommitted = false;
            try
            {
                stored = await _storage.SaveSceneUploadAsync(
                    jobId,
                    job.StorageDirectory,
                    fileName,
                    contentStream,
                    contentLength,
                    entryBlend,
                    cancellationToken,
                    sceneRevision: nextRevision,
                    retainExtractedTree: false);

                job.ScenePackageType = stored.PackageType;
                job.SceneRevision = nextRevision;
                job.ScenePackageRelativePath = stored.PackageRelativePath;
                job.ScenePackageSha256 = stored.PackageSha256;
                job.ScenePackageSizeBytes = stored.PackageSizeBytes;
                job.UploadedBytes = stored.UploadedBytes;
                job.StorageDirectory = stored.StorageDirectory;
                job.SceneCandidatesJson = JsonSerializer.Serialize(stored.SceneCandidates);
                job.SceneEntryRelativePath = stored.SelectedEntryBlend;
                job.ErrorMessage = null;
                job.MissingAssetsJson = null;

                var ev = job.RecordStatusChange(RenderJobStatus.Draft, $"Szene hochgeladen ({stored.PackageType}, {stored.UploadedBytes} Bytes).", DateTime.UtcNow);
                db.Events.Add(ev);
                await db.SaveChangesAsync(cancellationToken);
                dbCommitted = true;
                committedJobId = job.Id;
            }
            catch
            {
                if (!dbCommitted)
                {
                    // Clean up ONLY the new, uncommitted revision so the previously committed scene stays 100% intact!
                    if (stored is not null)
                    {
                        try
                        {
                            await _storage.DeleteSceneRevisionAsync(stored.StorageDirectory, nextRevision, CancellationToken.None);
                        }
                        catch (Exception cleanupEx)
                        {
                            _logger.LogWarning(cleanupEx,
                                "Unbestätigte Szenenrevision {Rev} für Job {JobId} konnte nach Upload-Fehler nicht bereinigt werden.",
                                nextRevision, jobId);
                        }
                    }

                    // Keep previous uploaded version intact and return to Draft (using a fresh DbContext in case the tracked context failed)
                    try
                    {
                        await using var rollbackDb = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
                        await rollbackDb.Jobs
                            .Where(j => j.Id == jobId && j.Status == RenderJobStatus.Uploading)
                            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, RenderJobStatus.Draft), CancellationToken.None);
                    }
                    catch (Exception resetEx)
                    {
                        _logger.LogWarning(resetEx, "Job {JobId} konnte nach Upload-Fehler nicht auf Draft zurückgesetzt werden.", jobId);
                    }
                }

                throw;
            }
        }

        // Only AFTER the DB commit succeeded (and outside the per-job scene lock so slow cleanup never blocks
        // subsequent uploads), purge strictly older scene revisions (< nextRevision) and legacy scene/ tree!
        try
        {
            await _storage.CommitSceneRevisionAsync(
                stored.StorageDirectory,
                nextRevision,
                removeLegacySceneTree: true,
                CancellationToken.None);
        }
        catch (Exception cleanupEx)
        {
            _logger.LogWarning(cleanupEx,
                "Ältere Szenenrevisionen für Job {JobId} konnten nach erfolgreichem Commit von Revision {Rev} nicht vollständig bereinigt werden.",
                jobId, nextRevision);
        }

        return new UploadSceneResponse(
            committedJobId,
            stored.PackageType.ToString(),
            stored.UploadedBytes,
            stored.SelectedEntryBlend,
            stored.SceneCandidates);
    }

    public async Task<JobDetailDto> EnqueueJobAsync(
        Guid jobId,
        EnqueueJobRequest? request,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.Jobs
            .Include(j => j.Tasks)
            .Include(j => j.Events)
            .Include(j => j.Artifacts)
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
            ?? throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");

        if (job.Status != RenderJobStatus.Draft)
        {
            throw new DomainConflictException($"Job im Status '{job.Status}' kann nicht eingereiht werden.");
        }

        if (job.ScenePackageType == ScenePackageType.None)
        {
            throw new DomainValidationException("Vor dem Einreihen muss eine .blend- oder .zip-Szene hochgeladen werden.");
        }

        var candidates = job.GetSceneCandidates();
        if (!string.IsNullOrWhiteSpace(request?.EntryBlend))
        {
            var match = candidates.FirstOrDefault(c => string.Equals(c, request.EntryBlend.Trim().Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                throw new DomainValidationException($"Die gewählte Hauptszene '{request.EntryBlend}' ist kein gültiger Kandidat.");
            }

            job.SceneEntryRelativePath = match;
        }
        else if (string.IsNullOrWhiteSpace(job.SceneEntryRelativePath))
        {
            if (candidates.Count == 1)
            {
                job.SceneEntryRelativePath = candidates[0];
            }
            else
            {
                throw new DomainValidationException(
                    "Das Archiv enthält mehrere .blend-Dateien. Bitte eine Hauptszene (entryBlend) auswählen.",
                    candidates);
            }
        }

        // Atomic Draft -> Validating transition
        var now = DateTime.UtcNow;
        var updated = await db.Jobs
            .Where(j => j.Id == jobId && j.Status == RenderJobStatus.Draft)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(j => j.Status, RenderJobStatus.Validating)
                    .SetProperty(j => j.SceneEntryRelativePath, job.SceneEntryRelativePath)
                    .SetProperty(j => j.ActiveValidationAttemptId, (Guid?)null)
                    .SetProperty(j => j.ValidationQueuedAtUtc, now)
                    .SetProperty(j => j.ValidationLeaseRecoveryCount, 0)
                    .SetProperty(j => j.ErrorMessage, (string?)null)
                    .SetProperty(j => j.MissingAssetsJson, (string?)null),
                cancellationToken);

        if (updated == 0)
        {
            throw new DomainConflictException("Konkurrierende Statusänderung beim Einreihen erkannt.");
        }

        var ev = new JobEvent
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            Status = RenderJobStatus.Validating,
            CreatedAtUtc = now,
            Reason = "Szenen-Prüflauf gestartet."
        };
        db.Events.Add(ev);
        await db.SaveChangesAsync(cancellationToken);

        job.Status = RenderJobStatus.Validating;
        job.ValidationQueuedAtUtc = now;
        job.ValidationLeaseRecoveryCount = 0;
        job.Events.Add(ev);

        await _progressReporter.PublishAsync(new JobLiveEventDto(
            LiveEventTypes.StatusChanged,
            job.Id,
            null,
            null,
            now,
            JobStatus: RenderJobStatus.Validating.ToString(),
            Message: "Szenen-Prüflauf im Hintergrund gestartet."), cancellationToken);

        if (_multiNodeOptions.EnableLocalRenderWorker &&
            await _profileCatalog.CanLocalControllerValidateJobAsync(job.BlenderProfileKey, job.ComputeDevice, cancellationToken))
        {
            await _validationQueue.EnqueueForValidationAsync(job.Id, cancellationToken);
        }

        return MapToDetail(job);
    }

    public async Task ProcessValidationAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        if (!_multiNodeOptions.EnableLocalRenderWorker)
        {
            return;
        }

        // Read initial snapshot using a short-lived read-only DbContext so no stale tracked entity
        // can ever mask concurrent Cancelling/Cancelled updates during Blender execution.
        RenderJob? jobSnapshot;
        await using (var readDb = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            jobSnapshot = await readDb.Jobs
                .AsNoTracking()
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        }

        if (jobSnapshot is null || jobSnapshot.Status != RenderJobStatus.Validating)
        {
            return;
        }

        // If local controller does not satisfy BOTH Blender profile AND required ComputeDevice backend,
        // leave job in Validating for an eligible remote node!
        if (!await _profileCatalog.CanLocalControllerValidateJobAsync(jobSnapshot.BlenderProfileKey, jobSnapshot.ComputeDevice, cancellationToken))
        {
            return;
        }

        // Atomically claim local validation (re-verifies capability + immutable package integrity)
        if (!await _nodeCoordinator.TryClaimLocalValidationAsync(jobId, cancellationToken))
        {
            return;
        }

        RenderJob? claimedJobSnapshot;
        await using (var claimReadDb = await _dbFactory.CreateDbContextAsync(cancellationToken))
        {
            claimedJobSnapshot = await claimReadDb.Jobs
                .AsNoTracking()
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
        }

        var localValidationAttemptId = claimedJobSnapshot?.ActiveValidationAttemptId;
        if (!localValidationAttemptId.HasValue || claimedJobSnapshot is null)
        {
            return;
        }

        using var userCancelCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(userCancelCts.Token, cancellationToken);
        _taskQueue.RegisterRunningAttemptCancellation(jobId, localValidationAttemptId.Value, userCancelCts);

        var workDir = _storage.GetValidationAttemptDirectory(claimedJobSnapshot.StorageDirectory, localValidationAttemptId.Value);
        try
        {
            _storage.EnsureEnoughFreeSpaceForOperation(0, "Job-Validierung");

            var profile = await _profileResolver.GetProfileAsync(claimedJobSnapshot.BlenderProfileKey, forceRefresh: true, linkedCts.Token);
            if (profile is null || !profile.IsAvailable)
            {
                await FinalizeLocalValidationFailureOrCancelAsync(
                    jobId,
                    localValidationAttemptId.Value,
                    $"Blender-Profil '{claimedJobSnapshot.BlenderProfileKey}' nicht verfügbar: {profile?.ErrorMessage}",
                    [],
                    userCancelCts.IsCancellationRequested,
                    CancellationToken.None);
                return;
            }

            if (string.IsNullOrWhiteSpace(claimedJobSnapshot.SceneEntryRelativePath))
            {
                await FinalizeLocalValidationFailureOrCancelAsync(
                    jobId, localValidationAttemptId.Value, "Keine Hauptszene ausgewählt.", [], userCancelCts.IsCancellationRequested, CancellationToken.None);
                return;
            }

            // Always materialize local validation scene strictly from the verified immutable distribution package!
            var sceneAbsPath = await _storage.MaterializeVerifiedSceneForLocalExecutionAsync(
                claimedJobSnapshot.StorageDirectory,
                claimedJobSnapshot.ScenePackageType,
                claimedJobSnapshot.ScenePackageRelativePath ?? string.Empty,
                claimedJobSnapshot.ScenePackageSha256 ?? string.Empty,
                claimedJobSnapshot.SceneEntryRelativePath,
                workDir,
                linkedCts.Token);

            RenderOverridesDto? overrides = null;
            if (!string.IsNullOrWhiteSpace(jobSnapshot.RequestedOverridesJson))
            {
                overrides = JsonSerializer.Deserialize<RenderOverridesDto>(jobSnapshot.RequestedOverridesJson);
            }

            var validation = await _executor.ValidateSceneAsync(
                new BlenderValidationRequest(
                    jobSnapshot.Id,
                    profile.ExecutablePath,
                    sceneAbsPath,
                    workDir,
                    jobSnapshot.ComputeDevice,
                    jobSnapshot.OutputFormat,
                    jobSnapshot.ColorDepth,
                    overrides),
                linkedCts.Token);

            if (!validation.IsValid)
            {
                await FinalizeLocalValidationFailureOrCancelAsync(
                    jobId,
                    localValidationAttemptId.Value,
                    validation.ErrorMessage ?? "Szenen-Prüflauf fehlgeschlagen.",
                    validation.MissingAssets,
                    userCancelCts.IsCancellationRequested,
                    CancellationToken.None);
                return;
            }

            var frames = FramePlanner.BuildFrameList(jobSnapshot.FrameStart, jobSnapshot.FrameEnd, jobSnapshot.FrameStep, _blenderOptions.MaxFramesPerJob);
            var chunks = FramePlanner.SplitIntoChunks(frames, jobSnapshot.ChunkSize);

            // Commit using a BRAND-NEW DbContext so persisted Cancelling/Cancelled is ALWAYS observed!
            var now = DateTime.UtcNow;
            JobLiveEventDto? liveEvent = null;

            await using (var commitDb = await _dbFactory.CreateDbContextAsync(CancellationToken.None))
            await using (var tx = await commitDb.Database.BeginTransactionAsync(CancellationToken.None))
            {
                var freshJob = await commitDb.Jobs
                    .Include(j => j.Tasks)
                    .FirstOrDefaultAsync(j => j.Id == jobId, CancellationToken.None);

                var freshValAttempt = await commitDb.ValidationAttempts
                    .FirstOrDefaultAsync(v => v.Id == localValidationAttemptId.Value, CancellationToken.None);

                if (freshJob is null)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    return;
                }

                // Persisted user cancellation ALWAYS takes precedence over a completed validation!
                if (freshJob.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled || userCancelCts.IsCancellationRequested)
                {
                    if (freshValAttempt is not null)
                    {
                        freshValAttempt.Status = RenderAttemptStatus.Cancelled;
                        freshValAttempt.EndedAtUtc = now;
                        freshValAttempt.ErrorMessage = "Validierung auf Benutzerwunsch abgebrochen.";
                    }

                    if (freshJob.ActiveValidationAttemptId == localValidationAttemptId.Value)
                    {
                        freshJob.ActiveValidationAttemptId = null;
                    }

                    freshJob.ValidationQueuedAtUtc = null;
                    freshJob.CompletedAtUtc ??= now;

                    if (freshJob.Status != RenderJobStatus.Cancelled)
                    {
                        var cancelEv = freshJob.RecordStatusChange(RenderJobStatus.Cancelled, "Validierung auf Benutzerwunsch abgebrochen.", now);
                        commitDb.Events.Add(cancelEv);
                    }

                    await commitDb.SaveChangesAsync(CancellationToken.None);
                    await tx.CommitAsync(CancellationToken.None);

                    liveEvent = new JobLiveEventDto(
                        LiveEventTypes.StatusChanged, freshJob.Id, null, null, now,
                        JobStatus: RenderJobStatus.Cancelled.ToString(),
                        Message: "Validierung auf Benutzerwunsch abgebrochen.");
                }
                else if (freshJob.Status != RenderJobStatus.Validating ||
                         freshJob.ActiveValidationAttemptId != localValidationAttemptId.Value ||
                         freshJob.Tasks.Count > 0)
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    return;
                }
                else
                {
                    if (freshValAttempt is not null)
                    {
                        freshValAttempt.Status = RenderAttemptStatus.Completed;
                        freshValAttempt.EndedAtUtc = now;
                        freshValAttempt.DetectedBlenderVersion = validation.DetectedVersion ?? profile.DetectedVersion;
                        freshValAttempt.ResolvedBackend = validation.ResolvedBackend ?? "CPU";
                        freshValAttempt.FallbackReason = validation.FallbackReason;
                        freshValAttempt.SceneWidth = validation.SceneWidth;
                        freshValAttempt.SceneHeight = validation.SceneHeight;
                        freshValAttempt.EffectiveSettingsJson = validation.EffectiveSettingsJson;
                    }

                    freshJob.ActiveValidationAttemptId = null;
                    freshJob.ValidationQueuedAtUtc = null;
                    freshJob.BlenderVersion = validation.DetectedVersion ?? profile.DetectedVersion;
                    freshJob.ResolvedBackend = validation.ResolvedBackend ?? "CPU";
                    freshJob.DeviceFallbackReason = validation.FallbackReason;
                    freshJob.EffectiveSettingsJson = validation.EffectiveSettingsJson;
                    freshJob.ExpectedWidth = validation.SceneWidth;
                    freshJob.ExpectedHeight = validation.SceneHeight;
                    freshJob.QueuedAtUtc = now;
                    freshJob.ErrorMessage = null;
                    freshJob.MissingAssetsJson = null;

                    for (var i = 0; i < chunks.Count; i++)
                    {
                        commitDb.Tasks.Add(new RenderTask
                        {
                            Id = Guid.NewGuid(),
                            JobId = freshJob.Id,
                            SequenceNumber = i + 1,
                            FrameNumbersJson = JsonSerializer.Serialize(chunks[i]),
                            Status = RenderTaskStatus.Queued
                        });
                    }

                    var ev = freshJob.RecordStatusChange(
                        RenderJobStatus.Queued,
                        $"Prüflauf erfolgreich ({freshJob.BlenderVersion}, Backend: {freshJob.ResolvedBackend}, {chunks.Count} Tasks).",
                        now);
                    commitDb.Events.Add(ev);

                    await commitDb.SaveChangesAsync(CancellationToken.None);
                    await tx.CommitAsync(CancellationToken.None);

                    liveEvent = new JobLiveEventDto(
                        LiveEventTypes.StatusChanged, freshJob.Id, null, null, now,
                        JobStatus: RenderJobStatus.Queued.ToString(),
                        Message: ev.Reason);
                }
            }

            if (liveEvent is not null)
            {
                await _progressReporter.PublishAsync(liveEvent, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (userCancelCts.IsCancellationRequested)
        {
            await FinalizeLocalValidationFailureOrCancelAsync(
                jobId, localValidationAttemptId.Value, "Validierung auf Benutzerwunsch abgebrochen.", [], wasCancelled: true, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Validierung für Job {JobId} fehlgeschlagen.", jobId);
            await FinalizeLocalValidationFailureOrCancelAsync(
                jobId, localValidationAttemptId.Value, ex.Message, [], userCancelCts.IsCancellationRequested, CancellationToken.None);
        }
        finally
        {
            _taskQueue.UnregisterRunningAttemptCancellation(jobId, localValidationAttemptId.Value);
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }
            }
            catch { }
        }
    }

    private async Task FinalizeLocalValidationFailureOrCancelAsync(
        Guid jobId,
        Guid validationAttemptId,
        string errorMessage,
        IReadOnlyList<string> missingAssets,
        bool wasCancelled,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        JobLiveEventDto? liveEvent = null;

        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken))
        await using (var tx = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var freshJob = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
            var freshValAttempt = await db.ValidationAttempts.FirstOrDefaultAsync(v => v.Id == validationAttemptId, cancellationToken);
            if (freshJob is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return;
            }

            if (freshJob.Status is RenderJobStatus.Cancelling or RenderJobStatus.Cancelled || wasCancelled)
            {
                if (freshValAttempt is not null)
                {
                    freshValAttempt.Status = RenderAttemptStatus.Cancelled;
                    freshValAttempt.EndedAtUtc = now;
                    freshValAttempt.ErrorMessage = "Validierung auf Benutzerwunsch abgebrochen.";
                }

                if (freshJob.ActiveValidationAttemptId == validationAttemptId)
                {
                    freshJob.ActiveValidationAttemptId = null;
                }

                freshJob.ValidationQueuedAtUtc = null;
                freshJob.CompletedAtUtc ??= now;

                if (freshJob.Status != RenderJobStatus.Cancelled)
                {
                    var ev = freshJob.RecordStatusChange(RenderJobStatus.Cancelled, "Validierung auf Benutzerwunsch abgebrochen.", now);
                    db.Events.Add(ev);
                }

                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);

                liveEvent = new JobLiveEventDto(
                    LiveEventTypes.StatusChanged, freshJob.Id, null, null, now,
                    JobStatus: RenderJobStatus.Cancelled.ToString(),
                    Message: "Validierung auf Benutzerwunsch abgebrochen.");
            }
            else if (freshJob.Status == RenderJobStatus.Validating && freshJob.ActiveValidationAttemptId == validationAttemptId)
            {
                if (freshValAttempt is not null)
                {
                    freshValAttempt.Status = RenderAttemptStatus.Failed;
                    freshValAttempt.EndedAtUtc = now;
                    freshValAttempt.ErrorMessage = errorMessage;
                }

                freshJob.ActiveValidationAttemptId = null;
                freshJob.ValidationQueuedAtUtc = null;
                freshJob.ErrorMessage = errorMessage;
                freshJob.MissingAssetsJson = missingAssets.Count > 0 ? JsonSerializer.Serialize(missingAssets) : null;
                var ev = freshJob.RecordStatusChange(RenderJobStatus.Draft, $"Prüflauf fehlgeschlagen: {errorMessage}", now);
                db.Events.Add(ev);

                await db.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);

                liveEvent = new JobLiveEventDto(
                    LiveEventTypes.StatusChanged, freshJob.Id, null, null, now,
                    JobStatus: RenderJobStatus.Draft.ToString(),
                    Message: $"Prüflauf fehlgeschlagen: {errorMessage}");
            }
            else
            {
                await tx.RollbackAsync(cancellationToken);
            }
        }

        if (liveEvent is not null)
        {
            await _progressReporter.PublishAsync(liveEvent, CancellationToken.None);
        }
    }

    public async Task<PagedResult<JobSummaryDto>> GetJobsAsync(
        string? status = null,
        string? search = null,
        int page = 1,
        int pageSize = 25,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var query = db.Jobs.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(status) &&
            Enum.TryParse<RenderJobStatus>(status.Trim(), ignoreCase: true, out var parsedStatus))
        {
            query = query.Where(j => j.Status == parsedStatus);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(j => EF.Functions.Like(j.Name, $"%{term}%"));
        }

        var total = await query.CountAsync(cancellationToken);
        var jobs = await query
            .Include(j => j.Artifacts)
            .OrderByDescending(j => j.Status == RenderJobStatus.Running || j.Status == RenderJobStatus.Cancelling)
            .ThenByDescending(j => j.Status == RenderJobStatus.Queued || j.Status == RenderJobStatus.Validating)
            .ThenByDescending(j => j.Status == RenderJobStatus.Queued || j.Status == RenderJobStatus.Validating ? j.Priority : int.MinValue)
            .ThenBy(j => j.Status == RenderJobStatus.Queued || j.Status == RenderJobStatus.Validating ? (j.QueuedAtUtc ?? j.CreatedAtUtc) : DateTime.MaxValue)
            .ThenByDescending(j => j.CreatedAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var activeJobIds = jobs
            .Where(j => j.Status is RenderJobStatus.Running or RenderJobStatus.Cancelling)
            .Select(j => j.Id)
            .ToList();

        if (activeJobIds.Count > 0)
        {
            var activeTasks = await db.Tasks
                .AsNoTracking()
                .Include(t => t.Attempts)
                .Where(t => activeJobIds.Contains(t.JobId) && t.Status == RenderTaskStatus.Running)
                .ToListAsync(cancellationToken);

            var tasksByJob = activeTasks.GroupBy(t => t.JobId).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var job in jobs)
            {
                if (tasksByJob.TryGetValue(job.Id, out var list))
                {
                    job.Tasks = list;
                }
            }
        }

        var items = jobs.Select(MapToSummary).ToList();
        return new PagedResult<JobSummaryDto>(items, total, page, pageSize);
    }

    public async Task<JobDetailDto> GetJobDetailAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.Jobs
            .AsNoTracking()
            .AsSplitQuery()
            .Include(j => j.Tasks.OrderBy(t => t.SequenceNumber))
            .ThenInclude(t => t.Attempts.OrderByDescending(a => a.StartedAtUtc))
            .Include(j => j.Events.OrderBy(e => e.CreatedAtUtc))
            .Include(j => j.Artifacts.OrderBy(a => a.FrameNumber))
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
            ?? throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");

        return MapToDetail(job);
    }

    public async Task<JobDetailDto> CancelJobAsync(Guid jobId, string? reason = null, CancellationToken cancellationToken = default)
    {
        await _taskQueue.RequestJobCancellationAsync(jobId, reason, cancellationToken);
        return await GetJobDetailAsync(jobId, cancellationToken);
    }

    public async Task<JobDetailDto> UpdateJobPriorityAsync(Guid jobId, int priority, CancellationToken cancellationToken = default)
    {
        if (priority is < -100 or > 100)
        {
            throw new DomainValidationException("Priorität muss zwischen -100 und +100 liegen.");
        }

        JobLiveEventDto? liveEvent = null;

        using (await _lifecycleCoordinator.AcquireExclusiveLockAsync(cancellationToken))
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
                ?? throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");

            if (job.Status is RenderJobStatus.Completed or RenderJobStatus.Cancelled or RenderJobStatus.Cancelling)
            {
                throw new DomainConflictException($"Priorität kann im Status '{job.Status}' nicht mehr geändert werden.");
            }

            var oldPriority = job.Priority;
            if (oldPriority != priority)
            {
                var now = DateTime.UtcNow;
                job.Priority = priority;
                var reason = $"Priorität geändert: {oldPriority} -> {priority}.";
                db.Events.Add(new JobEvent
                {
                    Id = Guid.NewGuid(),
                    JobId = job.Id,
                    Status = job.Status,
                    CreatedAtUtc = now,
                    Reason = reason
                });
                await db.SaveChangesAsync(cancellationToken);

                liveEvent = new JobLiveEventDto(
                    LiveEventTypes.StatusChanged,
                    job.Id,
                    null,
                    null,
                    now,
                    JobStatus: job.Status.ToString(),
                    Message: reason);
            }
        }

        if (liveEvent is not null)
        {
            await _progressReporter.PublishAsync(liveEvent, CancellationToken.None);
        }

        return await GetJobDetailAsync(jobId, cancellationToken);
    }

    public async Task<JobDetailDto> RetryJobAsync(Guid jobId, RetryJobRequest? request = null, CancellationToken cancellationToken = default)
    {
        using (await _lifecycleCoordinator.AcquireExclusiveLockAsync(cancellationToken))
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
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

            var failedTasks = job.Tasks.Where(t => t.Status == RenderTaskStatus.Failed).ToList();
            if (request?.TaskIds is { Count: > 0 })
            {
                var requestedIds = request.TaskIds.ToHashSet();
                failedTasks = failedTasks.Where(t => requestedIds.Contains(t.Id)).ToList();
                if (failedTasks.Count == 0)
                {
                    throw new DomainValidationException("Keine der angegebenen Task-IDs befindet sich im Status 'Failed'.");
                }
            }

            if (failedTasks.Count == 0)
            {
                throw new DomainConflictException("Es gibt keine fehlgeschlagenen Tasks zum Wiederholen.");
            }

            // Re-attempt quarantine for any non-valid (e.g. QuarantinePending) or tampered artifacts
            // belonging to the retried tasks BEFORE re-queuing.
            var retriedFrames = failedTasks.SelectMany(t => t.GetFrameNumbers()).ToHashSet();
            var taskArtifacts = job.Artifacts.Where(a => retriedFrames.Contains(a.FrameNumber)).ToList();
            var blockedFrames = new List<int>();
            var artifactIdsToRemove = new List<Guid>();
            var verifiedArtifactIds = new List<Guid>();

            foreach (var artifact in taskArtifacts)
            {
                var canCheck = artifact.IntegrityStatus is ArtifactIntegrityStatus.Valid or ArtifactIntegrityStatus.Unverified;
                var isStillValid = canCheck
                                   && await _storage.VerifyPublishedArtifactOnDiskAsync(
                                       job.StorageDirectory,
                                       artifact.RelativePath,
                                       artifact.Sha256,
                                       job.OutputFormat,
                                       cancellationToken);

                if (isStillValid)
                {
                    if (artifact.IntegrityStatus == ArtifactIntegrityStatus.Unverified)
                    {
                        verifiedArtifactIds.Add(artifact.Id);
                    }

                    continue;
                }

                var isolated = await _storage.QuarantinePublishedArtifactAsync(
                    job.StorageDirectory,
                    artifact.RelativePath,
                    artifact.PreviewRelativePath,
                    "manual_retry_quarantine",
                    cancellationToken);

                if (isolated)
                {
                    artifactIdsToRemove.Add(artifact.Id);
                }
                else
                {
                    artifact.IntegrityStatus = ArtifactIntegrityStatus.QuarantinePending;
                    artifact.IntegrityError = "Datei ist weiterhin gesperrt und konnte beim Retry nicht in Quarantäne verschoben werden.";
                    blockedFrames.Add(artifact.FrameNumber);
                }
            }

            if (blockedFrames.Count > 0)
            {
                var msg = $"Retry nicht möglich: Beschädigtes Artefakt (Frame {string.Join(", ", blockedFrames)}) ist weiterhin gesperrt und konnte nicht in Quarantäne verschoben werden.";
                foreach (var task in failedTasks.Where(t => t.GetFrameNumbers().Any(blockedFrames.Contains)))
                {
                    task.ErrorMessage = msg;
                }

                if (job.Status == RenderJobStatus.Failed)
                {
                    job.ErrorMessage = msg;
                }

                await db.SaveChangesAsync(cancellationToken);
                throw new DomainConflictException(msg);
            }

            var targetTaskIds = failedTasks.Select(t => t.Id).ToList();
            await _taskQueue.RequeueFailedTasksAsync(
                jobId,
                targetTaskIds,
                artifactIdsToRemove,
                verifiedArtifactIds,
                cancellationToken);
        }

        return await GetJobDetailAsync(jobId, cancellationToken);
    }

    public async Task DeleteJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        using (await _lifecycleCoordinator.AcquireExclusiveLockAsync(cancellationToken))
        {
            if (_storage.IsDeletionLocked(jobId) || _activeUploadRegistry.HasActiveUploadsForJob(jobId))
            {
                throw new DomainConflictException("Der Job hat aktive Downloads oder Frame-Uploads und kann erst danach gelöscht werden.");
            }

            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var job = await db.Jobs
                .Include(j => j.Tasks)
                .Include(j => j.Artifacts)
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
                ?? throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");

            if (!job.CanDelete)
            {
                throw new DomainConflictException($"Job im Status '{job.Status}' kann nicht gelöscht werden.");
            }

            var storageDir = job.StorageDirectory;

            // Clear ActiveAttemptId and Artifacts before cascade delete to avoid any SQLite Restrict FK constraint issues
            foreach (var task in job.Tasks)
            {
                task.ActiveAttemptId = null;
            }

            db.Artifacts.RemoveRange(job.Artifacts);
            db.Jobs.Remove(job);
            await db.SaveChangesAsync(cancellationToken);

            await _storage.DeleteJobStorageAsync(storageDir, cancellationToken);
            _progressReporter.ClearJobMetrics(jobId);
        }
    }

    public async Task<IReadOnlyList<JobArtifactDto>> GetArtifactsAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var exists = await db.Jobs.AnyAsync(j => j.Id == jobId, cancellationToken);
        if (!exists)
        {
            throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");
        }

        var artifacts = await db.Artifacts
            .AsNoTracking()
            .Where(a => a.JobId == jobId)
            .OrderBy(a => a.FrameNumber)
            .ToListAsync(cancellationToken);

        return artifacts.Select(MapArtifact).ToList();
    }

    public async Task<(Stream Stream, string FileName, string ContentType, IDisposable? DeletionLock)> OpenArtifactAsync(
        Guid jobId,
        Guid artifactId,
        CancellationToken cancellationToken = default)
    {
        var dlLock = _storage.TryAcquireDeletionLock(jobId);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var artifact = await db.Artifacts
                .AsNoTracking()
                .Include(a => a.Job)
                .FirstOrDefaultAsync(a => a.JobId == jobId && a.Id == artifactId, cancellationToken)
                ?? throw new DomainNotFoundException("Artefakt wurde nicht gefunden.");

            if (artifact.IntegrityStatus != ArtifactIntegrityStatus.Valid)
            {
                throw new DomainConflictException(
                    $"Artefakt (Frame {artifact.FrameNumber}) ist als '{artifact.IntegrityStatus}' markiert und darf nicht heruntergeladen werden.");
            }

            var stream = _storage.OpenArtifactReadStream(artifact.Job!.StorageDirectory, artifact.RelativePath);
            return (stream, artifact.FileName, artifact.ContentType, dlLock);
        }
        catch
        {
            dlLock?.Dispose();
            throw;
        }
    }

    public async Task<(Stream Stream, string FileName, string ContentType, IDisposable? DeletionLock)> OpenPreviewAsync(
        Guid jobId,
        Guid artifactId,
        CancellationToken cancellationToken = default)
    {
        var dlLock = _storage.TryAcquireDeletionLock(jobId);
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var artifact = await db.Artifacts
                .AsNoTracking()
                .Include(a => a.Job)
                .FirstOrDefaultAsync(a => a.JobId == jobId && a.Id == artifactId, cancellationToken)
                ?? throw new DomainNotFoundException("Artefakt wurde nicht gefunden.");

            if (artifact.IntegrityStatus != ArtifactIntegrityStatus.Valid)
            {
                throw new DomainConflictException(
                    $"Vorschau für Frame {artifact.FrameNumber} ist blockiert, da das Artefakt als '{artifact.IntegrityStatus}' markiert ist.");
            }

            if (artifact.PreviewStatus != ArtifactPreviewStatus.Available || string.IsNullOrWhiteSpace(artifact.PreviewRelativePath))
            {
                throw new DomainNotFoundException(artifact.PreviewError ?? "Keine Vorschau verfügbar.");
            }

            var stream = _storage.OpenPreviewReadStream(artifact.Job!.StorageDirectory, artifact.PreviewRelativePath);
            return (stream, $"preview_{artifact.FrameNumber:D4}.png", "image/png", dlLock);
        }
        catch
        {
            dlLock?.Dispose();
            throw;
        }
    }

    public async Task WriteArtifactsZipAsync(Guid jobId, Stream destinationStream, CancellationToken cancellationToken = default)
    {
        using var dlLock = _storage.TryAcquireDeletionLock(jobId);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var job = await db.Jobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
            ?? throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");

        var allArtifacts = await db.Artifacts
            .AsNoTracking()
            .Where(a => a.JobId == jobId)
            .OrderBy(a => a.FrameNumber)
            .Select(a => new { a.FrameNumber, a.FileName, a.RelativePath, a.IntegrityStatus })
            .ToListAsync(cancellationToken);

        var invalidFrames = allArtifacts
            .Where(a => a.IntegrityStatus != ArtifactIntegrityStatus.Valid)
            .Select(a => a.FrameNumber)
            .ToList();

        if (invalidFrames.Count > 0)
        {
            throw new DomainConflictException(
                $"ZIP-Download blockiert: Beschädigte oder nicht isolierte Artefakte vorhanden (Frames: {string.Join(", ", invalidFrames)}).");
        }

        var validArtifacts = allArtifacts
            .Select(a => (a.FrameNumber, a.FileName, a.RelativePath))
            .ToList();

        if (validArtifacts.Count == 0)
        {
            throw new DomainNotFoundException("Für diesen Job liegen noch keine veröffentlichten Artefakte vor.");
        }

        await _storage.WriteArtifactsZipAsync(job.StorageDirectory, validArtifacts, destinationStream, cancellationToken);
    }

    public async Task<string> GetLogsAsync(
        Guid jobId,
        Guid? taskId = null,
        Guid? attemptId = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var job = await db.Jobs
            .AsNoTracking()
            .Include(j => j.Tasks.OrderBy(t => t.SequenceNumber))
            .ThenInclude(t => t.Attempts.OrderBy(a => a.StartedAtUtc))
            .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken)
            ?? throw new DomainNotFoundException($"Job '{jobId}' wurde nicht gefunden.");

        var attempts = job.Tasks
            .Where(t => !taskId.HasValue || t.Id == taskId.Value)
            .SelectMany(t => t.Attempts.Select(a => (Task: t, Attempt: a)))
            .Where(x => !attemptId.HasValue || x.Attempt.Id == attemptId.Value)
            .ToList();

        if (attempts.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var (task, attempt) in attempts)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"=== Task #{task.SequenceNumber} | Attempt {attempt.Id:N} ({attempt.Status}, {attempt.StartedAtUtc:u}) ===");
            var content = await _storage.ReadLogFileAsync(job.StorageDirectory, attempt.LogFilePath, maxLines: 500, cancellationToken);
            sb.AppendLine(string.IsNullOrWhiteSpace(content) ? "(keine Logausgaben)" : content);
        }

        return sb.ToString();
    }

    public async Task<CleanupResultDto> RunCleanupAsync(bool manual = false, CancellationToken cancellationToken = default)
    {
        using (await _lifecycleCoordinator.AcquireExclusiveLockAsync(cancellationToken))
        {
            var cutoff = DateTime.UtcNow.AddDays(-_storageOptions.RetentionDays);
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

            var candidates = await db.Jobs
                .Include(j => j.Tasks)
                .Include(j => j.Artifacts)
                .Where(j => (j.Status == RenderJobStatus.Completed || j.Status == RenderJobStatus.Failed || j.Status == RenderJobStatus.Cancelled)
                            && (j.CompletedAtUtc ?? j.CreatedAtUtc) <= cutoff)
                .ToListAsync(cancellationToken);

            var deletedIds = new List<Guid>();
            var skippedReasons = new List<string>();
            long freedBytes = 0;

            foreach (var job in candidates)
            {
                if (_storage.IsDeletionLocked(job.Id))
                {
                    skippedReasons.Add($"Job '{job.Name}' ({job.Id:N}): aktiver Download.");
                    continue;
                }

                var size = _storage.GetJobDiskUsageBytes(job.StorageDirectory);
                var storageDir = job.StorageDirectory;

                foreach (var task in job.Tasks)
                {
                    task.ActiveAttemptId = null;
                }

                db.Artifacts.RemoveRange(job.Artifacts);
                db.Jobs.Remove(job);
                await db.SaveChangesAsync(cancellationToken);

                await _storage.DeleteJobStorageAsync(storageDir, cancellationToken);
                _progressReporter.ClearJobMetrics(job.Id);

                deletedIds.Add(job.Id);
                freedBytes += size;
            }

            if (deletedIds.Count > 0)
            {
                _logger.LogInformation(
                    "Bereinigung ({Mode}) abgeschlossen: {Count} Jobs gelöscht, {FreedMb} MB freigegeben.",
                    manual ? "manuell" : "automatisch",
                    deletedIds.Count,
                    freedBytes / (1024 * 1024));
            }

            await _nodeCoordinator.RunOrphanUploadSweepAsync(includeRecent: false, cancellationToken);

            return new CleanupResultDto(deletedIds.Count, freedBytes, deletedIds, skippedReasons);
        }
    }

    public async Task<SystemStatusDto> GetSystemStatusAsync(bool refreshProfiles = false, CancellationToken cancellationToken = default)
    {
        var profiles = await _profileCatalog.GetAllProfilesAsync(refreshProfiles, cancellationToken);

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var activeCount = await db.Tasks.CountAsync(t => t.Status == RenderTaskStatus.Running, cancellationToken);
        var queuedCount = await db.Tasks.CountAsync(t => t.Status == RenderTaskStatus.Queued, cancellationToken);
        var totalNodeCount = await db.Nodes.CountAsync(cancellationToken);
        var onlineNodeCount = await db.Nodes.CountAsync(n => n.Connectivity == NodeConnectivity.Online, cancellationToken);

        var cutoff = DateTime.UtcNow.AddDays(-_storageOptions.RetentionDays);
        var eligibleCleanup = await db.Jobs.CountAsync(
            j => (j.Status == RenderJobStatus.Completed || j.Status == RenderJobStatus.Failed || j.Status == RenderJobStatus.Cancelled)
                 && (j.CompletedAtUtc ?? j.CreatedAtUtc) <= cutoff,
            cancellationToken);

        var dirs = await db.Jobs.AsNoTracking().Select(j => j.StorageDirectory).ToListAsync(cancellationToken);
        long totalJobBytes = 0;
        foreach (var dir in dirs)
        {
            totalJobBytes += _storage.GetJobDiskUsageBytes(dir);
        }

        var storageStatus = _storage.GetStorageStatus(totalJobBytes, eligibleCleanup);
        return new SystemStatusDto(profiles, storageStatus, activeCount, queuedCount, onlineNodeCount, totalNodeCount);
    }

    private JobSummaryDto MapToSummary(RenderJob job)
    {
        var completedFrames = job.Artifacts
            .Where(a => a.IntegrityStatus == ArtifactIntegrityStatus.Valid)
            .Select(a => a.FrameNumber)
            .Distinct()
            .Count();
        var totalFrames = job.TotalRequestedFrameCount;

        var activeAttempts = new List<ActiveAttemptSummaryDto>();
        double activeFractionalFrames = 0;
        foreach (var task in job.Tasks.Where(t => t.Status == RenderTaskStatus.Running).OrderBy(t => t.SequenceNumber))
        {
            var runningAttempt = task.ActiveAttemptId.HasValue
                ? task.Attempts.FirstOrDefault(a => a.Id == task.ActiveAttemptId.Value)
                : task.Attempts.FirstOrDefault(a => a.Status == RenderAttemptStatus.Running);
            if (runningAttempt is null)
            {
                continue;
            }

            var live = _progressReporter.GetLatestAttemptProgress(runningAttempt.Id);
            var frames = task.GetFrameNumbers();
            var currentFrame = live?.FrameNumber ?? task.CurrentFrame ?? (frames.Count > 0 ? frames[0] : null);
            var currentSample = live?.CurrentSample;
            var totalSamples = live?.TotalSamples;

            if (currentSample.HasValue && totalSamples is > 0)
            {
                activeFractionalFrames += Math.Clamp((double)currentSample.Value / totalSamples.Value, 0.0, 0.99);
            }

            activeAttempts.Add(new ActiveAttemptSummaryDto(
                task.Id,
                runningAttempt.Id,
                task.SequenceNumber,
                string.IsNullOrWhiteSpace(runningAttempt.NodeNameSnapshot) ? "Lokal (Controller)" : runningAttempt.NodeNameSnapshot,
                runningAttempt.NodeId.HasValue,
                currentFrame,
                frames,
                runningAttempt.StartedAtUtc,
                currentSample,
                totalSamples));
        }

        var progress = FramePlanner.CalculateJobProgress(job.Status, totalFrames, completedFrames, activeFractionalFrames);
        double? eta = job.Status is RenderJobStatus.Running or RenderJobStatus.Queued
            ? _progressReporter.GetEstimatedRemainingSeconds(job.Id, Math.Max(0, totalFrames - completedFrames))
            : null;

        return new JobSummaryDto(
            job.Id,
            job.Name,
            job.Status.ToString(),
            job.Priority,
            job.BlenderProfileKey,
            job.BlenderVersion,
            EnumParsers.FormatComputeDevice(job.ComputeDevice),
            job.ResolvedBackend,
            job.FrameStart,
            job.FrameEnd,
            job.FrameStep,
            totalFrames,
            completedFrames,
            progress,
            eta,
            EnumParsers.FormatOutputFormat(job.OutputFormat),
            job.ColorDepth,
            job.CreatedAtUtc,
            job.QueuedAtUtc,
            job.StartedAtUtc,
            job.CompletedAtUtc,
            job.ErrorMessage,
            activeAttempts);
    }

    private JobDetailDto MapToDetail(RenderJob job)
    {
        var summary = MapToSummary(job);
        var hasPartial = job.Artifacts.Any(a => a.IntegrityStatus == ArtifactIntegrityStatus.Valid) && job.Status is not RenderJobStatus.Completed;

        return new JobDetailDto(
            summary,
            job.ChunkSize,
            job.ScenePackageType.ToString(),
            job.SceneEntryRelativePath,
            job.GetSceneCandidates(),
            job.UploadedBytes,
            job.DeviceFallbackReason,
            job.RequestedOverridesJson,
            job.EffectiveSettingsJson,
            job.GetMissingAssets(),
            hasPartial,
            job.Tasks.OrderBy(t => t.SequenceNumber).Select(t => new RenderTaskDto(
                t.Id,
                t.SequenceNumber,
                t.GetFrameNumbers(),
                t.Status.ToString(),
                t.ActiveAttemptId,
                t.RetryCount,
                t.CurrentFrame,
                t.ProgressPercent,
                t.StartedAtUtc,
                t.CompletedAtUtc,
                t.ErrorMessage,
                t.Attempts.OrderByDescending(a => a.StartedAtUtc).Select(a => new RenderAttemptDto(
                    a.Id,
                    a.Status.ToString(),
                    a.BlenderVersion,
                    a.DeviceInfoJson,
                    a.StartedAtUtc,
                    a.LastProgressAtUtc,
                    a.EndedAtUtc,
                    a.ExitCode,
                    a.ErrorMessage,
                    a.NodeId,
                    a.NodeNameSnapshot)).ToList(),
                t.LeaseRecoveryCount)).ToList(),
            job.Events.OrderBy(e => e.CreatedAtUtc).Select(e => new JobEventDto(
                e.Id, e.Status.ToString(), e.CreatedAtUtc, e.Reason)).ToList(),
            job.Artifacts.OrderBy(a => a.FrameNumber).Select(MapArtifact).ToList());
    }

    private static JobArtifactDto MapArtifact(JobArtifact a) => new(
        a.Id,
        a.AttemptId,
        a.FrameNumber,
        a.FileName,
        a.ContentType,
        a.SizeBytes,
        a.Sha256,
        a.Width,
        a.Height,
        a.PreviewStatus.ToString(),
        a.IntegrityStatus == ArtifactIntegrityStatus.Valid && a.PreviewStatus == ArtifactPreviewStatus.Available && !string.IsNullOrWhiteSpace(a.PreviewRelativePath),
        a.PreviewError,
        a.CreatedAtUtc,
        a.IntegrityStatus.ToString(),
        a.IntegrityError);

    private static void ValidateOverrides(RenderOverridesDto? overrides)
    {
        if (overrides is null)
        {
            return;
        }

        if (overrides.Samples is <= 0 or > 100000)
        {
            throw new DomainValidationException("Samples muss zwischen 1 und 100000 liegen.");
        }

        if (overrides.ResolutionX is <= 0 or > 32768)
        {
            throw new DomainValidationException("ResolutionX muss zwischen 1 und 32768 liegen.");
        }

        if (overrides.ResolutionY is <= 0 or > 32768)
        {
            throw new DomainValidationException("ResolutionY muss zwischen 1 und 32768 liegen.");
        }

        if (overrides.ResolutionPercentage is <= 0 or > 1000)
        {
            throw new DomainValidationException("ResolutionPercentage muss zwischen 1 und 1000 liegen.");
        }
    }
}
