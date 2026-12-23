using RenderServer.Contracts.Events;
using RenderServer.Contracts.Jobs;
using RenderServer.Contracts.System;
using RenderServer.Domain.Enums;

namespace RenderServer.Application.Abstractions;

public sealed record ClaimedRenderTask(
    Guid JobId,
    Guid TaskId,
    Guid AttemptId,
    string JobName,
    string BlenderProfileKey,
    string ExpectedBlenderVersion,
    ComputeDevicePreference ComputeDevice,
    string ResolvedBackend,
    RenderOutputFormat OutputFormat,
    int ColorDepth,
    string? RequestedOverridesJson,
    string StorageDirectory,
    string SceneEntryRelativePath,
    IReadOnlyList<int> PendingFrames,
    int TotalJobFrames,
    int AlreadyPublishedJobFrames,
    int? ExpectedWidth = null,
    int? ExpectedHeight = null,
    BackendConsistencyPolicy BackendConsistencyPolicy = BackendConsistencyPolicy.StrictSameBackend,
    BlenderVersionMatchPolicy VersionMatchPolicy = BlenderVersionMatchPolicy.Exact,
    ScenePackageType ScenePackageType = ScenePackageType.None,
    string? ScenePackageRelativePath = null,
    string? ScenePackageSha256 = null);

public sealed record BlenderValidationRequest(
    Guid JobId,
    string ExecutablePath,
    string SceneAbsolutePath,
    string WorkDirectory,
    ComputeDevicePreference ComputeDevice,
    RenderOutputFormat OutputFormat,
    int ColorDepth,
    RenderOverridesDto? Overrides);

public sealed record BlenderValidationResult(
    bool IsValid,
    string? DetectedVersion,
    string? ResolvedBackend,
    string? FallbackReason,
    string? EffectiveSettingsJson,
    int? SceneWidth,
    int? SceneHeight,
    IReadOnlyList<string> MissingAssets,
    string? ErrorMessage);

public sealed record RenderExecutionRequest(
    ClaimedRenderTask Task,
    string ExecutablePath,
    string SceneAbsolutePath,
    string AttemptDirectory,
    string LogFilePath);

public sealed record RenderExecutionResult(
    bool Succeeded,
    bool WasCancelled,
    bool IsTransientFailure,
    int? ExitCode,
    string? DeviceInfoJson,
    string? EffectiveSettingsJson,
    string? ErrorMessage,
    bool WasHostShutdown = false);

public sealed record PublishedArtifactInfo(
    int FrameNumber,
    string FileName,
    string RelativePath,
    string ContentType,
    long SizeBytes,
    string Sha256,
    int Width,
    int Height,
    ArtifactPreviewStatus PreviewStatus,
    string? PreviewRelativePath,
    string? PreviewError);

public sealed record StoredUploadResult(
    ScenePackageType PackageType,
    long UploadedBytes,
    string StorageDirectory,
    IReadOnlyList<string> SceneCandidates,
    string? SelectedEntryBlend,
    string PackageRelativePath = "",
    string PackageSha256 = "",
    long PackageSizeBytes = 0);

public interface IBlenderProfileResolver
{
    Task<IReadOnlyList<BlenderProfileStatusDto>> GetProfilesAsync(bool forceRefresh = false, CancellationToken cancellationToken = default);
    Task<BlenderProfileStatusDto?> GetProfileAsync(string profileKey, bool forceRefresh = false, CancellationToken cancellationToken = default);
}

public interface IRenderExecutor
{
    Task<BlenderValidationResult> ValidateSceneAsync(
        BlenderValidationRequest request,
        CancellationToken cancellationToken);

    Task<RenderExecutionResult> ExecuteTaskAsync(
        RenderExecutionRequest request,
        Func<int, string, string?, CancellationToken, Task<bool>> onFrameRendered,
        CancellationToken userCancelToken,
        CancellationToken hostShutdownToken = default);
}

public interface IJobLifecycleCoordinator
{
    Task<IDisposable> AcquireExclusiveLockAsync(CancellationToken cancellationToken = default);
    Task<IDisposable> AcquireJobSceneLockAsync(Guid jobId, CancellationToken cancellationToken = default);
}

