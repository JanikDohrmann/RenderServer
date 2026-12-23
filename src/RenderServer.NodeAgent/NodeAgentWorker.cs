using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Services;
using RenderServer.Contracts.Events;
using RenderServer.Contracts.Jobs;
using RenderServer.Contracts.Nodes;
using RenderServer.Domain.Enums;

namespace RenderServer.NodeAgent;

/// <summary>
/// Captures progress & log lines emitted by IRenderExecutor on the NodeAgent so they are batched into
/// the active attempt's heartbeat payloads.
/// </summary>
public sealed class NodeAttemptProgressCollector(ILogger<NodeAttemptProgressCollector>? logger = null) : IRenderProgressReporter
{
    private readonly ConcurrentDictionary<Guid, AttemptTelemetryBuffer> _buffers = new();

    public AttemptTelemetryBuffer GetOrCreate(Guid attemptId, string? jobLabel = null) =>
        _buffers.GetOrAdd(attemptId, _ => new AttemptTelemetryBuffer(jobLabel));

    public void Remove(Guid attemptId) => _buffers.TryRemove(attemptId, out _);

    public Task PublishAsync(JobLiveEventDto liveEvent, CancellationToken cancellationToken = default)
    {
        if (liveEvent.AttemptId.HasValue && _buffers.TryGetValue(liveEvent.AttemptId.Value, out var buf))
        {
            var frameChanged = liveEvent.FrameNumber.HasValue && liveEvent.FrameNumber != buf.CurrentFrame;
            if (liveEvent.FrameNumber.HasValue)
            {
                buf.CurrentFrame = liveEvent.FrameNumber;
            }

            if (liveEvent.CurrentSample.HasValue)
            {
                buf.CurrentSample = liveEvent.CurrentSample;
            }

            if (liveEvent.TotalSamples.HasValue)
            {
                buf.TotalSamples = liveEvent.TotalSamples;
            }

            if (!string.IsNullOrWhiteSpace(liveEvent.LogLine))
            {
                buf.EnqueueLogLine(liveEvent.LogLine);
            }

            if (logger is not null &&
                liveEvent.EventType == LiveEventTypes.Progress &&
                buf.CurrentFrame.HasValue &&
                buf.CurrentSample.HasValue &&
                buf.TotalSamples is > 0 &&
                buf.ShouldLogConsoleProgress(frameChanged, buf.CurrentSample.Value >= buf.TotalSamples.Value))
            {
                var pct = Math.Clamp(buf.CurrentSample.Value * 100.0 / buf.TotalSamples.Value, 0.0, 100.0);
                logger.LogInformation(
                    "[Render] {Job} | Frame {Frame} | Sample {Sample}/{Total} ({Pct:0.0} %)",
                    buf.JobLabel ?? liveEvent.JobId.ToString("N")[..8],
                    buf.CurrentFrame.Value,
                    buf.CurrentSample.Value,
                    buf.TotalSamples.Value,
                    pct);
            }
        }

        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<JobLiveEventDto> SubscribeToJobAsync(Guid jobId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield break;
    }

    public async IAsyncEnumerable<JobLiveEventDto> SubscribeToAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield break;
    }

    public double? GetEstimatedRemainingSeconds(Guid jobId, int remainingFrames) => null;
    public void RecordFrameDuration(Guid jobId, double seconds) { }
    public void ClearJobMetrics(Guid jobId) { }

    public sealed class AttemptTelemetryBuffer(string? jobLabel = null)
    {
        private readonly ConcurrentQueue<string> _logLines = new();
        private readonly Lock _stateLock = new();
        private int? _currentFrame;
        private int? _currentSample;
        private int? _totalSamples;
        private long _lastConsoleLogTs;
        private int? _lastLoggedSample;
        private int? _lastLoggedFrame;

        public string? JobLabel { get; } = jobLabel;
        public int? CurrentFrame { get { lock (_stateLock) return _currentFrame; } set { lock (_stateLock) _currentFrame = value; } }
        public int? CurrentSample { get { lock (_stateLock) return _currentSample; } set { lock (_stateLock) _currentSample = value; } }
        public int? TotalSamples { get { lock (_stateLock) return _totalSamples; } set { lock (_stateLock) _totalSamples = value; } }

        public bool ShouldLogConsoleProgress(bool frameChanged, bool isFinalSample)
        {
            lock (_stateLock)
            {
                if (_currentFrame == _lastLoggedFrame && _currentSample == _lastLoggedSample)
                {
                    return false;
                }

                var nowTs = Stopwatch.GetTimestamp();
                var elapsed = _lastConsoleLogTs == 0 ? TimeSpan.MaxValue : Stopwatch.GetElapsedTime(_lastConsoleLogTs, nowTs);
                if (frameChanged || isFinalSample || elapsed >= TimeSpan.FromSeconds(5))
                {
                    _lastConsoleLogTs = nowTs;
                    _lastLoggedFrame = _currentFrame;
                    _lastLoggedSample = _currentSample;
                    return true;
                }

                return false;
            }
        }

        public void EnqueueLogLine(string line)
        {
            if (_logLines.Count < 200)
            {
                _logLines.Enqueue(line);
            }
        }

        public List<string> DrainLogLines()
        {
            var list = new List<string>();
            while (_logLines.TryDequeue(out var line))
            {
                list.Add(line);
            }

            return list;
        }
    }
}

/// <summary>
/// Tracks conservative monotonic lease validity measured strictly from the SEND timestamp of the last
/// confirmed Claim or Heartbeat request so Blender self-terminates strictly BEFORE controller lease expiry.
/// </summary>
public sealed class ClientSideLeaseGuard
{
    private readonly Lock _stateLock = new();
    private TimeSpan _safetyMargin;
    private TimeSpan _lastGrantedLeaseDuration;
    private TimeSpan _safeLifetime;
    private long _lastConfirmedOriginTimestamp;

