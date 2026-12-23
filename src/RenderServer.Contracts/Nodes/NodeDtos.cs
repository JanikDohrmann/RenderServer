using RenderServer.Contracts.System;

namespace RenderServer.Contracts.Nodes;

public sealed record NodeProfileCapabilityDto(
    string Key,
    string DisplayName,
    string? DetectedVersion,
    IReadOnlyList<string> AvailableBackends,
    IReadOnlyList<BlenderDeviceDto> Devices);

public sealed record NodeCapabilitiesDto(
    IReadOnlyList<NodeProfileCapabilityDto> Profiles,
    IReadOnlyList<string> Tags,
    long? TotalMemoryBytes = null,
    int? ProcessorCount = null);

public sealed record RegisterNodeRequest(
    string Name,
    string HostName,
    string OperatingSystem,
    string AgentVersion,
    int MaxConcurrentTasks,
    NodeCapabilitiesDto Capabilities);

public sealed record RegisterNodeResponse(
    Guid NodeId,
    string Name,
    string Connectivity,
    string SchedulingMode,
    int HeartbeatIntervalSeconds,
    int LeaseDurationSeconds,
    int SelfFenceSafetyMarginSeconds);

public sealed record NodeIdleHeartbeatRequest(int ActiveSlots = 0);

public sealed record NodeIdleHeartbeatResponse(
    Guid NodeId,
    string Connectivity,
    string SchedulingMode,
    DateTime ServerUtcNow,
    int? HeartbeatIntervalSeconds = null,
    int? LeaseDurationSeconds = null,
    int? SelfFenceSafetyMarginSeconds = null);

public sealed record ClaimedRemoteRenderTaskDto(
    Guid JobId,
    Guid TaskId,
    Guid AttemptId,
    Guid LeaseToken,
    int LeaseDurationSeconds,
    DateTime LeaseExpiresAtUtc,
    string JobName,
    string BlenderProfileKey,
    string ExpectedBlenderVersion,
    string VersionMatchPolicy,
    string ComputeDevice,
    string ResolvedBackend,
    string BackendConsistencyPolicy,
    string OutputFormat,
    int ColorDepth,
    string? RequestedOverridesJson,
    int SceneRevision,
    string ScenePackageType,
    string ScenePackageSha256,
    long ScenePackageSizeBytes,
    string SceneEntryRelativePath,
    IReadOnlyList<int> PendingFrames,
    int TotalJobFrames,
    int AlreadyPublishedJobFrames,
    int? ExpectedWidth = null,
    int? ExpectedHeight = null,
    int? HeartbeatIntervalSeconds = null,
    int? SelfFenceSafetyMarginSeconds = null);

public sealed record ClaimedRemoteValidationTaskDto(
    Guid JobId,
    Guid ValidationAttemptId,
    Guid LeaseToken,
    int LeaseDurationSeconds,
    DateTime LeaseExpiresAtUtc,
    string BlenderProfileKey,
    string ComputeDevice,
    string OutputFormat,
    int ColorDepth,
    string? RequestedOverridesJson,
    int SceneRevision,
    string ScenePackageType,
    string ScenePackageSha256,
    long ScenePackageSizeBytes,
    string SceneEntryRelativePath,
    int? HeartbeatIntervalSeconds = null,
    int? SelfFenceSafetyMarginSeconds = null);

public sealed record AttemptHeartbeatRequest(
    Guid LeaseToken,
    string? Phase = null,
    int? CurrentFrame = null,
    int? CurrentSample = null,
    int? TotalSamples = null,
    double? LastFrameSeconds = null,
    IReadOnlyList<string>? LogLines = null);

public sealed record AttemptHeartbeatResponse(
    bool ShouldCancel,
    string? CancelReason,
    DateTime LeaseExpiresAtUtc,
    DateTime ServerUtcNow,
    int? HeartbeatIntervalSeconds = null,
    int? SelfFenceSafetyMarginSeconds = null);

public sealed record CompleteRemoteAttemptRequest(
    Guid LeaseToken,
    bool Succeeded,
    bool WasCancelled,
    bool WasHostShutdown,
    bool IsTransientFailure,
    int? ExitCode,
    string? DeviceInfoJson,
    string? EffectiveSettingsJson,
    string? ErrorMessage,
    string? LogContent);

public sealed record CompleteRemoteValidationRequest(
    Guid LeaseToken,
    string ScenePackageSha256,
    bool IsValid,
    bool WasCancelled,
    bool WasHostShutdown,
    string? DetectedBlenderVersion,
    string? ResolvedBackend,
    string? FallbackReason,
    string? EffectiveSettingsJson,
    int? SceneWidth,
    int? SceneHeight,
    IReadOnlyList<string>? MissingAssets,
    string? ErrorMessage);

public sealed record UploadFrameResponse(
    Guid ArtifactId,
    int FrameNumber,
    string Sha256,
    bool WasIdempotentDuplicate);

public sealed record ScheduleWindowDto(
    IReadOnlyList<DayOfWeek> DaysOfWeek,
    string StartTime,
    string EndTime);

public sealed record WorkerScheduleDto(
    bool Enabled,
    string TimeZoneId,
    string CutoffPolicy,
    IReadOnlyList<ScheduleWindowDto> Windows);

public sealed record WorkerScheduleEvaluationDto(
    bool IsAllowedNow,
    string EffectiveStatus,
    string Summary,
    DateTime? NextTransitionUtc);

public sealed record RenderNodeSummaryDto(
    Guid Id,
    string Name,
    string HostName,
    string OperatingSystem,
    string AgentVersion,
    string Connectivity,
    string SchedulingMode,
    int MaxConcurrentTasks,
    int ActiveRenderAttempts,
    int ActiveValidationAttempts,
    string? CurrentJobName,
    int? CurrentFrame,
    NodeCapabilitiesDto Capabilities,
    string TokenId,
    DateTime RegisteredAtUtc,
    DateTime LastHeartbeatAtUtc,
    string? DrainReason,
    WorkerScheduleDto? Schedule = null,
    WorkerScheduleEvaluationDto? ScheduleStatus = null);

public sealed record LocalWorkerStatusDto(
    bool ConfiguredEnabled,
    string SchedulingMode,
    string? DrainReason,
    int MaxConcurrentTasks,
    int ActiveRenderAttempts,
    int ActiveValidationAttempts,
    string? CurrentJobName,
    int? CurrentFrame,
    IReadOnlyList<NodeProfileCapabilityDto> Profiles,
    WorkerScheduleDto Schedule,
    WorkerScheduleEvaluationDto ScheduleStatus,
    DateTime UpdatedAtUtc);

public sealed record CreateNodeTokenRequest(
    string NodeName,
    int MaxConcurrentTasks = 1);

public sealed record CreateNodeTokenResponse(
    Guid NodeId,
    string NodeName,
    string TokenId,
    string PlaintextToken);

public sealed record UpdateNodeSchedulingRequest(
    string SchedulingMode,
    string? Reason = null);

public sealed record UpdateWorkerScheduleRequest(
    bool Enabled,
    string? TimeZoneId,
    string CutoffPolicy,
    IReadOnlyList<ScheduleWindowDto> Windows);