public interface IJobStorage
{
    string GetJobRootPath(string storageDirectory);
    string GetSceneAbsolutePath(string storageDirectory, string sceneEntryRelativePath);
    string GetAttemptDirectory(string storageDirectory, Guid taskId, Guid attemptId);
    string GetAttemptLogPath(string storageDirectory, Guid taskId, Guid attemptId);
    string GetValidationAttemptDirectory(string storageDirectory, Guid validationAttemptId);

    Task<StoredUploadResult> SaveSceneUploadAsync(
        Guid jobId,
        string? existingStorageDirectory,
        string fileName,
        Stream contentStream,
        long? contentLength,
        string? requestedEntryBlend,
        CancellationToken cancellationToken,
        int sceneRevision = 1,
        bool retainExtractedTree = true);

    Task CommitSceneRevisionAsync(
        string storageDirectory,
        int committedRevision,
        bool removeLegacySceneTree = true,
        CancellationToken cancellationToken = default);

    Task DeleteSceneRevisionAsync(
        string storageDirectory,
        int uncommittedRevision,
        CancellationToken cancellationToken = default);

    Task<string?> ReconcileSceneRevisionsOnStartupAsync(
        string storageDirectory,
        int committedRevision,
        string? activePackageRelativePath,
        string? activePackageSha256 = null,
        CancellationToken cancellationToken = default);

    Task<StoredScenePackageInfo> EnsureImmutableScenePackageAsync(
        string storageDirectory,
        ScenePackageType packageType,
        int sceneRevision,
        string? existingPackageRelativePath,
        string? sceneEntryRelativePath,
        CancellationToken cancellationToken);

    Stream OpenScenePackageReadStream(string storageDirectory, string packageRelativePath);

    Task<string> MaterializeVerifiedSceneForLocalExecutionAsync(
        string storageDirectory,
        ScenePackageType packageType,
        string packageRelativePath,
        string expectedSha256,
        string sceneEntryRelativePath,
        string workDirectory,
        CancellationToken cancellationToken);

    Task<PublishedArtifactInfo?> VerifyAndPublishFrameAsync(
        string storageDirectory,
        Guid attemptId,
        int frameNumber,
        RenderOutputFormat format,
        string sourceFilePath,
        string? previewSourcePath,
        int? expectedWidth,
        int? expectedHeight,
        CancellationToken cancellationToken,
        Guid? uploadId = null,
        string? expectedSha256 = null);

    Task<PublishedArtifactInfo?> StageAndVerifyRemoteFrameStreamAsync(
        string storageDirectory,
        Guid attemptId,
        Guid uploadId,
        int frameNumber,
        RenderOutputFormat format,
        Stream frameStream,
        long? frameLength,
        Stream? previewStream,
        long? previewLength,
        int? expectedWidth,
        int? expectedHeight,
        string? expectedSha256,
        CancellationToken cancellationToken);

    Task DeleteUploadArtifactsAsync(
        string storageDirectory,
        Guid attemptId,
        Guid uploadId,
        CancellationToken cancellationToken = default);

    Task<int> SweepOrphanUploadsAsync(
        string storageDirectory,
        IReadOnlySet<string> referencedRelativePaths,
        Func<Guid, bool> isUploadActive,
        TimeSpan minAge,
        CancellationToken cancellationToken = default);

    Task WriteAttemptLogAsync(
        string storageDirectory,
        Guid taskId,
        Guid attemptId,
        string logContent,
        CancellationToken cancellationToken = default);

    Task<bool> VerifyPublishedArtifactOnDiskAsync(
        string storageDirectory,
        string relativePath,
        string expectedSha256,
        RenderOutputFormat format,
        CancellationToken cancellationToken);

    Task<bool> QuarantinePublishedArtifactAsync(
        string storageDirectory,
        string relativePath,
        string? previewRelativePath,
        string reason,
        CancellationToken cancellationToken);

    bool PublishedArtifactExistsOnDisk(string storageDirectory, string relativePath);

