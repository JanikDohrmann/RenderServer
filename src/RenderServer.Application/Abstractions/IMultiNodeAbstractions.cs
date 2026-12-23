using RenderServer.Contracts.Nodes;
using RenderServer.Contracts.System;
using RenderServer.Domain.Enums;

namespace RenderServer.Application.Abstractions;

public sealed record StoredScenePackageInfo(
    ScenePackageType PackageType,
    int SceneRevision,
    string PackageRelativePath,
    string PackageSha256,
    long PackageSizeBytes,
    string? SceneEntryRelativePath);

public sealed record FencedArtifactRegistrationResult(
    bool Committed,
    Guid? ArtifactId,
    bool WasIdempotentDuplicate,
    string? ConflictCode = null,
    string? ConflictMessage = null);

public interface IActiveUploadRegistry
{
    IDisposable Register(Guid uploadId, Guid jobId, Guid attemptId);
    bool IsActive(Guid uploadId);
    bool HasActiveUploadsForJob(Guid jobId);
}

public interface IBlenderProfileCatalog
{
    Task<IReadOnlyList<BlenderProfileStatusDto>> GetAllProfilesAsync(bool forceRefresh = false, CancellationToken cancellationToken = default);
    Task<BlenderProfileStatusDto?> GetProfileAsync(string profileKey, bool forceRefresh = false, CancellationToken cancellationToken = default);
    Task<bool> HasLocalAvailableProfileAsync(string profileKey, CancellationToken cancellationToken = default);
    Task<bool> CanLocalControllerValidateJobAsync(string profileKey, ComputeDevicePreference computeDevice, CancellationToken cancellationToken = default);
    Task<(bool HasAnyExecutionCapacity, int LocalAvailableCount, int OnlineEnabledNodeCount)> GetExecutionCapacityAsync(CancellationToken cancellationToken = default);
}

public interface INodeRegistryService
{
    Task<CreateNodeTokenResponse> CreateNodeTokenAsync(string nodeName, int maxConcurrentTasks = 1, CancellationToken cancellationToken = default);
    Task<CreateNodeTokenResponse> RotateNodeTokenAsync(Guid nodeId, CancellationToken cancellationToken = default);
    Task<RegisterNodeResponse> RegisterNodeAsync(Guid authenticatedNodeId, RegisterNodeRequest request, CancellationToken cancellationToken = default);
    Task<NodeIdleHeartbeatResponse> RecordIdleHeartbeatAsync(Guid authenticatedNodeId, NodeIdleHeartbeatRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RenderNodeSummaryDto>> ListNodesAsync(CancellationToken cancellationToken = default);
    Task<RenderNodeSummaryDto> UpdateSchedulingModeAsync(Guid nodeId, NodeSchedulingMode mode, string? reason, CancellationToken cancellationToken = default);
    Task<RenderNodeSummaryDto> UpdateNodeScheduleAsync(Guid nodeId, UpdateWorkerScheduleRequest request, CancellationToken cancellationToken = default);
    Task<LocalWorkerStatusDto> GetLocalWorkerStatusAsync(CancellationToken cancellationToken = default);
    Task<LocalWorkerStatusDto> UpdateLocalWorkerSchedulingModeAsync(NodeSchedulingMode mode, string? reason, CancellationToken cancellationToken = default);
    Task<LocalWorkerStatusDto> UpdateLocalWorkerScheduleAsync(UpdateWorkerScheduleRequest request, CancellationToken cancellationToken = default);
    Task DeleteNodeAsync(Guid nodeId, CancellationToken cancellationToken = default);
}

public interface INodeTaskCoordinator
{
    Task<ClaimedRemoteRenderTaskDto?> ClaimNextRemoteRenderTaskAsync(Guid nodeId, CancellationToken cancellationToken = default);
    Task<ClaimedRemoteValidationTaskDto?> ClaimNextRemoteValidationTaskAsync(Guid nodeId, CancellationToken cancellationToken = default);
    Task<AttemptHeartbeatResponse> HeartbeatRenderAttemptAsync(Guid nodeId, Guid attemptId, AttemptHeartbeatRequest request, CancellationToken cancellationToken = default);
    Task<AttemptHeartbeatResponse> HeartbeatValidationAttemptAsync(Guid nodeId, Guid validationAttemptId, AttemptHeartbeatRequest request, CancellationToken cancellationToken = default);

    Task<UploadFrameResponse> UploadRemoteFrameAsync(
        Guid nodeId,
        Guid attemptId,
        int frameNumber,
        Guid leaseToken,
        string? expectedSha256,
        Stream frameStream,
        long? frameLength,
        Stream? previewStream,
        long? previewLength,
        CancellationToken cancellationToken = default);

    Task CompleteRemoteRenderAttemptAsync(Guid nodeId, Guid attemptId, CompleteRemoteAttemptRequest request, CancellationToken cancellationToken = default);
    Task CompleteRemoteValidationAttemptAsync(Guid nodeId, Guid validationAttemptId, CompleteRemoteValidationRequest request, CancellationToken cancellationToken = default);

    Task<(Stream Stream, string FileName, string ContentType, string Sha256, long SizeBytes, IDisposable? DeletionLock)?> OpenScenePackageForNodeAsync(
        Guid nodeId,
        Guid jobId,
        CancellationToken cancellationToken = default);

    Task EnsureScenePackageAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task RunLeaseWatchdogSweepAsync(CancellationToken cancellationToken = default);
    Task EnforceWorkerSchedulesAndHardStopsAsync(CancellationToken cancellationToken = default);
    Task RunOrphanUploadSweepAsync(bool includeRecent, CancellationToken cancellationToken = default);
    Task<bool> TryClaimLocalValidationAsync(Guid jobId, CancellationToken cancellationToken = default);
}