    public ClientSideLeaseGuard(long claimSentTimestamp, int leaseDurationSeconds, int safetyMarginSeconds)
    {
        _safetyMargin = TimeSpan.FromSeconds(Math.Max(1, safetyMarginSeconds));
        _lastGrantedLeaseDuration = TimeSpan.FromSeconds(Math.Max(0, leaseDurationSeconds));
        _safeLifetime = ComputeSafeLifetime(_lastGrantedLeaseDuration, _safetyMargin);
        _lastConfirmedOriginTimestamp = claimSentTimestamp;
    }

    public TimeSpan SafeLifetime
    {
        get
        {
            lock (_stateLock)
            {
                return _safeLifetime;
            }
        }
    }

    public TimeSpan SafetyMargin
    {
        get
        {
            lock (_stateLock)
            {
                return _safetyMargin;
            }
        }
    }

    public void ConfirmRenewal(long heartbeatSentTimestamp, TimeSpan? grantedLeaseDuration = null, int? safetyMarginSeconds = null)
    {
        lock (_stateLock)
        {
            if (heartbeatSentTimestamp < _lastConfirmedOriginTimestamp)
            {
                return;
            }

            _lastConfirmedOriginTimestamp = heartbeatSentTimestamp;
            if (safetyMarginSeconds.HasValue)
            {
                _safetyMargin = TimeSpan.FromSeconds(Math.Max(1, safetyMarginSeconds.Value));
            }

            if (grantedLeaseDuration.HasValue)
            {
                _lastGrantedLeaseDuration = grantedLeaseDuration.Value > TimeSpan.Zero
                    ? grantedLeaseDuration.Value
                    : TimeSpan.Zero;
            }

            _safeLifetime = ComputeSafeLifetime(_lastGrantedLeaseDuration, _safetyMargin);
        }
    }

    public bool IsExpired()
    {
        lock (_stateLock)
        {
            return Stopwatch.GetElapsedTime(_lastConfirmedOriginTimestamp) >= _safeLifetime;
        }
    }

