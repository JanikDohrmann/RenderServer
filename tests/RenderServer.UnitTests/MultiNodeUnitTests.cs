using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RenderServer.Application.Options;
using RenderServer.Contracts.Nodes;
using RenderServer.Domain.Entities;
using RenderServer.Domain.Enums;
using RenderServer.Infrastructure.Security;
using RenderServer.Infrastructure.Services;
using RenderServer.NodeAgent;

namespace RenderServer.UnitTests;

public sealed class MultiNodeUnitTests : IDisposable
{
    private readonly string _tempDir;

    public MultiNodeUnitTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "RenderServer_MultiNodeUnit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void CapabilityMatcher_EnforcesStrictDefaults_AndAllowsExplicitRelaxation()
    {
        var caps = new NodeCapabilitiesDto(
            [new NodeProfileCapabilityDto("blender-5.3", "Blender 5.3", "5.3.2", ["CUDA", "CPU"], [])],
            ["gpu"]);

        // Strict defaults (Exact + StrictSameBackend)
        var strictJob = new RenderJob
        {
            BlenderProfileKey = "blender-5.3",
            BlenderVersion = "5.3.1",
            ComputeDevice = ComputeDevicePreference.Auto,
            ResolvedBackend = "OPTIX",
            BlenderVersionMatchPolicy = BlenderVersionMatchPolicy.Exact,
            BackendConsistencyPolicy = BackendConsistencyPolicy.StrictSameBackend
        };
        Assert.False(CapabilityMatcher.CanNodeRenderJob(caps, strictJob));

        // Relaxed version only -> still blocked by StrictSameBackend (node lacks OPTIX)
        strictJob.BlenderVersionMatchPolicy = BlenderVersionMatchPolicy.AllowPatchDifference;
        Assert.False(CapabilityMatcher.CanNodeRenderJob(caps, strictJob));

        // Relaxed version AND AllowPerNodeBackend -> allowed!
        strictJob.BackendConsistencyPolicy = BackendConsistencyPolicy.AllowPerNodeBackend;
        Assert.True(CapabilityMatcher.CanNodeRenderJob(caps, strictJob));

        // Major.Minor mismatch is still rejected even with AllowPatchDifference
        strictJob.BlenderVersion = "4.3.2";
        Assert.False(CapabilityMatcher.CanNodeRenderJob(caps, strictJob));
    }

    [Fact]
    public void BackendResolutionHelper_RespectsStrictSameBackend_AndResolvesBestLocalBackendForAllowPerNode()
    {
        // StrictSameBackend preserves validated backend (OPTIX)
        Assert.Equal("OPTIX", RenderServer.Application.Services.BackendResolutionHelper.ResolveEffectiveBackendForNode(
            ["HIP", "CPU"], ComputeDevicePreference.Auto, "OPTIX", BackendConsistencyPolicy.StrictSameBackend));

        // AllowPerNodeBackend + Auto on AMD node resolves HIP instead of OPTIX!
        Assert.Equal("HIP", RenderServer.Application.Services.BackendResolutionHelper.ResolveEffectiveBackendForNode(
            ["HIP", "CPU"], ComputeDevicePreference.Auto, "OPTIX", BackendConsistencyPolicy.AllowPerNodeBackend));

        // AllowPerNodeBackend + Auto on CPU-only node resolves CPU
        Assert.Equal("CPU", RenderServer.Application.Services.BackendResolutionHelper.ResolveEffectiveBackendForNode(
            ["CPU"], ComputeDevicePreference.Auto, "OPTIX", BackendConsistencyPolicy.AllowPerNodeBackend));
    }

