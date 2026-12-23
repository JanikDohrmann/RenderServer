namespace RenderServer.Contracts.Events;

public sealed record JobLiveEventDto(
    string EventType,
    Guid JobId,
    Guid? TaskId,
    Guid? AttemptId,
    DateTime TimestampUtc,
    string? JobStatus = null,
    int? FrameNumber = null,
    int? CurrentSample = null,
    int? TotalSamples = null,
    double? JobProgressPercent = null,
    double? EstimatedRemainingSeconds = null,
    Guid? ArtifactId = null,
    string? LogLine = null,
    string? Message = null);

public static class LiveEventTypes
{
    public const string StatusChanged = "status";
    public const string Progress = "progress";
    public const string ArtifactPublished = "artifact";
    public const string Log = "log";
}