    public TimeSpan Remaining()
    {
        lock (_stateLock)
        {
            var remaining = _safeLifetime - Stopwatch.GetElapsedTime(_lastConfirmedOriginTimestamp);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    private static TimeSpan ComputeSafeLifetime(TimeSpan grantedLeaseDuration, TimeSpan safetyMargin)
    {
        var safe = grantedLeaseDuration - safetyMargin;
        return safe > TimeSpan.Zero ? safe : TimeSpan.Zero;
    }
}

public sealed class NodeAgentWorker(
    NodeControllerClient client,
    NodeSceneCache sceneCache,
    IBlenderProfileResolver profileResolver,
    IRenderExecutor executor,
    NodeAttemptProgressCollector progressCollector,
    IOptions<NodeAgentOptions> options,
    ILogger<NodeAgentWorker> logger) : BackgroundService
{
    private readonly NodeAgentOptions _options = options.Value;
    private int _activeSlots;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var fullWorkDir = Path.GetFullPath(_options.WorkDirectory);
        var fullCacheDir = Path.GetFullPath(_options.CacheDirectory);
        Directory.CreateDirectory(fullWorkDir);

        logger.LogInformation(
            "Starte RenderServer.NodeAgent '{NodeName}' (Controller={Url}, Slots={Slots}, Cache={Cache}, Work={Work}).",
            _options.NodeName,
            _options.ControllerBaseUrl,
            Math.Clamp(_options.MaxConcurrentTasks, 1, 16),
            fullCacheDir,
            fullWorkDir);

        RegisterNodeResponse? registration = null;
        while (registration is null && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                logger.LogInformation("Prüfe lokale Blender-Profile und registriere Node am Controller...");
                registration = await RegisterWithControllerAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Registrierung am Controller fehlgeschlagen; erneuter Versuch in 5 Sekunden.");
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); } catch (OperationCanceledException) { return; }
            }
        }

        if (registration is null)
        {
            return;
        }

        logger.LogInformation(
            "NodeAgent '{NodeName}' ({NodeId}) erfolgreich registriert (Mode={Mode}, Heartbeat={Hb}s, Lease={Lease}s).",
            registration.Name,
            registration.NodeId,
            registration.SchedulingMode,
            registration.HeartbeatIntervalSeconds,
            registration.LeaseDurationSeconds);

        var idleHeartbeatTask = RunIdleHeartbeatLoopAsync(registration.NodeId, registration.HeartbeatIntervalSeconds, stoppingToken);

        var slots = Math.Clamp(_options.MaxConcurrentTasks, 1, 16);
        var slotTasks = Enumerable.Range(1, slots)
            .Select(slot => RunSlotLoopAsync(slot, registration, stoppingToken))
            .ToArray();

        await Task.WhenAll(slotTasks.Append(idleHeartbeatTask));
    }

    public async Task<RegisterNodeResponse> RegisterWithControllerAsync(CancellationToken ct)
    {
        var profiles = await profileResolver.GetProfilesAsync(forceRefresh: true, ct);
        foreach (var p in profiles)
        {
            if (p.IsAvailable)
            {
                logger.LogInformation(
                    "[Blender] Profil '{Key}' verfügbar: Version {Ver} | Backends: [{Backends}] | Pfad: {Path}",
                    p.Key,
                    p.DetectedVersion,
                    string.Join(", ", p.AvailableBackends),
                    p.ExecutablePath);
            }
            else
            {
                logger.LogWarning(
                    "[Blender] Profil '{Key}' NICHT verfügbar ({Path}): {Err}",
                    p.Key,
                    p.ExecutablePath,
                    p.ErrorMessage);
            }
        }

        var capProfiles = profiles
            .Where(p => p.IsAvailable && !string.IsNullOrWhiteSpace(p.DetectedVersion))
            .Select(p => new NodeProfileCapabilityDto(
                p.Key,
                p.DisplayName,
                p.DetectedVersion,
                p.AvailableBackends,
                p.Devices))
            .ToList();

        var caps = new NodeCapabilitiesDto(
            capProfiles,
            _options.Tags,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            Environment.ProcessorCount);

        var req = new RegisterNodeRequest(
            _options.NodeName,
            Environment.MachineName,
            RuntimeInformation.OSDescription,
            _options.AgentVersion,
            Math.Clamp(_options.MaxConcurrentTasks, 1, 16),
            caps);

        return await client.RegisterAsync(req, ct);
    }

    private async Task RunIdleHeartbeatLoopAsync(Guid nodeId, int heartbeatIntervalSeconds, CancellationToken stoppingToken)
    {
        var currentIntervalSeconds = Math.Max(1, heartbeatIntervalSeconds);
        string? lastMode = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(currentIntervalSeconds), stoppingToken);
                var resp = await client.SendIdleHeartbeatAsync(nodeId, Volatile.Read(ref _activeSlots), stoppingToken);
                if (resp.HeartbeatIntervalSeconds is > 0)
                {
                    currentIntervalSeconds = resp.HeartbeatIntervalSeconds.Value;
                }

                if (!string.IsNullOrWhiteSpace(resp.SchedulingMode) &&
                    !string.Equals(lastMode, resp.SchedulingMode, StringComparison.OrdinalIgnoreCase))
                {
                    if (lastMode is not null)
                    {
                        logger.LogInformation("[Controller] Scheduling-Modus geändert: {Old} -> {New}", lastMode, resp.SchedulingMode);
                    }

                    lastMode = resp.SchedulingMode;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Leerlauf-Heartbeat an Controller fehlgeschlagen.");
            }
        }
    }

    private async Task RunSlotLoopAsync(int slotId, RegisterNodeResponse reg, CancellationToken stoppingToken)
    {
        var pollDelay = TimeSpan.FromMilliseconds(Math.Max(100, _options.PollIntervalMilliseconds));
        var announcedWaiting = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!announcedWaiting)
                {
                    logger.LogInformation("[Slot #{Slot}] Bereit – warte auf Validierungs- oder Renderaufträge...", slotId);
                    announcedWaiting = true;
                }

                // 1. Check for pending remote validation tasks first (fast & unlocks queued render tasks)
                var (valTask, valSentTs) = await client.ClaimValidationTaskAsync(reg.NodeId, stoppingToken);
                if (valTask is not null)
                {
                    announcedWaiting = false;
                    Interlocked.Increment(ref _activeSlots);
                    try
                    {
                        await ExecuteValidationTaskAsync(slotId, reg, valTask, valSentTs, stoppingToken);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeSlots);
                    }

                    continue;
                }

                // 2. Claim next eligible render task
                var (renderTask, renderSentTs) = await client.ClaimRenderTaskAsync(reg.NodeId, stoppingToken);
                if (renderTask is not null)
                {
                    announcedWaiting = false;
                    Interlocked.Increment(ref _activeSlots);
                    try
                    {
                        await ExecuteRenderTaskAsync(slotId, reg, renderTask, renderSentTs, stoppingToken);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeSlots);
                    }

                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Fehler in NodeAgent Slot #{Slot}; warte bis zum nächsten Poll.", slotId);
            }

            try
            {
                await Task.Delay(pollDelay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ExecuteValidationTaskAsync(
        int slotId,
        RegisterNodeResponse reg,
        ClaimedRemoteValidationTaskDto task,
        long claimSentTimestamp,
        CancellationToken stoppingToken)
    {
        var taskSw = Stopwatch.StartNew();
        logger.LogInformation(
            "[Slot #{Slot}] Validierungsauftrag übernommen: Job {JobId} | Profil={Profile} | Gerät={Device} | Format={Format} ({Depth}-bit) | Lease={Lease}s",
            slotId, task.JobId, task.BlenderProfileKey, task.ComputeDevice, task.OutputFormat, task.ColorDepth, task.LeaseDurationSeconds);

        var effectiveSafetyMargin = task.SelfFenceSafetyMarginSeconds ?? reg.SelfFenceSafetyMarginSeconds;
        var effectiveHeartbeatInterval = task.HeartbeatIntervalSeconds ?? reg.HeartbeatIntervalSeconds;
        var leaseGuard = new ClientSideLeaseGuard(claimSentTimestamp, task.LeaseDurationSeconds, effectiveSafetyMargin);
        using var userCancelCts = new CancellationTokenSource();
        using var leaseLostCts = new CancellationTokenSource();
        using var heartbeatStopCts = new CancellationTokenSource();
        using var combinedWorkCts = CancellationTokenSource.CreateLinkedTokenSource(userCancelCts.Token, leaseLostCts.Token, stoppingToken);

        // If the claim response was delayed (e.g. slow package verification on controller),
        // confirm the newly issued lease with one immediate heartbeat BEFORE starting watchdog/execution!
        var (confirmed, updatedHeartbeatInterval) = await EnsureFreshLeaseAfterClaimAsync(
            isValidation: true,
            reg.NodeId,
            task.ValidationAttemptId,
            task.LeaseToken,
            task.LeaseDurationSeconds,
            effectiveSafetyMargin,
            effectiveHeartbeatInterval,
            leaseGuard,
            userCancelCts,
            stoppingToken);
        if (!confirmed)
        {
            return;
        }

        effectiveHeartbeatInterval = updatedHeartbeatInterval;

        var workDir = Path.Combine(Path.GetFullPath(_options.WorkDirectory), "val_" + task.ValidationAttemptId.ToString("N"));
        Directory.CreateDirectory(workDir);

        // Start heartbeat loop IMMEDIATELY after claim (covers download, extraction, validation, and complete!)
        var heartbeatLoop = RunAttemptHeartbeatLoopAsync(
            isValidation: true,
            reg.NodeId,
            task.ValidationAttemptId,
            task.LeaseToken,
            effectiveHeartbeatInterval,
            leaseGuard,
            userCancelCts,
            leaseLostCts,
            heartbeatStopCts.Token);

        try
        {
            var profile = await profileResolver.GetProfileAsync(task.BlenderProfileKey, forceRefresh: false, combinedWorkCts.Token);
            if (profile is null || !profile.IsAvailable)
            {
                await CompleteValidationWithRetryAsync(
                    task.ValidationAttemptId,
                    new CompleteRemoteValidationRequest(
                        task.LeaseToken,
                        task.ScenePackageSha256,
                        IsValid: false,
                        WasCancelled: false,
                        WasHostShutdown: false,
                        null, null, null, null, null, null, null,
                        $"Blender-Profil '{task.BlenderProfileKey}' auf Node '{reg.Name}' nicht verfügbar."),
                    leaseGuard,
                    CancellationToken.None);
                return;
            }

            var pkgType = Enum.Parse<ScenePackageType>(task.ScenePackageType, ignoreCase: true);
            using var materialized = await sceneCache.EnsureAndMaterializeAsync(
                pkgType,
                task.ScenePackageSha256,
                task.SceneEntryRelativePath,
                workDir,
                (destFile, ct) => DownloadSceneWithProgressLogAsync(slotId, task.JobId, destFile, ct),
                combinedWorkCts.Token);

            RenderOverridesDto? overrides = null;
            if (!string.IsNullOrWhiteSpace(task.RequestedOverridesJson))
            {
                overrides = JsonSerializer.Deserialize<RenderOverridesDto>(task.RequestedOverridesJson);
            }

            logger.LogInformation("[Slot #{Slot}] Starte Blender-Szenenprüfung ({Profile}, {Scene})...", slotId, profile.DetectedVersion ?? profile.Key, Path.GetFileName(materialized.SceneFileAbsolutePath));
            var validation = await executor.ValidateSceneAsync(
                new BlenderValidationRequest(
                    task.JobId,
                    profile.ExecutablePath,
                    materialized.SceneFileAbsolutePath,
                    workDir,
                    EnumParsers.ParseComputeDevice(task.ComputeDevice),
                    EnumParsers.ParseOutputFormat(task.OutputFormat),
                    task.ColorDepth,
                    overrides),
                combinedWorkCts.Token);

            if (leaseLostCts.IsCancellationRequested)
            {
                return;
            }

            if (validation.IsValid)
            {
                logger.LogInformation(
                    "[Slot #{Slot}] Validierung erfolgreich in {Sec:F1} s (Blender={Ver}, Backend={Backend}, Auflösung={W}x{H}). Sende Ergebnis an Controller...",
                    slotId, taskSw.Elapsed.TotalSeconds, validation.DetectedVersion ?? profile.DetectedVersion, validation.ResolvedBackend, validation.SceneWidth, validation.SceneHeight);
            }
            else
            {
                logger.LogWarning(
                    "[Slot #{Slot}] Validierung fehlgeschlagen nach {Sec:F1} s: {Err}",
                    slotId, taskSw.Elapsed.TotalSeconds, validation.ErrorMessage);
            }

            await CompleteValidationWithRetryAsync(
                task.ValidationAttemptId,
                new CompleteRemoteValidationRequest(
                    task.LeaseToken,
                    task.ScenePackageSha256,
                    validation.IsValid,
                    WasCancelled: userCancelCts.IsCancellationRequested,
                    WasHostShutdown: false,
                    validation.DetectedVersion ?? profile.DetectedVersion,
                    validation.ResolvedBackend,
                    validation.FallbackReason,
                    validation.EffectiveSettingsJson,
                    validation.SceneWidth,
                    validation.SceneHeight,
                    validation.MissingAssets,
                    validation.ErrorMessage),
                leaseGuard,
                CancellationToken.None);
        }
        catch (OperationCanceledException) when (leaseLostCts.IsCancellationRequested)
        {
            logger.LogWarning("Validierung {ValidationAttemptId} wegen Lease-Verlust abgebrochen (Self-Fence).", task.ValidationAttemptId);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested && !userCancelCts.IsCancellationRequested)
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await client.CompleteValidationAttemptAsync(
                    task.ValidationAttemptId,
                    new CompleteRemoteValidationRequest(
                        task.LeaseToken, task.ScenePackageSha256, false, false, WasHostShutdown: true,
                        null, null, null, null, null, null, null, "Node-Dienst wird beendet."),
                    shutdownCts.Token);
            }
            catch { }
        }
        catch (OperationCanceledException) when (userCancelCts.IsCancellationRequested)
        {
            await CompleteValidationWithRetryAsync(
                task.ValidationAttemptId,
                new CompleteRemoteValidationRequest(
                    task.LeaseToken, task.ScenePackageSha256, false, WasCancelled: true, false,
                    null, null, null, null, null, null, null, "Validierung abgebrochen."),
                leaseGuard,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Remote-Validierung {ValidationAttemptId} fehlgeschlagen.", task.ValidationAttemptId);
            if (!leaseLostCts.IsCancellationRequested)
            {
                await CompleteValidationWithRetryAsync(
                    task.ValidationAttemptId,
                    new CompleteRemoteValidationRequest(
                        task.LeaseToken, task.ScenePackageSha256, false, false, false,
                        null, null, null, null, null, null, null, ex.Message),
                    leaseGuard,
                    CancellationToken.None);
            }
        }
        finally
        {
            await heartbeatStopCts.CancelAsync();
            try { await heartbeatLoop; } catch { }
            TryDeleteDirectory(workDir);
        }
    }

    private async Task ExecuteRenderTaskAsync(
        int slotId,
        RegisterNodeResponse reg,
        ClaimedRemoteRenderTaskDto task,
        long claimSentTimestamp,
        CancellationToken stoppingToken)
    {
        var taskSw = Stopwatch.StartNew();
        var frameListText = string.Join(", ", task.PendingFrames);
        logger.LogInformation(
            "[Slot #{Slot}] Render-Task übernommen: '{JobName}' | Frames [{Frames}] | Profil={Profile} | Format={Format} ({Depth}-bit) | Lease={Lease}s",
            slotId, task.JobName, frameListText, task.BlenderProfileKey, task.OutputFormat, task.ColorDepth, task.LeaseDurationSeconds);

        var effectiveSafetyMargin = task.SelfFenceSafetyMarginSeconds ?? reg.SelfFenceSafetyMarginSeconds;
        var effectiveHeartbeatInterval = task.HeartbeatIntervalSeconds ?? reg.HeartbeatIntervalSeconds;
        var leaseGuard = new ClientSideLeaseGuard(claimSentTimestamp, task.LeaseDurationSeconds, effectiveSafetyMargin);
        using var userCancelCts = new CancellationTokenSource();
        using var leaseLostCts = new CancellationTokenSource();
        using var heartbeatStopCts = new CancellationTokenSource();
        using var combinedWorkCts = CancellationTokenSource.CreateLinkedTokenSource(userCancelCts.Token, leaseLostCts.Token, stoppingToken);

        // If the claim response was delayed (e.g. slow package verification on controller),
        // confirm the newly issued lease with one immediate heartbeat BEFORE starting watchdog/execution!
        var (confirmed, updatedHeartbeatInterval) = await EnsureFreshLeaseAfterClaimAsync(
            isValidation: false,
            reg.NodeId,
            task.AttemptId,
            task.LeaseToken,
            task.LeaseDurationSeconds,
            effectiveSafetyMargin,
            effectiveHeartbeatInterval,
            leaseGuard,
            userCancelCts,
            stoppingToken);
        if (!confirmed)
        {
            return;
        }

        effectiveHeartbeatInterval = updatedHeartbeatInterval;

        var workDir = Path.Combine(Path.GetFullPath(_options.WorkDirectory), "att_" + task.AttemptId.ToString("N"));
        Directory.CreateDirectory(workDir);
        var logFilePath = Path.Combine(workDir, "attempt.log");
        progressCollector.GetOrCreate(task.AttemptId, task.JobName);

        // Start heartbeat loop IMMEDIATELY after claim (protects long scene downloads, extraction, rendering, and frame uploads!)
        var heartbeatLoop = RunAttemptHeartbeatLoopAsync(
            isValidation: false,
            reg.NodeId,
            task.AttemptId,
            task.LeaseToken,
            effectiveHeartbeatInterval,
            leaseGuard,
            userCancelCts,
            leaseLostCts,
            heartbeatStopCts.Token);

        try
        {
            var profile = await profileResolver.GetProfileAsync(task.BlenderProfileKey, forceRefresh: false, combinedWorkCts.Token);
            if (profile is null || !profile.IsAvailable)
            {
                await CompleteRenderWithRetryAsync(
                    task.AttemptId,
                    new CompleteRemoteAttemptRequest(
                        task.LeaseToken, false, false, false, IsTransientFailure: true, null, null, null,
                        $"Blender-Profil '{task.BlenderProfileKey}' auf Node '{reg.Name}' nicht verfügbar.", null),
                    leaseGuard,
                    CancellationToken.None);
                return;
            }

            var pkgType = Enum.Parse<ScenePackageType>(task.ScenePackageType, ignoreCase: true);
            using var materialized = await sceneCache.EnsureAndMaterializeAsync(
                pkgType,
                task.ScenePackageSha256,
                task.SceneEntryRelativePath,
                workDir,
                (destFile, ct) => DownloadSceneWithProgressLogAsync(slotId, task.JobId, destFile, ct),
                combinedWorkCts.Token);

            var computePref = EnumParsers.ParseComputeDevice(task.ComputeDevice);
            var backendPolicy = EnumParsers.ParseBackendConsistencyPolicy(task.BackendConsistencyPolicy);
            var effectiveBackend = BackendResolutionHelper.ResolveEffectiveBackendForNode(
                profile.AvailableBackends,
                computePref,
                task.ResolvedBackend,
                backendPolicy);

            logger.LogInformation(
                "[Slot #{Slot}] Starte Blender {Ver} (Backend={Backend}) für '{JobName}' | Frames [{Frames}]...",
                slotId, profile.DetectedVersion ?? profile.Key, effectiveBackend, task.JobName, frameListText);

            var localClaimed = new ClaimedRenderTask(
                task.JobId,
                task.TaskId,
                task.AttemptId,
                task.JobName,
                task.BlenderProfileKey,
                task.ExpectedBlenderVersion,
                computePref,
                effectiveBackend,
                EnumParsers.ParseOutputFormat(task.OutputFormat),
                task.ColorDepth,
                task.RequestedOverridesJson,
                workDir,
                task.SceneEntryRelativePath,
                task.PendingFrames,
                task.TotalJobFrames,
                task.AlreadyPublishedJobFrames,
                task.ExpectedWidth,
                task.ExpectedHeight,
                backendPolicy);

            using var abortBlenderCts = CancellationTokenSource.CreateLinkedTokenSource(userCancelCts.Token, leaseLostCts.Token);

            var execResult = await executor.ExecuteTaskAsync(
                new RenderExecutionRequest(localClaimed, profile.ExecutablePath, materialized.SceneFileAbsolutePath, workDir, logFilePath),
                async (frameNumber, sourceFilePath, previewSourcePath, ct) =>
                {
                    if (leaseLostCts.IsCancellationRequested || leaseGuard.IsExpired())
                    {
                        return false;
                    }

                    return await UploadFrameWithRetryAsync(
                        task.AttemptId,
                        frameNumber,
                        task.LeaseToken,
                        sourceFilePath,
                        previewSourcePath,
                        leaseGuard,
                        leaseLostCts,
                        ct);
                },
                abortBlenderCts.Token,
                stoppingToken);

            if (leaseLostCts.IsCancellationRequested)
            {
                logger.LogWarning("Attempt {AttemptId} wegen Lease-Verlust lokal abgebrochen (Self-Fence).", task.AttemptId);
                return;
            }

            string? logContent = null;
            if (File.Exists(logFilePath))
            {
                try { logContent = await File.ReadAllTextAsync(logFilePath, CancellationToken.None); } catch { }
            }

            await CompleteRenderWithRetryAsync(
                task.AttemptId,
                new CompleteRemoteAttemptRequest(
                    task.LeaseToken,
                    execResult.Succeeded,
                    execResult.WasCancelled && userCancelCts.IsCancellationRequested,
                    execResult.WasHostShutdown || (stoppingToken.IsCancellationRequested && !userCancelCts.IsCancellationRequested),
                    execResult.IsTransientFailure,
                    execResult.ExitCode,
                    execResult.DeviceInfoJson,
                    execResult.EffectiveSettingsJson,
                    execResult.ErrorMessage,
                    logContent),
                leaseGuard,
                CancellationToken.None);

            if (execResult.Succeeded)
            {
                logger.LogInformation(
                    "[Slot #{Slot}] Render-Task '{JobName}' (Frames [{Frames}]) erfolgreich abgeschlossen in {Dur} (ExitCode={Exit}).",
                    slotId, task.JobName, frameListText, FormatElapsed(taskSw.Elapsed), execResult.ExitCode);
            }
            else if (execResult.WasCancelled && userCancelCts.IsCancellationRequested)
            {
                logger.LogInformation(
                    "[Slot #{Slot}] Render-Task '{JobName}' nach {Dur} auf Benutzerwunsch abgebrochen.",
                    slotId, task.JobName, FormatElapsed(taskSw.Elapsed));
            }
            else
            {
                logger.LogWarning(
                    "[Slot #{Slot}] Render-Task '{JobName}' nach {Dur} fehlgeschlagen (ExitCode={Exit}): {Err}",
                    slotId, task.JobName, FormatElapsed(taskSw.Elapsed), execResult.ExitCode, execResult.ErrorMessage);
            }
        }
        catch (OperationCanceledException) when (leaseLostCts.IsCancellationRequested)
        {
            logger.LogWarning("Attempt {AttemptId} nach Lease-Verlust beendet (Self-Fence).", task.AttemptId);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested && !userCancelCts.IsCancellationRequested)
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await client.CompleteRenderAttemptAsync(
                    task.AttemptId,
                    new CompleteRemoteAttemptRequest(
                        task.LeaseToken, false, false, WasHostShutdown: true, IsTransientFailure: true,
                        null, null, null, "Node-Dienst wird geordnet beendet.", null),
                    shutdownCts.Token);
            }
            catch { }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unerwarteter Fehler bei Remote-Render-Attempt {AttemptId}.", task.AttemptId);
            if (!leaseLostCts.IsCancellationRequested)
            {
                await CompleteRenderWithRetryAsync(
                    task.AttemptId,
                    new CompleteRemoteAttemptRequest(
                        task.LeaseToken, false, false, false, IsTransientFailure: false,
                        null, null, null, ex.Message, null),
                    leaseGuard,
                    CancellationToken.None);
            }
        }
        finally
        {
            await heartbeatStopCts.CancelAsync();
            try { await heartbeatLoop; } catch { }
            progressCollector.Remove(task.AttemptId);
            TryDeleteDirectory(workDir);
        }
    }

    public static TimeSpan ComputeNextHeartbeatDelay(TimeSpan remaining, TimeSpan safeLifetime, TimeSpan configuredInterval)
    {
        if (remaining <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        // Clamp the effective heartbeat cadence to at most half the safe lease window so tight timings
        // (e.g., Lease=6s, Margin=2s -> Safe=4s, Heartbeat=3s) always schedule well before self-fence.
        var minInterval = TimeSpan.FromMilliseconds(250);
        var safeHalf = TimeSpan.FromTicks(Math.Max(minInterval.Ticks, safeLifetime.Ticks / 2));
        var effectiveInterval = configuredInterval < safeHalf ? configuredInterval : safeHalf;
        if (effectiveInterval < minInterval)
        {
            effectiveInterval = minInterval;
        }

        // Leave enough headroom for the HTTP heartbeat roundtrip itself BEFORE the watchdog triggers.
        var oneSecond = TimeSpan.FromSeconds(1);
        var roundtripReserve = TimeSpan.FromTicks(Math.Max(
            Math.Min(oneSecond.Ticks, safeHalf.Ticks),
            safeLifetime.Ticks / 3));

        var maxSafeDelay = remaining - roundtripReserve;
        if (maxSafeDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return maxSafeDelay < effectiveInterval ? maxSafeDelay : effectiveInterval;
    }

    private async Task<(bool Confirmed, int EffectiveHeartbeatIntervalSeconds)> EnsureFreshLeaseAfterClaimAsync(
        bool isValidation,
        Guid nodeId,
        Guid attemptId,
        Guid leaseToken,
        int leaseDurationSeconds,
        int safetyMarginSeconds,
        int heartbeatIntervalSeconds,
        ClientSideLeaseGuard leaseGuard,
        CancellationTokenSource userCancelCts,
        CancellationToken stoppingToken)
    {
        var safeWindowSeconds = leaseDurationSeconds - Math.Max(1, safetyMarginSeconds);
        if (safeWindowSeconds < 2 || heartbeatIntervalSeconds >= safeWindowSeconds)
        {
            logger.LogWarning(
                "Knappe oder ungünstige Lease-Konfiguration vom Controller erkannt (Lease={Lease}s, SafetyMargin={Margin}s, Heartbeat={Hb}s) – Heartbeat-Planung wird dynamisch an die Restlaufzeit angepasst.",
                leaseDurationSeconds, safetyMarginSeconds, heartbeatIntervalSeconds);
        }

        var configuredInterval = TimeSpan.FromSeconds(Math.Max(1, heartbeatIntervalSeconds));
        var nextDelay = ComputeNextHeartbeatDelay(leaseGuard.Remaining(), leaseGuard.SafeLifetime, configuredInterval);

        // If the remaining safe lease window still has room for at least one scheduled heartbeat
        // with full roundtrip reserve, let the heartbeat loop handle it dynamically right on time.
        if (!leaseGuard.IsExpired() && nextDelay > TimeSpan.Zero)
        {
            return (true, heartbeatIntervalSeconds);
        }

        using var confirmCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        confirmCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(2, leaseDurationSeconds)));

        try
        {
            var req = new AttemptHeartbeatRequest(leaseToken, Phase: isValidation ? "ValidationClaimConfirmed" : "RenderClaimConfirmed");
            var (resp, sentTs) = isValidation
                ? await client.HeartbeatValidationAttemptAsync(nodeId, attemptId, req, confirmCts.Token)
                : await client.HeartbeatRenderAttemptAsync(nodeId, attemptId, req, confirmCts.Token);

            var grantedLease = resp.LeaseExpiresAtUtc - resp.ServerUtcNow;
            leaseGuard.ConfirmRenewal(sentTs, grantedLease, resp.SelfFenceSafetyMarginSeconds);
            var effectiveHb = resp.HeartbeatIntervalSeconds is > 0 ? resp.HeartbeatIntervalSeconds.Value : heartbeatIntervalSeconds;
            if (resp.ShouldCancel)
            {
                await userCancelCts.CancelAsync();
            }

            return (!leaseGuard.IsExpired(), effectiveHb);
        }
        catch (LeaseExpiredException ex)
        {
            logger.LogWarning("Initialer Bestätigungs-Heartbeat nach Claim für Attempt {AttemptId} mit 409 abgewiesen: {Msg}", attemptId, ex.Message);
            return (false, heartbeatIntervalSeconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Initialer Bestätigungs-Heartbeat nach Claim für Attempt {AttemptId} fehlgeschlagen.", attemptId);
            return (!leaseGuard.IsExpired(), heartbeatIntervalSeconds);
        }
    }

    private async Task RunAttemptHeartbeatLoopAsync(
        bool isValidation,
        Guid nodeId,
        Guid attemptId,
        Guid leaseToken,
        int heartbeatIntervalSeconds,
        ClientSideLeaseGuard leaseGuard,
        CancellationTokenSource userCancelCts,
        CancellationTokenSource leaseLostCts,
        CancellationToken loopStopToken)
    {
        using var combinedStopCts = CancellationTokenSource.CreateLinkedTokenSource(loopStopToken, leaseLostCts.Token);

        // Task A: Strictly independent in-memory lease watchdog (NEVER blocked by hung HTTP sockets!)
        var watchdogTask = Task.Run(async () =>
        {
            using var watchdogTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (!combinedStopCts.IsCancellationRequested)
            {
                if (leaseGuard.IsExpired())
                {
                    logger.LogWarning(
                        "Client-Side Lease Guard ausgelöst für Attempt {AttemptId}: keine erfolgreiche Heartbeat-Bestätigung innerhalb der Sicherheitsgrenze.",
                        attemptId);
                    await leaseLostCts.CancelAsync();
                    return;
                }

                try
                {
                    if (!await watchdogTimer.WaitForNextTickAsync(combinedStopCts.Token))
                    {
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, CancellationToken.None);

        // Task B: HTTP heartbeat sender where EVERY delay is planned from actual remaining safe lease time
        // and every HTTP request is bounded by the remaining safe lease duration
        var senderTask = Task.Run(async () =>
        {
            var interval = TimeSpan.FromSeconds(Math.Max(1, heartbeatIntervalSeconds));
            while (!combinedStopCts.IsCancellationRequested)
            {
                var remainingBeforeWait = leaseGuard.Remaining();
                if (remainingBeforeWait <= TimeSpan.Zero)
                {
                    await leaseLostCts.CancelAsync();
                    return;
                }

                var delay = ComputeNextHeartbeatDelay(remainingBeforeWait, leaseGuard.SafeLifetime, interval);
                if (delay > TimeSpan.Zero)
                {
                    try
                    {
                        await Task.Delay(delay, combinedStopCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }

                if (combinedStopCts.IsCancellationRequested || leaseGuard.IsExpired())
                {
                    return;
                }

                var remaining = leaseGuard.Remaining();
                if (remaining <= TimeSpan.Zero)
                {
                    await leaseLostCts.CancelAsync();
                    return;
                }

                using var perRequestCts = CancellationTokenSource.CreateLinkedTokenSource(combinedStopCts.Token);
                perRequestCts.CancelAfter(remaining);

                try
                {
                    var buf = !isValidation ? progressCollector.GetOrCreate(attemptId) : null;
                    var req = new AttemptHeartbeatRequest(
                        leaseToken,
                        Phase: isValidation ? "Validating" : "Rendering",
                        CurrentFrame: buf?.CurrentFrame,
                        CurrentSample: buf?.CurrentSample,
                        TotalSamples: buf?.TotalSamples,
                        LogLines: buf?.DrainLogLines());

                    var (resp, sentTs) = isValidation
                        ? await client.HeartbeatValidationAttemptAsync(nodeId, attemptId, req, perRequestCts.Token)
                        : await client.HeartbeatRenderAttemptAsync(nodeId, attemptId, req, perRequestCts.Token);

                    // Advance monotonic origin to the SEND timestamp AND adopt the actually granted lease duration
                    // and latest controller timing parameters (safety margin & heartbeat interval)!
                    var grantedLease = resp.LeaseExpiresAtUtc - resp.ServerUtcNow;
                    leaseGuard.ConfirmRenewal(sentTs, grantedLease, resp.SelfFenceSafetyMarginSeconds);
                    if (resp.HeartbeatIntervalSeconds is > 0)
                    {
                        interval = TimeSpan.FromSeconds(resp.HeartbeatIntervalSeconds.Value);
                    }

                    if (resp.ShouldCancel)
                    {
                        logger.LogInformation("Controller hat Abbruch für Attempt {AttemptId} angefordert ({Reason}).", attemptId, resp.CancelReason);
                        await userCancelCts.CancelAsync();
                    }
                }
                catch (LeaseExpiredException ex)
                {
                    logger.LogWarning("Controller hat Heartbeat für Attempt {AttemptId} mit 409 abgewiesen: {Msg}", attemptId, ex.Message);
                    await leaseLostCts.CancelAsync();
                    return;
                }
                catch (OperationCanceledException) when (combinedStopCts.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Heartbeat für Attempt {AttemptId} fehlgeschlagen oder Zeitlimit überschritten (Rest-Lease: {Rem:F1}s).", attemptId, leaseGuard.Remaining().TotalSeconds);
                    if (leaseGuard.IsExpired())
                    {
                        await leaseLostCts.CancelAsync();
                        return;
                    }

                    // Brief retry backoff while lease still has safe headroom
                    var retryDelay = TimeSpan.FromMilliseconds(Math.Min(1000, Math.Max(100, leaseGuard.Remaining().TotalMilliseconds / 2)));
                    try { await Task.Delay(retryDelay, combinedStopCts.Token); } catch (OperationCanceledException) { return; }
                }
            }
        }, CancellationToken.None);

        await Task.WhenAll(watchdogTask, senderTask);
    }

    private async Task<bool> UploadFrameWithRetryAsync(
        Guid attemptId,
        int frameNumber,
        Guid leaseToken,
        string sourceFilePath,
        string? previewSourcePath,
        ClientSideLeaseGuard leaseGuard,
        CancellationTokenSource leaseLostCts,
        CancellationToken ct)
    {
        var fileMb = File.Exists(sourceFilePath) ? new FileInfo(sourceFilePath).Length / (1024.0 * 1024.0) : 0.0;
        var hasPreview = !string.IsNullOrWhiteSpace(previewSourcePath) && File.Exists(previewSourcePath);
        logger.LogInformation(
            "[Upload] Übertrage Frame {Frame} an Controller ({Mb:F2} MB{Preview})...",
            frameNumber, fileMb, hasPreview ? " + PNG-Vorschau" : string.Empty);

        var uploadSw = Stopwatch.StartNew();
        var backoffSeconds = new[] { 1, 2, 5, 10 };
        for (var i = 0; i <= backoffSeconds.Length; i++)
        {
            if (leaseLostCts.IsCancellationRequested || leaseGuard.IsExpired())
            {
                return false;
            }

            try
            {
                await client.UploadFrameAsync(attemptId, frameNumber, leaseToken, sourceFilePath, previewSourcePath, ct);
                uploadSw.Stop();
                logger.LogInformation(
                    "[Upload] Frame {Frame} erfolgreich veröffentlicht ({Mb:F2} MB in {Sec:F1} s).",
                    frameNumber, fileMb, uploadSw.Elapsed.TotalSeconds);
                return true;
            }
            catch (LeaseExpiredException)
            {
                await leaseLostCts.CancelAsync();
                return false;
            }
            catch (HttpRequestException ex) when (i < backoffSeconds.Length && !leaseGuard.IsExpired())
            {
                logger.LogWarning(ex, "Frame {Frame} Upload fehlgeschlagen (Versuch {Try}); erneuter Versuch in {Sec}s.", frameNumber, i + 1, backoffSeconds[i]);
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds[i]), ct);
            }
        }

        return false;
    }

    private async Task CompleteRenderWithRetryAsync(
        Guid attemptId,
        CompleteRemoteAttemptRequest request,
        ClientSideLeaseGuard leaseGuard,
        CancellationToken ct)
    {
        var backoff = new[] { 1, 2, 5 };
        for (var i = 0; i <= backoff.Length; i++)
        {
            try
            {
                await client.CompleteRenderAttemptAsync(attemptId, request, ct);
                return;
            }
            catch (LeaseExpiredException)
            {
                return;
            }
            catch (Exception ex) when (i < backoff.Length && !leaseGuard.IsExpired())
            {
                logger.LogWarning(ex, "Complete für Attempt {AttemptId} fehlgeschlagen; erneuter Versuch in {Sec}s.", attemptId, backoff[i]);
                await Task.Delay(TimeSpan.FromSeconds(backoff[i]), ct);
            }
        }
    }

    private async Task CompleteValidationWithRetryAsync(
        Guid validationAttemptId,
        CompleteRemoteValidationRequest request,
        ClientSideLeaseGuard leaseGuard,
        CancellationToken ct)
    {
        var backoff = new[] { 1, 2, 5 };
        for (var i = 0; i <= backoff.Length; i++)
        {
            try
            {
                await client.CompleteValidationAttemptAsync(validationAttemptId, request, ct);
                return;
            }
            catch (LeaseExpiredException)
            {
                return;
            }
            catch (Exception ex) when (i < backoff.Length && !leaseGuard.IsExpired())
            {
                logger.LogWarning(ex, "Complete für Validation {Id} fehlgeschlagen; erneuter Versuch in {Sec}s.", validationAttemptId, backoff[i]);
                await Task.Delay(TimeSpan.FromSeconds(backoff[i]), ct);
            }
        }
    }

    private async Task DownloadSceneWithProgressLogAsync(int slotId, Guid jobId, string destinationFilePath, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var lastLogTs = Stopwatch.GetTimestamp();
        long finalBytes = 0;

        await client.DownloadScenePackageAsync(jobId, destinationFilePath, ct, (downloaded, total) =>
        {
            finalBytes = downloaded;
            var nowTs = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(lastLogTs, nowTs) >= TimeSpan.FromSeconds(5))
            {
                lastLogTs = nowTs;
                var dlMb = downloaded / (1024.0 * 1024.0);
                var speedMbS = sw.Elapsed.TotalSeconds > 0.1 ? dlMb / sw.Elapsed.TotalSeconds : 0.0;
                if (total is > 0)
                {
                    var totalMb = total.Value / (1024.0 * 1024.0);
                    var pct = Math.Clamp(downloaded * 100.0 / total.Value, 0.0, 100.0);
                    logger.LogInformation(
                        "[Slot #{Slot}] Download: {Dl:F1} / {Total:F1} MB ({Pct:0.0} %, {Speed:F1} MB/s)",
                        slotId, dlMb, totalMb, pct, speedMbS);
                }
                else
                {
                    logger.LogInformation(
                        "[Slot #{Slot}] Download: {Dl:F1} MB ({Speed:F1} MB/s)",
                        slotId, dlMb, speedMbS);
                }
            }
        });

        sw.Stop();
        var totalDlMb = finalBytes / (1024.0 * 1024.0);
        var avgSpeed = sw.Elapsed.TotalSeconds > 0.05 ? totalDlMb / sw.Elapsed.TotalSeconds : totalDlMb;
        logger.LogInformation(
            "[Slot #{Slot}] Download abgeschlossen: {Mb:F1} MB in {Sec:F1} s ({Speed:F1} MB/s).",
            slotId, totalDlMb, sw.Elapsed.TotalSeconds, avgSpeed);
    }

    private static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1)
        {
            return $"{(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m {elapsed.Seconds:D2}s";
        }

        if (elapsed.TotalMinutes >= 1)
        {
            return $"{elapsed.Minutes}m {elapsed.Seconds:D2}s";
        }

        return $"{elapsed.TotalSeconds:F1}s";
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch { }
    }
}
