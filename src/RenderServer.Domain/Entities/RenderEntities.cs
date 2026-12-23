using System.Text.Json;
using RenderServer.Domain.Enums;
using RenderServer.Domain.Planning;

namespace RenderServer.Domain.Entities;

public sealed class RenderJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public RenderJobStatus Status { get; set; } = RenderJobStatus.Draft;
    public int Priority { get; set; }
    public string BlenderProfileKey { get; set; } = string.Empty;
    public string? BlenderVersion { get; set; }
    public ComputeDevicePreference ComputeDevice { get; set; } = ComputeDevicePreference.Auto;
    public string? ResolvedBackend { get; set; }
    public string? DeviceFallbackReason { get; set; }

    public int FrameStart { get; set; } = 1;
    public int FrameEnd { get; set; } = 1;
    public int FrameStep { get; set; } = 1;
    public int ChunkSize { get; set; } = 10;
    public RenderOutputFormat OutputFormat { get; set; } = RenderOutputFormat.Png;
    public int ColorDepth { get; set; } = 8;

    public string? RequestedOverridesJson { get; set; }
    public string? EffectiveSettingsJson { get; set; }
    public int? ExpectedWidth { get; set; }
    public int? ExpectedHeight { get; set; }

    public ScenePackageType ScenePackageType { get; set; } = ScenePackageType.None;
    public int SceneRevision { get; set; }
    public string? ScenePackageRelativePath { get; set; }
    public string? ScenePackageSha256 { get; set; }
    public long ScenePackageSizeBytes { get; set; }
    public string? SceneEntryRelativePath { get; set; }
    public string? SceneCandidatesJson { get; set; }
    public string StorageDirectory { get; set; } = string.Empty;
    public long UploadedBytes { get; set; }

    public Guid? ActiveValidationAttemptId { get; set; }
    public DateTime? ValidationQueuedAtUtc { get; set; }
    public int ValidationLeaseRecoveryCount { get; set; }
    public BlenderVersionMatchPolicy BlenderVersionMatchPolicy { get; set; } = BlenderVersionMatchPolicy.Exact;
    public BackendConsistencyPolicy BackendConsistencyPolicy { get; set; } = BackendConsistencyPolicy.StrictSameBackend;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? QueuedAtUtc { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }

    public string? ErrorMessage { get; set; }
    public string? MissingAssetsJson { get; set; }

    public List<RenderTask> Tasks { get; set; } = [];
    public List<RenderValidationAttempt> ValidationAttempts { get; set; } = [];
    public List<JobArtifact> Artifacts { get; set; } = [];
    public List<JobEvent> Events { get; set; } = [];

    public bool CanUpload => Status == RenderJobStatus.Draft;
    public bool CanEnqueue => Status == RenderJobStatus.Draft && ScenePackageType != ScenePackageType.None;
    public bool CanCancel => Status is RenderJobStatus.Validating or RenderJobStatus.Queued or RenderJobStatus.Running;
    public bool CanRetry => Status is RenderJobStatus.Failed or RenderJobStatus.Running or RenderJobStatus.Queued;
    public bool CanDelete => Status is RenderJobStatus.Draft or RenderJobStatus.Completed or RenderJobStatus.Failed or RenderJobStatus.Cancelled;

    public int TotalRequestedFrameCount =>
        FrameEnd >= FrameStart && FrameStep >= 1
            ? (int)(((long)(FrameEnd - FrameStart) / FrameStep) + 1)
            : 0;

    public IReadOnlyList<string> GetSceneCandidates()
    {
        if (string.IsNullOrWhiteSpace(SceneCandidatesJson))
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<string>>(SceneCandidatesJson) ?? [];
    }

    public IReadOnlyList<string> GetMissingAssets()
    {
        if (string.IsNullOrWhiteSpace(MissingAssetsJson))
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<string>>(MissingAssetsJson) ?? [];
    }

    public JobEvent RecordStatusChange(RenderJobStatus newStatus, string? reason, DateTime utcNow)
    {
        Status = newStatus;
        var ev = new JobEvent
        {
            Id = Guid.NewGuid(),
            JobId = Id,
            Status = newStatus,
            CreatedAtUtc = utcNow,
            Reason = reason
        };
        Events.Add(ev);
        return ev;
    }

    public RenderJobStatus EvaluateStatusFromTasks(int uniquePublishedArtifactCount)
    {
        if (Status == RenderJobStatus.Cancelling)
        {
            return Tasks.Any(t => t.Status is RenderTaskStatus.Running or RenderTaskStatus.Queued)
                ? RenderJobStatus.Cancelling
                : RenderJobStatus.Cancelled;
        }

        if (Status == RenderJobStatus.Cancelled)
        {
            return RenderJobStatus.Cancelled;
        }

        if (Tasks.Count == 0)
        {
            return Status;
        }

        if (Tasks.Any(t => t.Status == RenderTaskStatus.Running))
        {
            return RenderJobStatus.Running;
        }

        if (Tasks.Any(t => t.Status == RenderTaskStatus.Queued))
        {
            return RenderJobStatus.Queued;
        }

        if (Tasks.Any(t => t.Status == RenderTaskStatus.Failed))
        {
            return RenderJobStatus.Failed;
        }

        if (Tasks.All(t => t.Status == RenderTaskStatus.Completed) &&
            uniquePublishedArtifactCount >= TotalRequestedFrameCount)
        {
            return RenderJobStatus.Completed;
        }

        return RenderJobStatus.Failed;
    }
}

