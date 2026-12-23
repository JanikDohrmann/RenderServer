using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Infrastructure.Persistence;

namespace RenderServer.Infrastructure.Workers;

/// <summary>
/// Runs database migrations (with mandatory verified WAL backup) and startup recovery
/// (including orphan upload sweeping) independently of whether a local render worker is enabled.
/// </summary>
public sealed class ControllerBootstrapHostedService(
    IDbContextFactory<RenderServerDbContext> dbFactory,
    IRenderTaskQueue taskQueue,
    IOptions<MultiNodeOptions> multiNodeOptions,
    ILogger<ControllerBootstrapHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            await DatabaseMigrationHelper.MigrateSafelyAsync(
                db,
                logger,
                multiNodeOptions.Value.MigrationBackupRetentionCount,
                cancellationToken);
        }

        await taskQueue.RunStartupRecoveryAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class LeaseExpirationWorker(
    INodeTaskCoordinator nodeCoordinator,
    IOptions<MultiNodeOptions> multiNodeOptions,
    ILogger<LeaseExpirationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalSeconds = Math.Max(1, multiNodeOptions.Value.WatchdogIntervalSeconds);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await nodeCoordinator.RunLeaseWatchdogSweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Fehler im LeaseExpirationWorker.");
            }
        }
    }
}

public sealed class JobValidationWorker(
    IJobValidationQueue validationQueue,
    IServiceScopeFactory scopeFactory,
    ILogger<JobValidationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var jobId in validationQueue.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
                await jobService.ProcessValidationAsync(jobId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unerwarteter Fehler bei der Validierung von Job {JobId}.", jobId);
            }
        }
    }
}

public sealed class InProcessRenderWorker : BackgroundService
{
    private readonly IDbContextFactory<RenderServerDbContext> _dbFactory;
    private readonly IRenderTaskQueue _taskQueue;
    private readonly IRenderExecutor _executor;
    private readonly IJobStorage _storage;
    private readonly IBlenderProfileResolver _profileResolver;
    private readonly BlenderOptions _blenderOptions;
    private readonly ILogger<InProcessRenderWorker> _logger;

    public InProcessRenderWorker(
        IDbContextFactory<RenderServerDbContext> dbFactory,
        IRenderTaskQueue taskQueue,
        IRenderExecutor executor,
        IJobStorage storage,
        IBlenderProfileResolver profileResolver,
        IOptions<BlenderOptions> blenderOptions,
        ILogger<InProcessRenderWorker> logger)
    {
        _dbFactory = dbFactory;
        _taskQueue = taskQueue;
        _executor = executor;
        _storage = storage;
        _profileResolver = profileResolver;
        _blenderOptions = blenderOptions.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var concurrency = Math.Max(1, _blenderOptions.MaxConcurrentTasks);
        var loops = Enumerable.Range(1, concurrency)
            .Select(slot => RunWorkerSlotAsync(slot, stoppingToken))
            .ToArray();

        await Task.WhenAll(loops);
    }

    private async Task RunWorkerSlotAsync(int slotId, CancellationToken stoppingToken)
    {
        _logger.LogInformation("RenderWorker Slot #{Slot} gestartet.", slotId);

        while (!stoppingToken.IsCancellationRequested)
        {
            ClaimedRenderTask? claimed = null;
            try
            {
                claimed = await _taskQueue.ClaimNextTaskAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fehler beim Reservieren des nächsten Tasks in Slot #{Slot}.", slotId);
            }

            if (claimed is null)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            await ExecuteClaimedTaskAsync(claimed, stoppingToken);
        }
    }

    private async Task ExecuteClaimedTaskAsync(ClaimedRenderTask claimed, CancellationToken stoppingToken)
    {
        // Keep user cancellation completely separate from host shutdown & schedule preemption so a graceful
        // service stop or Hard-Stop marks the attempt as Interrupted/Queued instead of permanently Cancelling the task.
        using var userCancelCts = new CancellationTokenSource();
        using var preemptCts = new CancellationTokenSource();
        using var shutdownOrPreemptCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, preemptCts.Token);
        using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(userCancelCts.Token, shutdownOrPreemptCts.Token);
        _taskQueue.RegisterRunningAttemptCancellation(claimed.JobId, claimed.AttemptId, userCancelCts);
        _taskQueue.RegisterRunningAttemptPreemption(claimed.AttemptId, preemptCts);

