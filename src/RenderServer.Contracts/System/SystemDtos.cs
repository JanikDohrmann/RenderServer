namespace RenderServer.Contracts.System;

public sealed record BlenderDeviceDto(
    string Backend,
    string Name,
    bool IsGpu);

public sealed record BlenderProfileStatusDto(
    string Key,
    string DisplayName,
    string ExecutablePath,
    bool IsAvailable,
    string? DetectedVersion,
    IReadOnlyList<string> AvailableBackends,
    IReadOnlyList<BlenderDeviceDto> Devices,
    string? ErrorMessage,
    DateTime CheckedAtUtc,
    string Source = "Local");

public sealed record StorageStatusDto(
    string RootPath,
    long TotalBytes,
    long FreeBytes,
    long UsedByJobsBytes,
    long MinFreeBytes,
    int RetentionDays,
    int EligibleCleanupJobCount);

public sealed record CleanupResultDto(
    int DeletedJobCount,
    long FreedBytes,
    IReadOnlyList<Guid> DeletedJobIds,
    IReadOnlyList<string> SkippedReasons);

public sealed record SystemStatusDto(
    IReadOnlyList<BlenderProfileStatusDto> BlenderProfiles,
    StorageStatusDto Storage,
    int ActiveTaskCount,
    int QueuedTaskCount,
    int OnlineNodeCount = 0,
    int TotalNodeCount = 0);