public sealed class RenderTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JobId { get; set; }
    public int SequenceNumber { get; set; }
    public string FrameNumbersJson { get; set; } = "[]";
    public RenderTaskStatus Status { get; set; } = RenderTaskStatus.Queued;
    public Guid? ActiveAttemptId { get; set; }
    public int RetryCount { get; set; }
    public int LeaseRecoveryCount { get; set; }
    public int? CurrentFrame { get; set; }
    public double ProgressPercent { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public string? ErrorMessage { get; set; }

    public RenderJob? Job { get; set; }
    public List<RenderAttempt> Attempts { get; set; } = [];

    public IReadOnlyList<int> GetFrameNumbers()
        => JsonSerializer.Deserialize<List<int>>(FrameNumbersJson) ?? [];
}

public sealed class RenderAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public Guid? NodeId { get; set; }
    public string? NodeNameSnapshot { get; set; }
    public Guid LeaseToken { get; set; } = Guid.NewGuid();
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public DateTime? LastHeartbeatAtUtc { get; set; }
    public RenderAttemptStatus Status { get; set; } = RenderAttemptStatus.Running;
    public string BlenderVersion { get; set; } = string.Empty;
    public string? DeviceInfoJson { get; set; }
    public string? EffectiveSettingsJson { get; set; }
    public string LogFilePath { get; set; } = string.Empty;
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastProgressAtUtc { get; set; }
    public DateTime? EndedAtUtc { get; set; }
    public int? ExitCode { get; set; }
    public string? ErrorMessage { get; set; }

    public RenderTask? Task { get; set; }
    public RenderNode? Node { get; set; }
    public List<JobArtifact> Artifacts { get; set; } = [];
}

public sealed class RenderNode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string OperatingSystem { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = string.Empty;
    public NodeConnectivity Connectivity { get; set; } = NodeConnectivity.Offline;
    public NodeSchedulingMode SchedulingMode { get; set; } = NodeSchedulingMode.Enabled;
    public int MaxConcurrentTasks { get; set; } = 1;
    public string CapabilitiesJson { get; set; } = "{}";
    public string TagsJson { get; set; } = "[]";
    public string TokenId { get; set; } = string.Empty;
    public DateTime RegisteredAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastHeartbeatAtUtc { get; set; } = DateTime.UtcNow;
    public string? DrainReason { get; set; }
    public string? ScheduleJson { get; set; }

    public List<RenderAttempt> RenderAttempts { get; set; } = [];
    public List<RenderValidationAttempt> ValidationAttempts { get; set; } = [];
}

public sealed class LocalWorkerSettings
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;
    public NodeSchedulingMode SchedulingMode { get; set; } = NodeSchedulingMode.Enabled;
    public string? DrainReason { get; set; }
    public string? ScheduleJson { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class RenderValidationAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JobId { get; set; }
    public int SceneRevision { get; set; }
    public string ScenePackageSha256 { get; set; } = string.Empty;
    public Guid? NodeId { get; set; }
    public string? NodeNameSnapshot { get; set; }
    public Guid LeaseToken { get; set; } = Guid.NewGuid();
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public DateTime? LastHeartbeatAtUtc { get; set; }
    public RenderAttemptStatus Status { get; set; } = RenderAttemptStatus.Running;
    public string? DetectedBlenderVersion { get; set; }
    public string? ResolvedBackend { get; set; }
    public string? FallbackReason { get; set; }
    public int? SceneWidth { get; set; }
    public int? SceneHeight { get; set; }
    public string? EffectiveSettingsJson { get; set; }
    public string? MissingAssetsJson { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAtUtc { get; set; }

    public RenderJob? Job { get; set; }
    public RenderNode? Node { get; set; }
}

public sealed class JobArtifact
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JobId { get; set; }
    public Guid AttemptId { get; set; }
    public int FrameNumber { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string ContentType { get; set; } = "image/png";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public ArtifactPreviewStatus PreviewStatus { get; set; } = ArtifactPreviewStatus.Pending;
    public string? PreviewRelativePath { get; set; }
    public string? PreviewError { get; set; }
    public ArtifactIntegrityStatus IntegrityStatus { get; set; } = ArtifactIntegrityStatus.Valid;
    public string? IntegrityError { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public RenderJob? Job { get; set; }
    public RenderAttempt? Attempt { get; set; }
}

public sealed class JobEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JobId { get; set; }
    public RenderJobStatus Status { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public string? Reason { get; set; }

    public RenderJob? Job { get; set; }
}