    Stream OpenArtifactReadStream(string storageDirectory, string relativePath);
    Stream OpenPreviewReadStream(string storageDirectory, string previewRelativePath);

    Task WriteArtifactsZipAsync(
        string storageDirectory,
        IReadOnlyList<(int FrameNumber, string FileName, string RelativePath)> artifacts,
        Stream destinationStream,
        CancellationToken cancellationToken);

    IDisposable? TryAcquireDeletionLock(Guid jobId);
    bool IsDeletionLocked(Guid jobId);

    void EnsureEnoughFreeSpaceForOperation(long requiredBytes, string operationName);
    long GetJobDiskUsageBytes(string storageDirectory);
    Task DeleteJobStorageAsync(string storageDirectory, CancellationToken cancellationToken);
    Task CleanupAttemptWorkDirectoryAsync(string storageDirectory, Guid taskId, Guid attemptId, CancellationToken cancellationToken);
    Task CleanupValidationAttemptDirectoryAsync(string storageDirectory, Guid validationAttemptId, CancellationToken cancellationToken = default);
    Task CleanupOrphanLocalWorkDirectoriesAsync(
        string storageDirectory,
        IReadOnlySet<Guid> activeRenderAttemptIds,
        IReadOnlySet<Guid> activeValidationAttemptIds,
        CancellationToken cancellationToken = default);
    Task<string> ReadLogFileAsync(string storageDirectory, string logRelativePath, int maxLines = 1000, CancellationToken cancellationToken = default);
    StorageStatusDto GetStorageStatus(long totalJobBytes, int eligibleCleanupCount);
}

public interface IRenderTaskQueue
{
    Task<ClaimedRenderTask?> ClaimNextTaskAsync(CancellationToken cancellationToken);
    Task<bool> IsAttemptActiveAndNotCancelledAsync(Guid jobId, Guid taskId, Guid attemptId, CancellationToken cancellationToken);
    Task<Guid?> RegisterPublishedArtifactAsync(Guid jobId, Guid taskId, Guid attemptId, PublishedArtifactInfo artifact, CancellationToken cancellationToken);
    Task UpdateAttemptProgressAsync(Guid jobId, Guid taskId, Guid attemptId, int frameNumber, int? currentSample, int? totalSamples, double? lastFrameSeconds, CancellationToken cancellationToken);
    Task CompleteAttemptAsync(Guid jobId, Guid taskId, Guid attemptId, RenderExecutionResult result, CancellationToken cancellationToken);
    Task RunStartupRecoveryAsync(CancellationToken cancellationToken);
    Task RequestJobCancellationAsync(Guid jobId, string? reason, CancellationToken cancellationToken);
    Task RequeueFailedTasksAsync(
        Guid jobId,
        IReadOnlyCollection<Guid> taskIds,
        IReadOnlyCollection<Guid> artifactIdsToRemove,
        IReadOnlyCollection<Guid> verifiedArtifactIds,
        CancellationToken cancellationToken);
    void RegisterRunningAttemptCancellation(Guid jobId, Guid attemptId, CancellationTokenSource cts);
    void UnregisterRunningAttemptCancellation(Guid jobId, Guid attemptId);
    void RegisterRunningAttemptPreemption(Guid attemptId, CancellationTokenSource cts);
    void UnregisterRunningAttemptPreemption(Guid attemptId);
    void PreemptLocalRunningAttempts();
}

public interface IJobValidationQueue
{
    ValueTask EnqueueForValidationAsync(Guid jobId, CancellationToken cancellationToken = default);
    IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken);
}

public sealed record AttemptProgressSnapshot(
    Guid JobId,
    Guid AttemptId,
    int? FrameNumber,
    int? CurrentSample,
    int? TotalSamples,
    DateTime TimestampUtc);

