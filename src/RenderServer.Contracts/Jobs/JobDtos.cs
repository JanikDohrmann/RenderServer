namespace RenderServer.Contracts.Jobs;

public sealed record RenderOverridesDto(
    int? Samples = null,
    bool? UseDenoising = null,
    int? ResolutionX = null,
    int? ResolutionY = null,
    int? ResolutionPercentage = null);

public sealed record CreateJobRequest(
    string Name,
    int Priority = 0,
    string? BlenderProfileKey = null,
    string ComputeDevice = "Auto",
    int FrameStart = 1,
    int FrameEnd = 1,
    int FrameStep = 1,
    int ChunkSize = 10,
    string OutputFormat = "PNG",
    int? ColorDepth = null,
    RenderOverridesDto? Overrides = null,
    string BlenderVersionMatchPolicy = "Exact",
    string BackendConsistencyPolicy = "StrictSameBackend");

public sealed record EnqueueJobRequest(string? EntryBlend = null);

public sealed record UpdateJobPriorityRequest(int Priority);

public sealed record RetryJobRequest(IReadOnlyList<Guid>? TaskIds = null);

public sealed record UploadSceneResponse(
    Guid JobId,
    string PackageType,
    long UploadedBytes,
    string? SelectedEntryBlend,
    IReadOnlyList<string> SceneCandidates);

public sealed record ActiveAttemptSummaryDto(
    Guid TaskId,
    Guid AttemptId,
    int TaskSequenceNumber,
    string WorkerName,
    bool IsRemote,
    int? CurrentFrame,
    IReadOnlyList<int> FrameNumbers,
    DateTime StartedAtUtc,
    int? CurrentSample = null,
    int? TotalSamples = null);

public sealed record JobSummaryDto(
    Guid Id,
    string Name,
    string Status,
    int Priority,
    string BlenderProfileKey,
    string? BlenderVersion,
    string ComputeDevice,
    string? ResolvedBackend,
    int FrameStart,
    int FrameEnd,
    int FrameStep,
    int TotalFrames,
    int CompletedFrames,
    double ProgressPercent,
    double? EstimatedRemainingSeconds,
    string OutputFormat,
    int ColorDepth,
    DateTime CreatedAtUtc,
    DateTime? QueuedAtUtc,
    DateTime? StartedAtUtc,
    DateTime? CompletedAtUtc,
    string? ErrorMessage,
    IReadOnlyList<ActiveAttemptSummaryDto>? ActiveAttempts = null);

public sealed record RenderAttemptDto(
    Guid Id,
    string Status,
    string BlenderVersion,
    string? DeviceInfoJson,
    DateTime StartedAtUtc,
    DateTime? LastProgressAtUtc,
    DateTime? EndedAtUtc,
    int? ExitCode,
    string? ErrorMessage,
    Guid? NodeId = null,
    string? NodeName = null);

public sealed record RenderTaskDto(
    Guid Id,
    int SequenceNumber,
    IReadOnlyList<int> FrameNumbers,
    string Status,
    Guid? ActiveAttemptId,
    int RetryCount,
    int? CurrentFrame,
    double ProgressPercent,
    DateTime? StartedAtUtc,
    DateTime? CompletedAtUtc,
    string? ErrorMessage,
    IReadOnlyList<RenderAttemptDto> Attempts,
    int LeaseRecoveryCount = 0);

public sealed record JobEventDto(
    Guid Id,
    string Status,
    DateTime CreatedAtUtc,
    string? Reason);

public sealed record JobArtifactDto(
    Guid Id,
    Guid AttemptId,
    int FrameNumber,
    string FileName,
    string ContentType,
    long SizeBytes,
    string Sha256,
    int Width,
    int Height,
    string PreviewStatus,
    bool HasPreview,
    string? PreviewError,
    DateTime CreatedAtUtc,
    string IntegrityStatus = "Valid",
    string? IntegrityError = null);

public sealed record JobDetailDto(
    JobSummaryDto Summary,
    int ChunkSize,
    string ScenePackageType,
    string? SceneEntryRelativePath,
    IReadOnlyList<string> SceneCandidates,
    long UploadedBytes,
    string? DeviceFallbackReason,
    string? RequestedOverridesJson,
    string? EffectiveSettingsJson,
    IReadOnlyList<string> MissingAssets,
    bool HasPartialResults,
    IReadOnlyList<RenderTaskDto> Tasks,
    IReadOnlyList<JobEventDto> Events,
    IReadOnlyList<JobArtifactDto> Artifacts);

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int TotalCount,
    int Page,
    int PageSize);