    [Fact]
    public void ClientSideLeaseGuard_MeasuresFromSendTimestamp_SoDelayedResponseNeverExceedsLease()
    {
        // Simulate a request sent 4 seconds ago with a 5s lease and 2s safety margin -> safe lifetime is 3s
        var fourSecondsAgo = Stopwatch.GetTimestamp() - (4L * Stopwatch.Frequency);
        var guard = new ClientSideLeaseGuard(fourSecondsAgo, leaseDurationSeconds: 5, safetyMarginSeconds: 2);

        // Even if the response arrived just now, because we measure from SEND timestamp, it is already conservatively expired!
        Assert.True(guard.IsExpired());
        Assert.Equal(TimeSpan.Zero, guard.Remaining());

        // A freshly sent heartbeat renews cleanly
        var nowTs = Stopwatch.GetTimestamp();
        guard.ConfirmRenewal(nowTs);
        Assert.False(guard.IsExpired());
        Assert.True(guard.Remaining() > TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task NodeSceneCache_IdenticalBlendContentsWithDifferentFilenames_ShareCanonicalCacheEntry()
    {
        // Acceptance Test #16: Identische .blend-Inhalte mit unterschiedlichen Dateinamen
        var cacheDir = Path.Combine(_tempDir, "cache");
        var cache = new NodeSceneCache(
            Options.Create(new NodeAgentOptions { CacheDirectory = cacheDir, MaxCacheSizeGb = 5, MinFreeDiskSpaceGb = 0 }),
            NullLogger<NodeSceneCache>.Instance);

        var blendBytes = Encoding.ASCII.GetBytes("BLENDER-v503_shared_canonical_payload_bytes");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(blendBytes));
        var downloadCount = 0;

        async Task DownloadAsync(string dest, CancellationToken ct)
        {
            Interlocked.Increment(ref downloadCount);
            await File.WriteAllBytesAsync(dest, blendBytes, ct);
        }

        var workA = Path.Combine(_tempDir, "workA");
        var workB = Path.Combine(_tempDir, "workB");
        Directory.CreateDirectory(workA);
        Directory.CreateDirectory(workB);

        using (var matA = await cache.EnsureAndMaterializeAsync(
            ScenePackageType.SingleBlend, sha256, "produkt.blend", workA, DownloadAsync, CancellationToken.None))
        {
            Assert.EndsWith("produkt.blend", matA.SceneFileAbsolutePath, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(matA.SceneFileAbsolutePath));
            Assert.Equal(blendBytes, await File.ReadAllBytesAsync(matA.SceneFileAbsolutePath));
        }

        using (var matB = await cache.EnsureAndMaterializeAsync(
            ScenePackageType.SingleBlend, sha256, "variante.blend", workB, DownloadAsync, CancellationToken.None))
        {
            Assert.EndsWith("variante.blend", matB.SceneFileAbsolutePath, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(matB.SceneFileAbsolutePath));
            Assert.Equal(blendBytes, await File.ReadAllBytesAsync(matB.SceneFileAbsolutePath));
        }

        // Only ONE network download occurred, canonical file lives at cache/<sha256>/scene.blend!
        Assert.Equal(1, downloadCount);
        Assert.True(File.Exists(Path.Combine(cacheDir, sha256, "scene.blend")));
    }

    [Fact]
    public async Task FileSecretStore_NodeTokens_ReloadAndRevokeImmediatelyAcrossInstances()
    {
        var secretsPath = Path.Combine(_tempDir, "auth.json");
        var serverStore = new FileSecretStore(Options.Create(new SecurityOptions { SecretsFilePath = secretsPath }));
        var cliStore = new FileSecretStore(Options.Create(new SecurityOptions { SecretsFilePath = secretsPath }));

        var nodeId = Guid.NewGuid();
        var (tokenId, plaintext) = await cliStore.CreateNodeTokenAsync(nodeId, "gpu-node-01");
        Assert.StartsWith("rsn_", plaintext);

        var check1 = serverStore.ValidateNodeToken(plaintext);
        Assert.True(check1.IsValid);
        Assert.Equal(tokenId, check1.TokenId);
        Assert.Equal(nodeId, check1.NodeId);

        // Revoke via external CLI process -> running server must reject immediately!
        Assert.True(await cliStore.RevokeNodeTokenAsync(tokenId));
        var check2 = serverStore.ValidateNodeToken(plaintext);
        Assert.False(check2.IsValid);
    }

    [Fact]
    public void MultiNodeOptions_Validate_EnforcesSafeTimingRatios()
    {
        static List<ValidationResult> Validate(MultiNodeOptions opts)
        {
            var results = new List<ValidationResult>();
            Validator.TryValidateObject(opts, new ValidationContext(opts), results, validateAllProperties: true);
            return results;
        }

        // Defaults and tight-but-valid (6s lease, 2s margin -> 4s safe, 3s heartbeat) are valid
        Assert.Empty(Validate(new MultiNodeOptions()));
        Assert.Empty(Validate(new MultiNodeOptions
        {
            LeaseDurationSeconds = 6,
            SelfFenceSafetyMarginSeconds = 2,
            HeartbeatIntervalSeconds = 3,
            NodeOfflineThresholdSeconds = 10
        }));

        // Safe window < 2s (e.g. Lease=5, Margin=4 -> safe=1s) rejected
        Assert.NotEmpty(Validate(new MultiNodeOptions
        {
            LeaseDurationSeconds = 5,
            SelfFenceSafetyMarginSeconds = 4,
            HeartbeatIntervalSeconds = 1
        }));

        // HeartbeatInterval >= safe window (Lease=6, Margin=2 -> safe=4s, HB=4s) rejected
        Assert.NotEmpty(Validate(new MultiNodeOptions
        {
            LeaseDurationSeconds = 6,
            SelfFenceSafetyMarginSeconds = 2,
            HeartbeatIntervalSeconds = 4
        }));

        // NodeOfflineThreshold < HeartbeatInterval rejected
        Assert.NotEmpty(Validate(new MultiNodeOptions
        {
            LeaseDurationSeconds = 60,
            SelfFenceSafetyMarginSeconds = 5,
            HeartbeatIntervalSeconds = 20,
            NodeOfflineThresholdSeconds = 10
        }));
    }

    [Fact]
    public void NodeAgent_ComputeNextHeartbeatDelay_PlansFirstHeartbeatBeforeWatchdogExpiry()
    {
        // Review 4 Scenario: Lease=6s, Margin=2s -> Safe=4s, HeartbeatInterval=3s, Claim=1.4s -> Remaining=2.6s
        var delayTight = NodeAgentWorker.ComputeNextHeartbeatDelay(
            remaining: TimeSpan.FromSeconds(2.6),
            safeLifetime: TimeSpan.FromSeconds(4.0),
            configuredInterval: TimeSpan.FromSeconds(3.0));

        // Must schedule WELL BEFORE the 2.6s watchdog expiry (leaving roundtrip reserve!)
        Assert.True(delayTight > TimeSpan.Zero);
        Assert.True(delayTight < TimeSpan.FromSeconds(1.5), $"Expected delay < 1.5s, got {delayTight.TotalSeconds:F2}s");

        // Production default: Lease=60s, Margin=5s -> Safe=55s, Interval=15s, Remaining=54.8s -> keeps normal 15s cadence
        var delayProd = NodeAgentWorker.ComputeNextHeartbeatDelay(
            remaining: TimeSpan.FromSeconds(54.8),
            safeLifetime: TimeSpan.FromSeconds(55.0),
            configuredInterval: TimeSpan.FromSeconds(15.0));
        Assert.Equal(TimeSpan.FromSeconds(15.0), delayProd);

        // Very low remaining time (<= reserve) -> immediate heartbeat (0s)
        var delayImmediate = NodeAgentWorker.ComputeNextHeartbeatDelay(
            remaining: TimeSpan.FromSeconds(1.0),
            safeLifetime: TimeSpan.FromSeconds(4.0),
            configuredInterval: TimeSpan.FromSeconds(3.0));
        Assert.Equal(TimeSpan.Zero, delayImmediate);
    }

    [Fact]
    public void ClientSideLeaseGuard_AdoptsShortenedLeaseDurationFromConfirmedHeartbeat()
    {
        var t0 = Stopwatch.GetTimestamp();
        var guard = new ClientSideLeaseGuard(t0, leaseDurationSeconds: 15, safetyMarginSeconds: 2);
        Assert.Equal(TimeSpan.FromSeconds(13), guard.SafeLifetime);

        // Controller restarts with shortened 5s lease -> safe lifetime must shrink immediately to 3s!
        var t1 = Stopwatch.GetTimestamp();
        guard.ConfirmRenewal(t1, TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(3), guard.SafeLifetime);
        Assert.True(guard.Remaining() <= TimeSpan.FromSeconds(3));
        Assert.False(guard.IsExpired());

        // If controller grants <= safety margin (e.g. 2s lease with 2s margin), guard expires immediately
        var t2 = Stopwatch.GetTimestamp();
        guard.ConfirmRenewal(t2, TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.Zero, guard.SafeLifetime);
        Assert.True(guard.IsExpired());

        // Controller restarts with BOTH shortened lease (5s) AND updated safety margin (5s -> 2s):
        // SafeLifetime must become 3s (NOT 0s from stale 5s margin)!
        var guard2 = new ClientSideLeaseGuard(Stopwatch.GetTimestamp(), leaseDurationSeconds: 15, safetyMarginSeconds: 5);
        Assert.Equal(TimeSpan.FromSeconds(10), guard2.SafeLifetime);
        guard2.ConfirmRenewal(Stopwatch.GetTimestamp(), TimeSpan.FromSeconds(5), safetyMarginSeconds: 2);
        Assert.Equal(TimeSpan.FromSeconds(2), guard2.SafetyMargin);
        Assert.Equal(TimeSpan.FromSeconds(3), guard2.SafeLifetime);
        Assert.False(guard2.IsExpired());
    }

    [Fact]
    public void EfCoreModel_HasNoPendingModelChangesComparedToMigrationsSnapshot()
    {
        var dbPath = Path.Combine(_tempDir, "model_check.db");
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<RenderServer.Infrastructure.Persistence.RenderServerDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False")
            .Options;

        using var db = new RenderServer.Infrastructure.Persistence.RenderServerDbContext(options);
        Assert.False(
            Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.HasPendingModelChanges(db.Database),
            "RenderServerDbContext has model changes not captured in EF Core migrations / ModelSnapshot.");
    }
}
