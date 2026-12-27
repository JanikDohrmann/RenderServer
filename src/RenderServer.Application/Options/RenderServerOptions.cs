using System.ComponentModel.DataAnnotations;

namespace RenderServer.Application.Options;

public sealed class BlenderOptions
{
    public const string SectionName = "Blender";

    public string DefaultProfile { get; set; } = string.Empty;
    public Dictionary<string, BlenderProfileConfig> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [Range(1, 60)]
    public int ValidationTimeoutMinutes { get; set; } = 5;

    /// <summary>
    /// Optional fixed overall timeout per task in minutes (0 = disabled, uses PerFrameTimeoutMinutes * pending frames instead).
    /// </summary>
    [Range(0, 10080)]
    public int TaskTimeoutMinutes { get; set; } = 0;

    /// <summary>
    /// Safety ceiling per pending frame in minutes when TaskTimeoutMinutes is 0 (0 = rely solely on StallTimeoutMinutes).
    /// </summary>
    [Range(0, 1440)]
    public int PerFrameTimeoutMinutes { get; set; } = 360;

    [Range(0, 720)]
    public int StallTimeoutMinutes { get; set; } = 30;

    [Range(1, 16)]
    public int MaxConcurrentTasks { get; set; } = 1;

    [Range(0, 10)]
    public int MaxRetries { get; set; } = 2;

    [Range(1, 100000)]
    public int MaxFramesPerJob { get; set; } = 10000;

    /// <summary>
    /// On Windows, strips elevated privileges from Blender child processes using CreateRestrictedToken
    /// when no dedicated execution account is configured.
    /// </summary>
    public bool UseRestrictedToken { get; set; } = true;

    /// <summary>
    /// On Windows, abort Blender execution if assigning the process to a Windows Job Object fails.
    /// </summary>
    public bool RequireWindowsJobObject { get; set; } = true;

    /// <summary>
    /// Optional dedicated Windows user account for executing Blender processes (password stored in ISecretStore).
    /// </summary>
    public string? ExecutionUsername { get; set; }

    public string? ExecutionDomain { get; set; }
}

public sealed class BlenderProfileConfig
{
    public string DisplayName { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
}

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    public string RootPath { get; set; } = "data/jobs";
    public string DatabasePath { get; set; } = "data/renderserver.db";
    public long MaxUploadBytes { get; set; } = 5L * 1024 * 1024 * 1024;
    public long MaxExtractedBytes { get; set; } = 20L * 1024 * 1024 * 1024;
    public int MaxArchiveEntries { get; set; } = 20000;
    public long MaxJobBytes { get; set; } = 50L * 1024 * 1024 * 1024;
    public long MinFreeBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    public int RetentionDays { get; set; } = 14;
}

public sealed class SecurityOptions
{
    public const string SectionName = "Security";

    public string SecretsFilePath { get; set; } = "secrets/auth.json";
    public string DataProtectionKeysPath { get; set; } = "secrets/dp-keys";
    public int SessionTimeoutMinutes { get; set; } = 480;
    public int MaxFailedLoginAttempts { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 15;
    public bool RequireHttps { get; set; } = true;
    public int? HttpsPort { get; set; } = 5001;
}

public sealed class MultiNodeOptions : IValidatableObject
{
    public const string SectionName = "MultiNode";

    public bool Enabled { get; set; } = true;
    public bool EnableLocalRenderWorker { get; set; } = true;
    public bool RequireExecutionCapacityForReadiness { get; set; } = true;

    [Range(1, 300)]
    public int HeartbeatIntervalSeconds { get; set; } = 15;

    [Range(5, 3600)]
    public int LeaseDurationSeconds { get; set; } = 120;

    [Range(1, 60)]
    public int SelfFenceSafetyMarginSeconds { get; set; } = 10;

    [Range(5, 3600)]
    public int NodeOfflineThresholdSeconds { get; set; } = 60;

    [Range(1, 300)]
    public int WatchdogIntervalSeconds { get; set; } = 15;

    [Range(0, 20)]
    public int MaxLeaseRecoveriesPerTask { get; set; } = 3;

    [Range(0, 20)]
    public int MaxLeaseRecoveriesPerValidation { get; set; } = 3;

    [Range(5, 86400)]
    public int MaxValidationQueueWaitSeconds { get; set; } = 300;

    [Range(0, 1440)]
    public int OrphanUploadMinAgeMinutes { get; set; } = 5;

    [Range(1, 50)]
    public int MigrationBackupRetentionCount { get; set; } = 5;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var safeWindowSeconds = LeaseDurationSeconds - SelfFenceSafetyMarginSeconds;
        if (safeWindowSeconds < 2)
        {
            yield return new ValidationResult(
                $"LeaseDurationSeconds ({LeaseDurationSeconds}s) muss mindestens 2 Sekunden größer als SelfFenceSafetyMarginSeconds ({SelfFenceSafetyMarginSeconds}s) sein.",
                [nameof(LeaseDurationSeconds), nameof(SelfFenceSafetyMarginSeconds)]);
        }

        if (HeartbeatIntervalSeconds >= safeWindowSeconds)
        {
            yield return new ValidationResult(
                $"HeartbeatIntervalSeconds ({HeartbeatIntervalSeconds}s) muss strikt kleiner als das sichere Lease-Fenster ({safeWindowSeconds}s = LeaseDurationSeconds - SelfFenceSafetyMarginSeconds) sein.",
                [nameof(HeartbeatIntervalSeconds), nameof(LeaseDurationSeconds), nameof(SelfFenceSafetyMarginSeconds)]);
        }

        if (NodeOfflineThresholdSeconds < HeartbeatIntervalSeconds)
        {
            yield return new ValidationResult(
                $"NodeOfflineThresholdSeconds ({NodeOfflineThresholdSeconds}s) darf nicht kleiner als HeartbeatIntervalSeconds ({HeartbeatIntervalSeconds}s) sein.",
                [nameof(NodeOfflineThresholdSeconds), nameof(HeartbeatIntervalSeconds)]);
        }
    }
}