public interface IRenderProgressReporter
{
    Task PublishAsync(JobLiveEventDto liveEvent, CancellationToken cancellationToken = default);
    IAsyncEnumerable<JobLiveEventDto> SubscribeToJobAsync(Guid jobId, CancellationToken cancellationToken);
    IAsyncEnumerable<JobLiveEventDto> SubscribeToAllAsync(CancellationToken cancellationToken);
    double? GetEstimatedRemainingSeconds(Guid jobId, int remainingFrames);
    void RecordFrameDuration(Guid jobId, double seconds);
    void ClearJobMetrics(Guid jobId);
    AttemptProgressSnapshot? GetLatestAttemptProgress(Guid attemptId) => null;
}

public interface ISecretStore
{
    bool HasDashboardPassword();
    bool VerifyDashboardPassword(string password);
    Task SetDashboardPasswordAsync(string newPassword, CancellationToken cancellationToken = default);
    (bool IsValid, string? KeyId, string? ClientName) ValidateApiKey(string rawApiKey);
    Task<(string KeyId, string PlaintextKey)> CreateApiKeyAsync(string clientName, CancellationToken cancellationToken = default);
    Task<bool> RevokeApiKeyAsync(string keyId, CancellationToken cancellationToken = default);
    IReadOnlyList<(string KeyId, string ClientName, bool Revoked, DateTime CreatedAtUtc)> ListApiKeys();
    (bool IsValid, string? TokenId, Guid NodeId, string? NodeName) ValidateNodeToken(string rawToken);
    Task<(string TokenId, string PlaintextToken)> CreateNodeTokenAsync(Guid nodeId, string nodeName, CancellationToken cancellationToken = default);
    Task<bool> RevokeNodeTokenAsync(string tokenId, CancellationToken cancellationToken = default);
    IReadOnlyList<(string TokenId, Guid NodeId, string NodeName, bool Revoked, DateTime CreatedAtUtc)> ListNodeTokens();
    string? GetBlenderExecutionPassword();
    Task SetBlenderExecutionPasswordAsync(string password, bool useLocalMachineScope = false, CancellationToken cancellationToken = default);
    Task ClearBlenderExecutionPasswordAsync(CancellationToken cancellationToken = default);
}

public interface IJobService
{
    Task<JobDetailDto> CreateJobAsync(CreateJobRequest request, CancellationToken cancellationToken = default);
    Task<UploadSceneResponse> UploadSceneAsync(Guid jobId, string fileName, Stream contentStream, long? contentLength, string? entryBlend, CancellationToken cancellationToken = default);
    Task<JobDetailDto> EnqueueJobAsync(Guid jobId, EnqueueJobRequest? request, CancellationToken cancellationToken = default);
    Task ProcessValidationAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task<PagedResult<JobSummaryDto>> GetJobsAsync(string? status = null, string? search = null, int page = 1, int pageSize = 25, CancellationToken cancellationToken = default);
    Task<JobDetailDto> GetJobDetailAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task<JobDetailDto> CancelJobAsync(Guid jobId, string? reason = null, CancellationToken cancellationToken = default);
    Task<JobDetailDto> UpdateJobPriorityAsync(Guid jobId, int priority, CancellationToken cancellationToken = default);
    Task<JobDetailDto> RetryJobAsync(Guid jobId, RetryJobRequest? request = null, CancellationToken cancellationToken = default);
    Task DeleteJobAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<JobArtifactDto>> GetArtifactsAsync(Guid jobId, CancellationToken cancellationToken = default);
    Task<(Stream Stream, string FileName, string ContentType, IDisposable? DeletionLock)> OpenArtifactAsync(Guid jobId, Guid artifactId, CancellationToken cancellationToken = default);
    Task<(Stream Stream, string FileName, string ContentType, IDisposable? DeletionLock)> OpenPreviewAsync(Guid jobId, Guid artifactId, CancellationToken cancellationToken = default);
    Task WriteArtifactsZipAsync(Guid jobId, Stream destinationStream, CancellationToken cancellationToken = default);
    Task<string> GetLogsAsync(Guid jobId, Guid? taskId = null, Guid? attemptId = null, CancellationToken cancellationToken = default);
    Task<CleanupResultDto> RunCleanupAsync(bool manual = false, CancellationToken cancellationToken = default);
    Task<SystemStatusDto> GetSystemStatusAsync(bool refreshProfiles = false, CancellationToken cancellationToken = default);
}