        try
        {
            // Verify storage space & Blender profile version consistency before launching
            _storage.EnsureEnoughFreeSpaceForOperation(0, "Task-Start");

            var profile = await _profileResolver.GetProfileAsync(claimed.BlenderProfileKey, forceRefresh: true, combinedCts.Token);
            if (profile is null || !profile.IsAvailable)
            {
                await _taskQueue.CompleteAttemptAsync(
                    claimed.JobId,
                    claimed.TaskId,
                    claimed.AttemptId,
                    new RenderExecutionResult(
                        false, false, false, null, null, null,
                        $"Blender-Profil '{claimed.BlenderProfileKey}' ist nicht verfügbar: {profile?.ErrorMessage}"),
                    CancellationToken.None);
                return;
            }

            if (!string.IsNullOrWhiteSpace(claimed.ExpectedBlenderVersion) &&
                !Services.CapabilityMatcher.MatchesVersion(profile.DetectedVersion, claimed.ExpectedBlenderVersion, claimed.VersionMatchPolicy))
            {
                await _taskQueue.CompleteAttemptAsync(
                    claimed.JobId,
                    claimed.TaskId,
                    claimed.AttemptId,
                    new RenderExecutionResult(
                        false, false, false, null, null, null,
                        $"Blender-Version entspricht nicht der Richtlinie '{claimed.VersionMatchPolicy}' (erwartet: '{claimed.ExpectedBlenderVersion}', aktuell: '{profile.DetectedVersion}'). Task gestoppt, um gemischte Sequenzen zu vermeiden."),
                    CancellationToken.None);
                return;
            }

            var effectiveBackend = Application.Services.BackendResolutionHelper.ResolveEffectiveBackendForNode(
                profile.AvailableBackends,
                claimed.ComputeDevice,
                claimed.ResolvedBackend,
                claimed.BackendConsistencyPolicy);
            var effectiveClaimed = claimed with { ResolvedBackend = effectiveBackend };

            var attemptDir = _storage.GetAttemptDirectory(claimed.StorageDirectory, claimed.TaskId, claimed.AttemptId);
            var logPath = _storage.GetAttemptLogPath(claimed.StorageDirectory, claimed.TaskId, claimed.AttemptId);

            // Always materialize the local render scene strictly from the verified immutable distribution package
            // so local and remote workers are guaranteed to render identical scene bytes!
            var sceneAbsPath = await _storage.MaterializeVerifiedSceneForLocalExecutionAsync(
                claimed.StorageDirectory,
                claimed.ScenePackageType,
                claimed.ScenePackageRelativePath ?? string.Empty,
                claimed.ScenePackageSha256 ?? string.Empty,
                claimed.SceneEntryRelativePath,
                attemptDir,
                combinedCts.Token);

            var execResult = await _executor.ExecuteTaskAsync(
                new RenderExecutionRequest(effectiveClaimed, profile.ExecutablePath, sceneAbsPath, attemptDir, logPath),
                async (frameNumber, sourceFilePath, previewSourcePath, ct) =>
                {
                    if (!await _taskQueue.IsAttemptActiveAndNotCancelledAsync(claimed.JobId, claimed.TaskId, claimed.AttemptId, ct))
                    {
                        return false;
                    }

                    var published = await _storage.VerifyAndPublishFrameAsync(
                        claimed.StorageDirectory,
                        claimed.AttemptId,
                        frameNumber,
                        claimed.OutputFormat,
                        sourceFilePath,
                        previewSourcePath,
                        claimed.ExpectedWidth,
                        claimed.ExpectedHeight,
                        ct);

                    if (published is null)
                    {
                        return false;
                    }

                    var artifactId = await _taskQueue.RegisterPublishedArtifactAsync(
                        claimed.JobId,
                        claimed.TaskId,
                        claimed.AttemptId,
                        published,
                        ct);

                    return artifactId.HasValue;
                },
                userCancelCts.Token,
                shutdownOrPreemptCts.Token);

            if (preemptCts.IsCancellationRequested && !userCancelCts.IsCancellationRequested && !execResult.Succeeded)
            {
                execResult = execResult with
                {
                    WasCancelled = false,
                    WasHostShutdown = true,
                    IsTransientFailure = true,
                    ErrorMessage = "Lokaler Worker durch Zeitplan/Deaktivierung gestoppt (Hard-Stop) – Task zurück in Queue."
                };
            }

            await _taskQueue.CompleteAttemptAsync(
                claimed.JobId,
                claimed.TaskId,
                claimed.AttemptId,
                execResult,
                CancellationToken.None);
        }
        catch (OperationCanceledException) when (preemptCts.IsCancellationRequested && !userCancelCts.IsCancellationRequested)
        {
            _logger.LogInformation("Lokaler Worker Hard-Stop während Task {TaskId} (Job {JobId}); Versuch wird unterbrochen und neu eingereiht.", claimed.TaskId, claimed.JobId);
            await _taskQueue.CompleteAttemptAsync(
                claimed.JobId,
                claimed.TaskId,
                claimed.AttemptId,
                new RenderExecutionResult(
                    false, false, true, null, null, null,
                    "Lokaler Worker durch Zeitplan/Deaktivierung gestoppt (Hard-Stop) – Task zurück in Queue.",
                    WasHostShutdown: true),
                CancellationToken.None);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested && !userCancelCts.IsCancellationRequested)
        {
            _logger.LogWarning("Worker-Shutdown während Task {TaskId} (Job {JobId}); Versuch wird als unterbrochen markiert.", claimed.TaskId, claimed.JobId);
            await _taskQueue.CompleteAttemptAsync(
                claimed.JobId,
                claimed.TaskId,
                claimed.AttemptId,
                new RenderExecutionResult(false, false, true, null, null, null, "Durch Server-Shutdown unterbrochen.", WasHostShutdown: true),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fehler bei Ausführung von Task {TaskId} (Job {JobId}).", claimed.TaskId, claimed.JobId);
            await _taskQueue.CompleteAttemptAsync(
                claimed.JobId,
                claimed.TaskId,
                claimed.AttemptId,
                new RenderExecutionResult(false, false, false, null, null, null, ex.Message),
                CancellationToken.None);
        }
        finally
        {
            _taskQueue.UnregisterRunningAttemptCancellation(claimed.JobId, claimed.AttemptId);
            _taskQueue.UnregisterRunningAttemptPreemption(claimed.AttemptId);
            await _storage.CleanupAttemptWorkDirectoryAsync(claimed.StorageDirectory, claimed.TaskId, claimed.AttemptId, CancellationToken.None);
        }
    }
}

public sealed class RetentionCleanupWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<RetentionCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
                await jobService.RunCleanupAsync(manual: false, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Fehler bei automatischer Retention-Bereinigung.");
            }
        }
    }
}
