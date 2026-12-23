using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Contracts.Jobs;
using RenderServer.Contracts.System;
using RenderServer.Domain.Planning;
using RenderServer.Execution.Blender;
using RenderServer.Execution.Storage;
using RenderServer.Infrastructure.Persistence;
using RenderServer.Infrastructure.Security;

namespace RenderServer.IntegrationTests;

public sealed class RenderServerApiAndRecoveryTests : IDisposable
{
    private readonly string _tempDir;

    public RenderServerApiAndRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "RenderServer_IntTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task FullApiPipeline_Auth_Upload_AsyncValidation_Render_And_ZipDownload()
    {
        using var factory = CreateFactory(disableWorkers: false, out _);
        var client = factory.CreateClient();

        // 1. Public health check & API documentation work without authentication
        var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);

        var openApiResp = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApiResp.StatusCode);
        var openApiJson = await openApiResp.Content.ReadAsStringAsync();
        Assert.Contains("Blender RenderServer API", openApiJson);
        Assert.Contains("X-Api-Key", openApiJson);
        Assert.Contains("/api/jobs", openApiJson);

        var docsResp = await client.GetAsync("/docs/");
        Assert.Equal(HttpStatusCode.OK, docsResp.StatusCode);

        // 2. API requires X-Api-Key
        var unauth = await client.GetAsync("/api/jobs");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("IntegrationTestClient");
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        // 3. Create Draft Job: frames 1..10 step 2, chunk 3 => [1,3,5] and [7,9]
        var createResp = await client.PostAsJsonAsync("/api/jobs", new CreateJobRequest(
            Name: "TestAnimation",
            Priority: 10,
            BlenderProfileKey: "mock-blender",
            ComputeDevice: "Auto",
            FrameStart: 1,
            FrameEnd: 10,
            FrameStep: 2,
            ChunkSize: 3,
            OutputFormat: "PNG",
            ColorDepth: 8));

        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JobDetailDto>();
        Assert.NotNull(created);
        var jobId = created.Summary.Id;

        // 4. Upload valid .blend stream
        var blendBytes = Encoding.ASCII.GetBytes("BLENDER-v503_mock_scene");
        using var uploadContent = new ByteArrayContent(blendBytes);
        uploadContent.Headers.Add("X-File-Name", "cube.blend");
        var uploadResp = await client.PutAsync($"/api/jobs/{jobId}/scene", uploadContent);
        Assert.Equal(HttpStatusCode.OK, uploadResp.StatusCode);

        // 5. Enqueue -> 202 Accepted (async validation)
        var enqueueResp = await client.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());
        Assert.Equal(HttpStatusCode.Accepted, enqueueResp.StatusCode);

        // 6. Wait for background validation + worker completion
        JobDetailDto? detail = null;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            detail = await client.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
            if (detail?.Summary.Status is "Completed" or "Failed")
            {
                break;
            }

            await Task.Delay(150);
        }

        Assert.NotNull(detail);
        Assert.Equal("Completed", detail.Summary.Status);
        Assert.Equal(100.0, detail.Summary.ProgressPercent);
        Assert.Equal(2, detail.Tasks.Count);
        Assert.Equal(5, detail.Artifacts.Count);
        Assert.Equal([1, 3, 5, 7, 9], detail.Artifacts.Select(a => a.FrameNumber).ToArray());

        // 7. Download ZIP and verify all 5 frames are present in order
        var zipBytes = await client.GetByteArrayAsync($"/api/jobs/{jobId}/artifacts/download");
        using var ms = new MemoryStream(zipBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.Equal(5, zip.Entries.Count);
        Assert.Equal(
            ["frame_0001.png", "frame_0003.png", "frame_0005.png", "frame_0007.png", "frame_0009.png"],
            zip.Entries.Select(e => e.Name).ToArray());
    }

    [Fact]
    public async Task LiveApiKeyRevocation_FromExternalProcess_TakesEffectWithoutRestart()
    {
        using var factory = CreateFactory(disableWorkers: true, out var secretsPath);
        var client = factory.CreateClient();

        // Simulate external CLI process creating and later revoking an API key
        var cliStore = new FileSecretStore(Options.Create(new SecurityOptions { SecretsFilePath = secretsPath }));
        var (keyId, apiKey) = await cliStore.CreateApiKeyAsync("ExternalCliClient");
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var okResp = await client.GetAsync("/api/jobs");
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        // Revoke via external store while server is still running
        Assert.True(await cliStore.RevokeApiKeyAsync(keyId));

        var revokedResp = await client.GetAsync("/api/jobs");
        Assert.Equal(HttpStatusCode.Unauthorized, revokedResp.StatusCode);
    }

    [Fact]
    public async Task RequireHttpsEnabled_RejectsPlainHttpApiCalls_AndRedirectsDashboardToConfiguredHttpsPort()
    {
        using var factory = CreateFactory(disableWorkers: true, out _, requireHttps: true, httpsPort: 5001);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // API rejects plain HTTP with 426 Upgrade Required
        var apiResp = await client.GetAsync("http://localhost:5000/api/jobs");
        Assert.Equal(HttpStatusCode.UpgradeRequired, apiResp.StatusCode);

        // Browser route redirects to configured HTTPS port 5001 (NOT 5000!)
        var loginResp = await client.GetAsync("http://localhost:5000/login");
        Assert.Equal(HttpStatusCode.TemporaryRedirect, loginResp.StatusCode);
        Assert.Equal("https://localhost:5001/login", loginResp.Headers.Location?.ToString());
    }

    [Fact]
    public async Task LegacyDatabaseUpgrade_FromEnsureCreatedSchema_SucceedsWithBackupAndAddsColumns()
    {
        var dbPath = Path.Combine(_tempDir, $"legacy_{Guid.NewGuid():N}.db");
        var legacyJobId = Guid.NewGuid();

        // Create legacy v1 schema WITHOUT __EFMigrationsHistory and WITHOUT ExpectedWidth/ExpectedHeight
        await using (var rawConn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await rawConn.OpenAsync();
            await using var cmd = rawConn.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE "RenderJobs" (
                    "Id" TEXT NOT NULL PRIMARY KEY,
                    "Name" TEXT NOT NULL,
                    "Status" TEXT NOT NULL,
                    "Priority" INTEGER NOT NULL,
                    "BlenderProfileKey" TEXT NOT NULL,
                    "BlenderVersion" TEXT NULL,
                    "ComputeDevice" TEXT NOT NULL,
                    "ResolvedBackend" TEXT NULL,
                    "DeviceFallbackReason" TEXT NULL,
                    "FrameStart" INTEGER NOT NULL,
                    "FrameEnd" INTEGER NOT NULL,
                    "FrameStep" INTEGER NOT NULL,
                    "ChunkSize" INTEGER NOT NULL,
                    "OutputFormat" TEXT NOT NULL,
                    "ColorDepth" INTEGER NOT NULL,
                    "RequestedOverridesJson" TEXT NULL,
                    "EffectiveSettingsJson" TEXT NULL,
                    "ScenePackageType" TEXT NOT NULL,
                    "SceneEntryRelativePath" TEXT NULL,
                    "SceneCandidatesJson" TEXT NULL,
                    "StorageDirectory" TEXT NOT NULL,
                    "UploadedBytes" INTEGER NOT NULL,
                    "CreatedAtUtc" TEXT NOT NULL,
                    "QueuedAtUtc" TEXT NULL,
                    "StartedAtUtc" TEXT NULL,
                    "CompletedAtUtc" TEXT NULL,
                    "ErrorMessage" TEXT NULL,
                    "MissingAssetsJson" TEXT NULL
                );
                INSERT INTO "RenderJobs" (
                    "Id", "Name", "Status", "Priority", "BlenderProfileKey", "ComputeDevice",
                    "FrameStart", "FrameEnd", "FrameStep", "ChunkSize", "OutputFormat", "ColorDepth",
                    "ScenePackageType", "StorageDirectory", "UploadedBytes", "CreatedAtUtc"
                ) VALUES (
                    '{legacyJobId.ToString().ToUpperInvariant()}', 'LegacyJob', 'Draft', 0, '5.3', 'Auto',
                    1, 1, 1, 1, 'Png', 8,
                    'None', '{legacyJobId:N}', 0, '2026-12-18 10:00:00'
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var options = new DbContextOptionsBuilder<RenderServerDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;

        await using (var db = new RenderServerDbContext(options))
        {
            await DatabaseMigrationHelper.MigrateSafelyAsync(db, NullLogger.Instance);
            // Must be idempotent on second run
            await DatabaseMigrationHelper.MigrateSafelyAsync(db, NullLogger.Instance);

            var migratedJob = await db.Jobs.SingleAsync(j => j.Id == legacyJobId);
            Assert.Equal("LegacyJob", migratedJob.Name);
            Assert.Null(migratedJob.ExpectedWidth);
            Assert.Null(migratedJob.ExpectedHeight);
        }

        // Verify a backup file was created prior to schema upgrade and actually contains the legacy row
        var backups = Directory.GetFiles(_tempDir, Path.GetFileName(dbPath) + ".pre-migration-*.bak");
        Assert.NotEmpty(backups);
        await using (var backupConn = new SqliteConnection($"Data Source={backups[0]};Pooling=False"))
        {
            await backupConn.OpenAsync();
            await using var countCmd = backupConn.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM \"RenderJobs\";";
            var count = Convert.ToInt64(await countCmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(1, count);
        }
    }

    [Fact]
    public async Task LegacyDatabaseUpgrade_AfterPriorFailedUpgradeWithEmptyHistoryTable_AndUncheckpointedWal_SucceedsAndPreservesBackupData()
    {
        var dbPath = Path.Combine(_tempDir, $"legacy_wal_failed_{Guid.NewGuid():N}.db");
        var legacyJobId = Guid.NewGuid();

        // Simulate legacy DB in WAL mode with uncheckpointed data AND an empty __EFMigrationsHistory table left behind by a prior failed upgrade
        await using var setupConn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await setupConn.OpenAsync();
        await using (var cmd = setupConn.CreateCommand())
        {
            cmd.CommandText = $"""
                PRAGMA journal_mode=WAL;
                PRAGMA wal_autocheckpoint=0;
                CREATE TABLE "RenderJobs" (
                    "Id" TEXT NOT NULL PRIMARY KEY,
                    "Name" TEXT NOT NULL,
                    "Status" TEXT NOT NULL,
                    "Priority" INTEGER NOT NULL,
                    "BlenderProfileKey" TEXT NOT NULL,
                    "BlenderVersion" TEXT NULL,
                    "ComputeDevice" TEXT NOT NULL,
                    "ResolvedBackend" TEXT NULL,
                    "DeviceFallbackReason" TEXT NULL,
                    "FrameStart" INTEGER NOT NULL,
                    "FrameEnd" INTEGER NOT NULL,
                    "FrameStep" INTEGER NOT NULL,
                    "ChunkSize" INTEGER NOT NULL,
                    "OutputFormat" TEXT NOT NULL,
                    "ColorDepth" INTEGER NOT NULL,
                    "RequestedOverridesJson" TEXT NULL,
                    "EffectiveSettingsJson" TEXT NULL,
                    "ScenePackageType" TEXT NOT NULL,
                    "SceneEntryRelativePath" TEXT NULL,
                    "SceneCandidatesJson" TEXT NULL,
                    "StorageDirectory" TEXT NOT NULL,
                    "UploadedBytes" INTEGER NOT NULL,
                    "CreatedAtUtc" TEXT NOT NULL,
                    "QueuedAtUtc" TEXT NULL,
                    "StartedAtUtc" TEXT NULL,
                    "CompletedAtUtc" TEXT NULL,
                    "ErrorMessage" TEXT NULL,
                    "MissingAssetsJson" TEXT NULL
                );
                CREATE TABLE "__EFMigrationsHistory" (
                    "MigrationId" TEXT NOT NULL PRIMARY KEY,
                    "ProductVersion" TEXT NOT NULL
                );
                INSERT INTO "RenderJobs" (
                    "Id", "Name", "Status", "Priority", "BlenderProfileKey", "ComputeDevice",
                    "FrameStart", "FrameEnd", "FrameStep", "ChunkSize", "OutputFormat", "ColorDepth",
                    "ScenePackageType", "StorageDirectory", "UploadedBytes", "CreatedAtUtc"
                ) VALUES (
                    '{legacyJobId.ToString().ToUpperInvariant()}', 'WalUncheckpointedJob', 'Draft', 0, '5.3', 'Auto',
                    1, 1, 1, 1, 'Png', 8,
                    'None', '{legacyJobId:N}', 0, '2026-12-18 10:00:00'
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        // Keep setupConn open while migrating so SQLite cannot passively checkpoint the WAL before BackupDatabase() runs
        var options = new DbContextOptionsBuilder<RenderServerDbContext>()
            .UseSqlite($"Data Source={dbPath};Pooling=False")
            .Options;

        await using (var db = new RenderServerDbContext(options))
        {
            await DatabaseMigrationHelper.MigrateSafelyAsync(db, NullLogger.Instance);
            var migratedJob = await db.Jobs.SingleAsync(j => j.Id == legacyJobId);
            Assert.Equal("WalUncheckpointedJob", migratedJob.Name);
        }

        // Verify the native SQLite backup actually captured the committed WAL row (1 job, NOT 0!)
        var backups = Directory.GetFiles(_tempDir, Path.GetFileName(dbPath) + ".pre-migration-*.bak");
        Assert.NotEmpty(backups);
        await using (var backupConn = new SqliteConnection($"Data Source={backups[0]};Pooling=False"))
        {
            await backupConn.OpenAsync();
            await using var countCmd = backupConn.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM \"RenderJobs\";";
            var count = Convert.ToInt64(await countCmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(1, count);
        }
    }

    [Fact]
    public async Task CrashRecovery_WhenTamperedFileIsLocked_BlocksDownloadsAndLockedRetry_ThenQuarantinesAndRerendersOnUnlockedRetry()
    {
        using var factory = CreateFactory(disableWorkers: true, out _);
        var client = factory.CreateClient();
        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("QuarantineFlowClient");
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        using var scope = factory.Services.CreateScope();
        var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
        var queue = scope.ServiceProvider.GetRequiredService<IRenderTaskQueue>();
        var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();

        var job = await jobService.CreateJobAsync(new CreateJobRequest(
            "LockedQuarantineFullFlowTest", 5, "mock-blender", "CPU", 1, 5, 2, 3, "PNG", 8));
        await using (var ms = new MemoryStream(Encoding.ASCII.GetBytes("BLENDER-v503_lock")))
        {
            await jobService.UploadSceneAsync(job.Summary.Id, "scene.blend", ms, ms.Length, null);
        }

        await jobService.EnqueueJobAsync(job.Summary.Id, null);
        await jobService.ProcessValidationAsync(job.Summary.Id);

        var claimed = await queue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.NotNull(claimed);
        var attemptDir = storage.GetAttemptDirectory(claimed.StorageDirectory, claimed.TaskId, claimed.AttemptId);

        var frame1Bytes = BuildValidCompletePng(64, 64, seed: 11);
        var frame3GenuineBytes = BuildValidCompletePng(64, 64, seed: 33);
        var frame5Bytes = BuildValidCompletePng(64, 64, seed: 55);
        var genuineSha3 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(frame3GenuineBytes));

        Guid art3Id = Guid.Empty;
        string frame1AbsPath = string.Empty;
        string frame3PubPath = string.Empty;
        foreach (var (f, bytes) in new[] { (1, frame1Bytes), (3, frame3GenuineBytes), (5, frame5Bytes) })
        {
            var fp = Path.Combine(attemptDir, FramePlanner.FormatFrameFileName(f, Domain.Enums.RenderOutputFormat.Png));
            await File.WriteAllBytesAsync(fp, bytes);
            var pub = await storage.VerifyAndPublishFrameAsync(claimed.StorageDirectory, claimed.AttemptId, f, Domain.Enums.RenderOutputFormat.Png, fp, null, 64, 64, CancellationToken.None);
            var regId = await queue.RegisterPublishedArtifactAsync(claimed.JobId, claimed.TaskId, claimed.AttemptId, pub!, CancellationToken.None);
            var abs = Path.Combine(storage.GetJobRootPath(claimed.StorageDirectory), pub!.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (f == 1) frame1AbsPath = abs;
            if (f == 3) { art3Id = regId!.Value; frame3PubPath = abs; }
        }

        // Tamper frame 3 with a valid copy of frame 1 AND block quarantine relocation (OS-aware:
        // Windows open handle blocks File.Move; Linux POSIX rename() ignores open handles, so we remove
        // write permission on the parent directory while keeping read access intact).
        File.Copy(frame1AbsPath, frame3PubPath, overwrite: true);

        using (CrossPlatformQuarantineBlocker.Lock(frame3PubPath))
        {
            await queue.RunStartupRecoveryAsync(CancellationToken.None);

            // 1. Persisted QuarantinePending state blocks claiming, single download, preview, ZIP download, AND locked retry!
            Assert.Null(await queue.ClaimNextTaskAsync(CancellationToken.None));

            var detailLocked = await jobService.GetJobDetailAsync(job.Summary.Id);
            Assert.Equal("Failed", detailLocked.Summary.Status);
            Assert.Equal(2, detailLocked.Summary.CompletedFrames);
            Assert.Equal("Failed", detailLocked.Tasks[0].Status);
            var art3Locked = detailLocked.Artifacts.Single(a => a.FrameNumber == 3);
            Assert.Equal("QuarantinePending", art3Locked.IntegrityStatus);
            Assert.Equal(genuineSha3, art3Locked.Sha256);

            // Single download of damaged frame MUST be blocked (409 Conflict)
            var singleDlResp = await client.GetAsync($"/api/jobs/{job.Summary.Id}/artifacts/{art3Id}");
            Assert.Equal(HttpStatusCode.Conflict, singleDlResp.StatusCode);

            // Preview download of damaged frame MUST be blocked (409 Conflict)
            var previewDlResp = await client.GetAsync($"/api/jobs/{job.Summary.Id}/artifacts/{art3Id}/preview");
            Assert.Equal(HttpStatusCode.Conflict, previewDlResp.StatusCode);

            // ZIP download containing damaged frame MUST be blocked (409 Conflict)
            var zipDlResp = await client.GetAsync($"/api/jobs/{job.Summary.Id}/artifacts/download");
            Assert.Equal(HttpStatusCode.Conflict, zipDlResp.StatusCode);

            // Manual Retry while file is STILL locked MUST fail with 409 Conflict and keep task Failed
            var lockedRetryResp = await client.PostAsJsonAsync($"/api/jobs/{job.Summary.Id}/retry", new RetryJobRequest());
            Assert.Equal(HttpStatusCode.Conflict, lockedRetryResp.StatusCode);
            Assert.Equal("Failed", (await jobService.GetJobDetailAsync(job.Summary.Id)).Summary.Status);
        }

        // 2. Lock released! Even before retry, QuarantinePending MUST still persist and block downloads
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"/api/jobs/{job.Summary.Id}/artifacts/{art3Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"/api/jobs/{job.Summary.Id}/artifacts/download")).StatusCode);

        // 3. Manual Retry after lock release MUST quarantine tampered file, remove QuarantinePending record, and re-queue task!
        var retryResp = await client.PostAsJsonAsync($"/api/jobs/{job.Summary.Id}/retry", new RetryJobRequest());
        Assert.Equal(HttpStatusCode.OK, retryResp.StatusCode);

        var quarantineDir = Path.Combine(storage.GetJobRootPath(claimed.StorageDirectory), "quarantine");
        Assert.True(Directory.Exists(quarantineDir));
        Assert.NotEmpty(Directory.GetFiles(quarantineDir, "*frame_0003.png"));
        Assert.False(File.Exists(frame3PubPath));

        // 4. Claim MUST request ONLY frame [3] (NOT complete immediately!)
        var resumed = await queue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.NotNull(resumed);
        Assert.Equal([3], resumed.PendingFrames);

        // 5. Re-render genuine frame 3 and complete -> genuine bytes, genuine SHA-256, and both downloads succeed!
        var attemptDir2 = storage.GetAttemptDirectory(resumed.StorageDirectory, resumed.TaskId, resumed.AttemptId);
        var fp3Fresh = Path.Combine(attemptDir2, "frame_0003.png");
        await File.WriteAllBytesAsync(fp3Fresh, frame3GenuineBytes);
        var pub3Fresh = await storage.VerifyAndPublishFrameAsync(resumed.StorageDirectory, resumed.AttemptId, 3, Domain.Enums.RenderOutputFormat.Png, fp3Fresh, null, 64, 64, CancellationToken.None);
        Assert.NotNull(pub3Fresh);
        var newArt3Id = await queue.RegisterPublishedArtifactAsync(resumed.JobId, resumed.TaskId, resumed.AttemptId, pub3Fresh, CancellationToken.None);
        Assert.NotNull(newArt3Id);
        await queue.CompleteAttemptAsync(resumed.JobId, resumed.TaskId, resumed.AttemptId, new RenderExecutionResult(true, false, false, 0, null, null, null), CancellationToken.None);

        var finalDetail = await jobService.GetJobDetailAsync(job.Summary.Id);
        Assert.Equal("Completed", finalDetail.Summary.Status);
        Assert.Equal(3, finalDetail.Summary.CompletedFrames);
        Assert.Equal("Valid", finalDetail.Artifacts.Single(a => a.FrameNumber == 3).IntegrityStatus);
        Assert.Equal(genuineSha3, finalDetail.Artifacts.Single(a => a.FrameNumber == 3).Sha256);

        var downloadedFrame3 = await client.GetByteArrayAsync($"/api/jobs/{job.Summary.Id}/artifacts/{newArt3Id}");
        Assert.Equal(frame3GenuineBytes, downloadedFrame3);

        var zipBytes = await client.GetByteArrayAsync($"/api/jobs/{job.Summary.Id}/artifacts/download");
        using var zipMs = new MemoryStream(zipBytes);
        using var zip = new ZipArchive(zipMs, ZipArchiveMode.Read);
        Assert.Equal(3, zip.Entries.Count);
    }

    [Fact]
    public async Task MigrationUpgrade_MarksPreExistingFailedJobArtifactsUnverified_BlocksDownloads_AndVerifiesOnStartup()
    {
        var dbPath = Path.Combine(_tempDir, $"upgrade_unverified_{Guid.NewGuid():N}.db");
        var storageRoot = Path.Combine(_tempDir, $"jobs_unverified_{Guid.NewGuid():N}");
        var secretsPath = Path.Combine(_tempDir, $"secrets_unverified_{Guid.NewGuid():N}", "auth.json");
        var dpPath = Path.Combine(_tempDir, $"dp_unverified_{Guid.NewGuid():N}");

        var jobId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var art1Id = Guid.NewGuid();
        var art3Id = Guid.NewGuid();
        var storageDir = jobId.ToString("N");

        var frame1Bytes = BuildValidCompletePng(64, 64, seed: 11);
        var frame3GenuineBytes = BuildValidCompletePng(64, 64, seed: 33);
        var sha1 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(frame1Bytes));
        var sha3 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(frame3GenuineBytes));

        var pubDir = Path.Combine(storageRoot, storageDir, "published");
        Directory.CreateDirectory(pubDir);
        await File.WriteAllBytesAsync(Path.Combine(pubDir, "frame_0001.png"), frame1Bytes);
        // Frame 3 on disk is tampered (copy of Frame 1!) while DB holds Frame 3's original SHA-256
        await File.WriteAllBytesAsync(Path.Combine(pubDir, "frame_0003.png"), frame1Bytes);

        // Create a v1-migrated database (at InitialCreate ONLY, BEFORE AddArtifactIntegrityStatus) with a Failed job
        await using (var rawConn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await rawConn.OpenAsync();
            await using var cmd = rawConn.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE "__EFMigrationsHistory" ("MigrationId" TEXT NOT NULL PRIMARY KEY, "ProductVersion" TEXT NOT NULL);
                INSERT INTO "__EFMigrationsHistory" VALUES ('20261218114500_InitialCreate', '10.0.16');
                CREATE TABLE "RenderJobs" (
                    "Id" TEXT NOT NULL PRIMARY KEY, "Name" TEXT NOT NULL, "Status" TEXT NOT NULL, "Priority" INTEGER NOT NULL,
                    "BlenderProfileKey" TEXT NOT NULL, "BlenderVersion" TEXT NULL, "ComputeDevice" TEXT NOT NULL,
                    "ResolvedBackend" TEXT NULL, "DeviceFallbackReason" TEXT NULL,
                    "FrameStart" INTEGER NOT NULL, "FrameEnd" INTEGER NOT NULL, "FrameStep" INTEGER NOT NULL, "ChunkSize" INTEGER NOT NULL,
                    "OutputFormat" TEXT NOT NULL, "ColorDepth" INTEGER NOT NULL,
                    "RequestedOverridesJson" TEXT NULL, "EffectiveSettingsJson" TEXT NULL,
                    "ExpectedWidth" INTEGER NULL, "ExpectedHeight" INTEGER NULL,
                    "ScenePackageType" TEXT NOT NULL, "SceneEntryRelativePath" TEXT NULL, "SceneCandidatesJson" TEXT NULL,
                    "StorageDirectory" TEXT NOT NULL, "UploadedBytes" INTEGER NOT NULL,
                    "CreatedAtUtc" TEXT NOT NULL, "QueuedAtUtc" TEXT NULL, "StartedAtUtc" TEXT NULL, "CompletedAtUtc" TEXT NULL,
                    "ErrorMessage" TEXT NULL, "MissingAssetsJson" TEXT NULL
                );
                CREATE TABLE "JobEvents" ("Id" TEXT NOT NULL PRIMARY KEY, "JobId" TEXT NOT NULL, "Status" TEXT NOT NULL, "CreatedAtUtc" TEXT NOT NULL, "Reason" TEXT NULL);
                CREATE TABLE "RenderTasks" (
                    "Id" TEXT NOT NULL PRIMARY KEY, "JobId" TEXT NOT NULL, "SequenceNumber" INTEGER NOT NULL, "FrameNumbersJson" TEXT NOT NULL,
                    "Status" TEXT NOT NULL, "ActiveAttemptId" TEXT NULL, "RetryCount" INTEGER NOT NULL, "CurrentFrame" INTEGER NULL,
                    "ProgressPercent" REAL NOT NULL, "StartedAtUtc" TEXT NULL, "CompletedAtUtc" TEXT NULL, "ErrorMessage" TEXT NULL
                );
                CREATE TABLE "RenderAttempts" (
                    "Id" TEXT NOT NULL PRIMARY KEY, "TaskId" TEXT NOT NULL, "Status" TEXT NOT NULL, "BlenderVersion" TEXT NOT NULL,
                    "DeviceInfoJson" TEXT NULL, "EffectiveSettingsJson" TEXT NULL, "LogFilePath" TEXT NOT NULL,
                    "StartedAtUtc" TEXT NOT NULL, "LastProgressAtUtc" TEXT NULL, "EndedAtUtc" TEXT NULL, "ExitCode" INTEGER NULL, "ErrorMessage" TEXT NULL
                );
                CREATE TABLE "JobArtifacts" (
                    "Id" TEXT NOT NULL PRIMARY KEY, "JobId" TEXT NOT NULL, "AttemptId" TEXT NOT NULL, "FrameNumber" INTEGER NOT NULL,
                    "FileName" TEXT NOT NULL, "RelativePath" TEXT NOT NULL, "ContentType" TEXT NOT NULL, "SizeBytes" INTEGER NOT NULL,
                    "Sha256" TEXT NOT NULL, "Width" INTEGER NOT NULL, "Height" INTEGER NOT NULL,
                    "PreviewStatus" TEXT NOT NULL, "PreviewRelativePath" TEXT NULL, "PreviewError" TEXT NULL, "CreatedAtUtc" TEXT NOT NULL
                );
                INSERT INTO "RenderJobs" VALUES (
                    '{jobId.ToString().ToUpperInvariant()}', 'MigratedFailedJob', 'Failed', 0, 'mock-blender', '5.3.1', 'Cpu', 'CPU', NULL,
                    1, 3, 2, 2, 'Png', 8, NULL, NULL, 64, 64, 'SingleBlend', 'scene.blend', '["scene.blend"]', '{storageDir}', 100,
                    '2026-12-18 10:00:00', '2026-12-18 10:00:01', '2026-12-18 10:00:02', '2026-12-18 10:00:10', 'Old failure', NULL
                );
                INSERT INTO "RenderTasks" VALUES (
                    '{taskId.ToString().ToUpperInvariant()}', '{jobId.ToString().ToUpperInvariant()}', 1, '[1,3]', 'Failed', NULL, 0, 3, 50.0,
                    '2026-12-18 10:00:02', '2026-12-18 10:00:10', 'Old failure'
                );
                INSERT INTO "RenderAttempts" VALUES (
                    '{attemptId.ToString().ToUpperInvariant()}', '{taskId.ToString().ToUpperInvariant()}', 'Failed', '5.3.1', NULL, NULL,
                    'logs/a.log', '2026-12-18 10:00:02', '2026-12-18 10:00:05', '2026-12-18 10:00:10', 1, 'Old failure'
                );
                INSERT INTO "JobArtifacts" VALUES (
                    '{art1Id.ToString().ToUpperInvariant()}', '{jobId.ToString().ToUpperInvariant()}', '{attemptId.ToString().ToUpperInvariant()}', 1,
                    'frame_0001.png', 'published/frame_0001.png', 'image/png', {frame1Bytes.Length}, '{sha1}', 64, 64, 'Available', 'published/frame_0001.png', NULL, '2026-12-18 10:00:03'
                );
                INSERT INTO "JobArtifacts" VALUES (
                    '{art3Id.ToString().ToUpperInvariant()}', '{jobId.ToString().ToUpperInvariant()}', '{attemptId.ToString().ToUpperInvariant()}', 3,
                    'frame_0003.png', 'published/frame_0003.png', 'image/png', {frame3GenuineBytes.Length}, '{sha3}', 64, 64, 'Available', 'published/frame_0003.png', NULL, '2026-12-18 10:00:04'
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("Security:RequireHttps", "false");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["RenderServer:DisableBackgroundWorkers"] = "true",
                    ["Security:RequireHttps"] = "false",
                    ["Storage:RootPath"] = storageRoot,
                    ["Storage:DatabasePath"] = dbPath,
                    ["Storage:MinFreeBytes"] = "1048576",
                    ["Security:SecretsFilePath"] = secretsPath,
                    ["Security:DataProtectionKeysPath"] = dpPath,
                    ["Blender:DefaultProfile"] = "mock-blender",
                    ["Blender:Profiles:mock-blender:DisplayName"] = "Mock Blender 5.3",
                    ["Blender:Profiles:mock-blender:ExecutablePath"] = "mock-blender.exe"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.RemoveAll<IRenderExecutor>();
                services.AddSingleton<IBlenderProfileResolver, FakeBlenderProfileResolver>();
                services.AddSingleton<IRenderExecutor, FakeRenderExecutor>();
            });
        });

        var client = factory.CreateClient();
        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("UpgradeTestClient");
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        // Immediately after migration (BEFORE startup verification): pre-existing artifacts MUST be Unverified & blocked from download!
        var preRecoveryDetail = await client.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
        Assert.NotNull(preRecoveryDetail);
        Assert.All(preRecoveryDetail.Artifacts, a => Assert.Equal("Unverified", a.IntegrityStatus));
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"/api/jobs/{jobId}/artifacts/{art3Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"/api/jobs/{jobId}/artifacts/download")).StatusCode);

        // Now run Startup Recovery -> Frame 1 promoted to Valid, tampered Frame 3 quarantined & removed (never downloadable!)
        var queue = factory.Services.GetRequiredService<IRenderTaskQueue>();
        await queue.RunStartupRecoveryAsync(CancellationToken.None);

        var postRecoveryDetail = await client.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
        Assert.NotNull(postRecoveryDetail);
        Assert.Single(postRecoveryDetail.Artifacts);
        Assert.Equal(1, postRecoveryDetail.Artifacts[0].FrameNumber);
        Assert.Equal("Valid", postRecoveryDetail.Artifacts[0].IntegrityStatus);

        // Frame 3 was quarantined and can no longer be downloaded; Frame 1 is Valid and downloadable!
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/jobs/{jobId}/artifacts/{art3Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/jobs/{jobId}/artifacts/{art1Id}")).StatusCode);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(storageRoot, storageDir, "quarantine"), "*frame_0003.png"));
    }

    [Fact]
    public async Task CrashRecovery_QuarantinesTamperedArtifact_SoReRenderPublishesGenuineImage()
    {
        using var factory = CreateFactory(disableWorkers: true, out _);
        using var scope = factory.Services.CreateScope();

        var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
        var queue = scope.ServiceProvider.GetRequiredService<IRenderTaskQueue>();
        var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();

        var job = await jobService.CreateJobAsync(new CreateJobRequest(
            "QuarantineTest", 5, "mock-blender", "CPU", 1, 5, 2, 3, "PNG", 8));
        await using (var ms = new MemoryStream(Encoding.ASCII.GetBytes("BLENDER-v503_quar")))
        {
            await jobService.UploadSceneAsync(job.Summary.Id, "scene.blend", ms, ms.Length, null);
        }

        await jobService.EnqueueJobAsync(job.Summary.Id, null);
        await jobService.ProcessValidationAsync(job.Summary.Id);

        // Claim task [1,3,5], publish frames 1, 3, 5 with distinct pixel content
        var claimed = await queue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.NotNull(claimed);
        var attemptDir = storage.GetAttemptDirectory(claimed.StorageDirectory, claimed.TaskId, claimed.AttemptId);

        var frame1Bytes = BuildValidCompletePng(64, 64, seed: 11);
        var frame3GenuineBytes = BuildValidCompletePng(64, 64, seed: 33);
        var frame5Bytes = BuildValidCompletePng(64, 64, seed: 55);

        string frame1AbsPath = string.Empty;
        string frame3PubPath = string.Empty;
        foreach (var (f, bytes) in new[] { (1, frame1Bytes), (3, frame3GenuineBytes), (5, frame5Bytes) })
        {
            var fp = Path.Combine(attemptDir, FramePlanner.FormatFrameFileName(f, Domain.Enums.RenderOutputFormat.Png));
            await File.WriteAllBytesAsync(fp, bytes);
            var pub = await storage.VerifyAndPublishFrameAsync(claimed.StorageDirectory, claimed.AttemptId, f, Domain.Enums.RenderOutputFormat.Png, fp, null, 64, 64, CancellationToken.None);
            await queue.RegisterPublishedArtifactAsync(claimed.JobId, claimed.TaskId, claimed.AttemptId, pub!, CancellationToken.None);
            var abs = Path.Combine(storage.GetJobRootPath(claimed.StorageDirectory), pub!.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (f == 1) frame1AbsPath = abs;
            if (f == 3) frame3PubPath = abs;
        }

        // Tamper with frame 3 by overwriting it with a structurally valid copy of frame 1 BEFORE crash!
        File.Copy(frame1AbsPath, frame3PubPath, overwrite: true);

        // Simulate crash + restart -> Startup Recovery must detect SHA-256 mismatch and QUARANTINE frame 3!
        await queue.RunStartupRecoveryAsync(CancellationToken.None);

        var quarantineDir = Path.Combine(storage.GetJobRootPath(claimed.StorageDirectory), "quarantine");
        Assert.True(Directory.Exists(quarantineDir));
        Assert.NotEmpty(Directory.GetFiles(quarantineDir, "*frame_0003.png"));
        Assert.False(File.Exists(frame3PubPath));

        // Re-claim must request ONLY frame [3]
        var resumed = await queue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.NotNull(resumed);
        Assert.Equal([3], resumed.PendingFrames);

        // Render genuine frame 3 and publish -> MUST contain genuine frame 3 bytes & SHA-256, NOT frame 1!
        var attemptDir2 = storage.GetAttemptDirectory(resumed.StorageDirectory, resumed.TaskId, resumed.AttemptId);
        var fp3New = Path.Combine(attemptDir2, "frame_0003.png");
        await File.WriteAllBytesAsync(fp3New, frame3GenuineBytes);
        var pub3New = await storage.VerifyAndPublishFrameAsync(resumed.StorageDirectory, resumed.AttemptId, 3, Domain.Enums.RenderOutputFormat.Png, fp3New, null, 64, 64, CancellationToken.None);
        Assert.NotNull(pub3New);
        await queue.RegisterPublishedArtifactAsync(resumed.JobId, resumed.TaskId, resumed.AttemptId, pub3New, CancellationToken.None);
        await queue.CompleteAttemptAsync(resumed.JobId, resumed.TaskId, resumed.AttemptId, new RenderExecutionResult(true, false, false, 0, null, null, null), CancellationToken.None);

        var newFrame3AbsPath = Path.Combine(storage.GetJobRootPath(resumed.StorageDirectory), pub3New.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var actualBytesOnDisk = await File.ReadAllBytesAsync(newFrame3AbsPath);
        Assert.Equal(frame3GenuineBytes, actualBytesOnDisk);
        var expectedSha3 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(frame3GenuineBytes));
        var finalDetail = await jobService.GetJobDetailAsync(job.Summary.Id);
        Assert.Equal("Completed", finalDetail.Summary.Status);
        Assert.Equal(expectedSha3, finalDetail.Artifacts.Single(a => a.FrameNumber == 3).Sha256);
    }

    [Fact]
    public async Task ZipDownload_WhenArtifactMissingOnDisk_ReturnsConflictErrorInsteadOfSilentSkip()
    {
        using var factory = CreateFactory(disableWorkers: false, out _);
        var client = factory.CreateClient();
        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("ZipIntegrityClient");
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var createResp = await client.PostAsJsonAsync("/api/jobs", new CreateJobRequest(
            "ZipMissingTest", 0, "mock-blender", "CPU", 1, 2, 1, 2, "PNG", 8));
        var created = await createResp.Content.ReadFromJsonAsync<JobDetailDto>();
        var jobId = created!.Summary.Id;

        using var uploadContent = new ByteArrayContent(Encoding.ASCII.GetBytes("BLENDER-v503_zip"));
        uploadContent.Headers.Add("X-File-Name", "scene.blend");
        await client.PutAsync($"/api/jobs/{jobId}/scene", uploadContent);
        await client.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var d = await client.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
            if (d?.Summary.Status == "Completed") break;
            await Task.Delay(100);
        }

        // Delete frame 2 from disk behind the server's back
        var storage = factory.Services.GetRequiredService<IJobStorage>();
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var art2 = await db.Artifacts.SingleAsync(a => a.JobId == jobId && a.FrameNumber == 2);
            var frame2Path = Path.Combine(storage.GetJobRootPath(jobId.ToString("N")), art2.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.Delete(frame2Path);
        }

        var zipResp = await client.GetAsync($"/api/jobs/{jobId}/artifacts/download");
        Assert.Equal(HttpStatusCode.Conflict, zipResp.StatusCode);
    }

    [Fact]
    public async Task GracefulHostShutdown_MarksAttemptInterruptedAndRequeuesTaskInsteadOfCancelling()
    {
        using var factory = CreateFactory(disableWorkers: true, out _);
        using var scope = factory.Services.CreateScope();

        var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
        var queue = scope.ServiceProvider.GetRequiredService<IRenderTaskQueue>();
        var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();

        var job = await jobService.CreateJobAsync(new CreateJobRequest(
            "GracefulShutdownTest", 5, "mock-blender", "CPU", 1, 3, 1, 3, "PNG", 8));
        await using (var ms = new MemoryStream(Encoding.ASCII.GetBytes("BLENDER-v503_shutdown")))
        {
            await jobService.UploadSceneAsync(job.Summary.Id, "scene.blend", ms, ms.Length, null);
        }

        await jobService.EnqueueJobAsync(job.Summary.Id, null);
        await jobService.ProcessValidationAsync(job.Summary.Id);

        var claimed = await queue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.NotNull(claimed);

        // Publish frame 1, then simulate regular Windows Service shutdown during frame 2
        var attemptDir = storage.GetAttemptDirectory(claimed.StorageDirectory, claimed.TaskId, claimed.AttemptId);
        var frame1Path = Path.Combine(attemptDir, "frame_0001.png");
        await File.WriteAllBytesAsync(frame1Path, BuildValidCompletePng(64, 64));
        var pub1 = await storage.VerifyAndPublishFrameAsync(claimed.StorageDirectory, claimed.AttemptId, 1, Domain.Enums.RenderOutputFormat.Png, frame1Path, null, 64, 64, CancellationToken.None);
        await queue.RegisterPublishedArtifactAsync(claimed.JobId, claimed.TaskId, claimed.AttemptId, pub1!, CancellationToken.None);

        await queue.CompleteAttemptAsync(
            claimed.JobId,
            claimed.TaskId,
            claimed.AttemptId,
            new RenderExecutionResult(false, WasCancelled: false, IsTransientFailure: true, ExitCode: null, null, null, "Host-Shutdown", WasHostShutdown: true),
            CancellationToken.None);

        var afterShutdown = await jobService.GetJobDetailAsync(job.Summary.Id);
        Assert.Equal("Queued", afterShutdown.Summary.Status);
        Assert.Single(afterShutdown.Tasks);
        Assert.Equal("Queued", afterShutdown.Tasks[0].Status);
        Assert.Equal("Interrupted", afterShutdown.Tasks[0].Attempts[0].Status);
        Assert.Equal(0, afterShutdown.Tasks[0].RetryCount);

        // After restart, claiming the task resumes ONLY frames [2, 3]!
        var resumed = await queue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.NotNull(resumed);
        Assert.Equal([2, 3], resumed.PendingFrames);
    }

    [Fact]
    public async Task CrashRecovery_RequeuesCompletedTaskWithMissingArtifact_AndPreservesValidFrames_AndDoesNotRestartCancelled()
    {
        using var factory = CreateFactory(disableWorkers: true, out _);
        using var scope = factory.Services.CreateScope();

        var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
        var queue = scope.ServiceProvider.GetRequiredService<IRenderTaskQueue>();
        var storage = scope.ServiceProvider.GetRequiredService<IJobStorage>();

        // Create and validate job [1,3,5] and [7,9]
        var job = await jobService.CreateJobAsync(new CreateJobRequest(
            "RecoveryTest", 5, "mock-blender", "CPU", 1, 10, 2, 3, "PNG", 8));
        await using (var ms = new MemoryStream(Encoding.ASCII.GetBytes("BLENDER-v503_rec")))
        {
            await jobService.UploadSceneAsync(job.Summary.Id, "scene.blend", ms, ms.Length, null);
        }

        await jobService.EnqueueJobAsync(job.Summary.Id, null);
        await jobService.ProcessValidationAsync(job.Summary.Id);

        // Complete Task #1 ([1,3,5]) fully
        var claimed1 = await queue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.NotNull(claimed1);
        var attemptDir1 = storage.GetAttemptDirectory(claimed1.StorageDirectory, claimed1.TaskId, claimed1.AttemptId);
        Guid? id1 = null;
        string? sha1 = null;
        foreach (var f in claimed1.PendingFrames)
        {
            var fp = Path.Combine(attemptDir1, FramePlanner.FormatFrameFileName(f, Domain.Enums.RenderOutputFormat.Png));
            await File.WriteAllBytesAsync(fp, BuildValidCompletePng(64, 64, (byte)f));
            var pub = await storage.VerifyAndPublishFrameAsync(claimed1.StorageDirectory, claimed1.AttemptId, f, Domain.Enums.RenderOutputFormat.Png, fp, null, 64, 64, CancellationToken.None);
            var regId = await queue.RegisterPublishedArtifactAsync(claimed1.JobId, claimed1.TaskId, claimed1.AttemptId, pub!, CancellationToken.None);
            if (f == 1) { id1 = regId; sha1 = pub!.Sha256; }
        }

        await queue.CompleteAttemptAsync(claimed1.JobId, claimed1.TaskId, claimed1.AttemptId, new RenderExecutionResult(true, false, false, 0, null, null, null), CancellationToken.None);

        // Start Task #2 ([7,9]), publish frame 7, then delete frame 3 (from ALREADY-COMPLETED Task #1!) to simulate disk loss/corruption!
        var claimed2 = await queue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.NotNull(claimed2);
        var attemptDir2 = storage.GetAttemptDirectory(claimed2.StorageDirectory, claimed2.TaskId, claimed2.AttemptId);
        var fp7 = Path.Combine(attemptDir2, "frame_0007.png");
        await File.WriteAllBytesAsync(fp7, BuildValidCompletePng(64, 64, 7));
        var pub7 = await storage.VerifyAndPublishFrameAsync(claimed2.StorageDirectory, claimed2.AttemptId, 7, Domain.Enums.RenderOutputFormat.Png, fp7, null, 64, 64, CancellationToken.None);
        await queue.RegisterPublishedArtifactAsync(claimed2.JobId, claimed2.TaskId, claimed2.AttemptId, pub7!, CancellationToken.None);

        var dbFactoryRec = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using (var dbRec = await dbFactoryRec.CreateDbContextAsync())
        {
            var art3 = await dbRec.Artifacts.SingleAsync(a => a.JobId == claimed1.JobId && a.FrameNumber == 3);
            var frame3PublishedPath = Path.Combine(storage.GetJobRootPath(claimed1.StorageDirectory), art3.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.Delete(frame3PublishedPath);
        }

        // Also create a second job and explicitly cancel it before crash
        var cancelledJob = await jobService.CreateJobAsync(new CreateJobRequest(
            "CancelledJob", 1, "mock-blender", "CPU", 1, 2, 1, 2, "PNG", 8));
        await using (var ms = new MemoryStream(Encoding.ASCII.GetBytes("BLENDER-v503_cancel")))
        {
            await jobService.UploadSceneAsync(cancelledJob.Summary.Id, "scene.blend", ms, ms.Length, null);
        }

        await jobService.EnqueueJobAsync(cancelledJob.Summary.Id, null);
        await jobService.ProcessValidationAsync(cancelledJob.Summary.Id);
        await jobService.CancelJobAsync(cancelledJob.Summary.Id, "Manuell abgebrochen");

        // Simulate crash + restart -> Startup Recovery!
        await queue.RunStartupRecoveryAsync(CancellationToken.None);

        // Recovery MUST re-queue Task #1 (which was Completed!) with ONLY missing frame [3]!
        var resumedTask1 = await queue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.NotNull(resumedTask1);
        Assert.Equal([3], resumedTask1.PendingFrames);

        var dirR1 = storage.GetAttemptDirectory(resumedTask1.StorageDirectory, resumedTask1.TaskId, resumedTask1.AttemptId);
        var fp3 = Path.Combine(dirR1, "frame_0003.png");
        await File.WriteAllBytesAsync(fp3, BuildValidCompletePng(64, 64, 3));
        var pub3 = await storage.VerifyAndPublishFrameAsync(resumedTask1.StorageDirectory, resumedTask1.AttemptId, 3, Domain.Enums.RenderOutputFormat.Png, fp3, null, 64, 64, CancellationToken.None);
        await queue.RegisterPublishedArtifactAsync(resumedTask1.JobId, resumedTask1.TaskId, resumedTask1.AttemptId, pub3!, CancellationToken.None);
        await queue.CompleteAttemptAsync(resumedTask1.JobId, resumedTask1.TaskId, resumedTask1.AttemptId, new RenderExecutionResult(true, false, false, 0, null, null, null), CancellationToken.None);

        // Next claim must resume Task #2 with ONLY missing frame [9]!
        var resumedTask2 = await queue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.NotNull(resumedTask2);
        Assert.Equal([9], resumedTask2.PendingFrames);

        var dirR2 = storage.GetAttemptDirectory(resumedTask2.StorageDirectory, resumedTask2.TaskId, resumedTask2.AttemptId);
        var fp9 = Path.Combine(dirR2, "frame_0009.png");
        await File.WriteAllBytesAsync(fp9, BuildValidCompletePng(64, 64, 9));
        var pub9 = await storage.VerifyAndPublishFrameAsync(resumedTask2.StorageDirectory, resumedTask2.AttemptId, 9, Domain.Enums.RenderOutputFormat.Png, fp9, null, 64, 64, CancellationToken.None);
        await queue.RegisterPublishedArtifactAsync(resumedTask2.JobId, resumedTask2.TaskId, resumedTask2.AttemptId, pub9!, CancellationToken.None);
        await queue.CompleteAttemptAsync(resumedTask2.JobId, resumedTask2.TaskId, resumedTask2.AttemptId, new RenderExecutionResult(true, false, false, 0, null, null, null), CancellationToken.None);

        // Cancelled job must NOT be claimable
        Assert.Null(await queue.ClaimNextTaskAsync(CancellationToken.None));

        var finalDetail = await jobService.GetJobDetailAsync(job.Summary.Id);
        Assert.Equal("Completed", finalDetail.Summary.Status);
        Assert.Equal(5, finalDetail.Artifacts.Count);

        var art1 = finalDetail.Artifacts.Single(a => a.FrameNumber == 1);
        Assert.Equal(id1!.Value, art1.Id);
        Assert.Equal(sha1, art1.Sha256);

        var cancelledDetail = await jobService.GetJobDetailAsync(cancelledJob.Summary.Id);
        Assert.Equal("Cancelled", cancelledDetail.Summary.Status);
    }

    [Fact]
    public async Task GetJobsAsync_OrdersQueuedJobsInExactExecutionOrder()
    {
        using var factory = CreateFactory(disableWorkers: true, out _);
        using var scope = factory.Services.CreateScope();
        var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();

        async Task<Guid> CreateQueuedJobAsync(string name, int priority)
        {
            var j = await jobService.CreateJobAsync(new CreateJobRequest(name, priority, "mock-blender", "CPU", 1, 1, 1, 1, "PNG", 8));
            await using var ms = new MemoryStream(Encoding.ASCII.GetBytes("BLENDER-v503_order"));
            await jobService.UploadSceneAsync(j.Summary.Id, "s.blend", ms, ms.Length, null);
            await jobService.EnqueueJobAsync(j.Summary.Id, null);
            await jobService.ProcessValidationAsync(j.Summary.Id);
            return j.Summary.Id;
        }

        var firstNormal = await CreateQueuedJobAsync("Normal-First", 0);
        await Task.Delay(30);
        var secondNormal = await CreateQueuedJobAsync("Normal-Second", 0);
        await Task.Delay(30);
        var highPrio = await CreateQueuedJobAsync("High-Prio", 10);

        var listed = await jobService.GetJobsAsync(status: "Queued");
        Assert.Equal([highPrio, firstNormal, secondNormal], listed.Items.Select(i => i.Id).ToArray());
    }

    private WebApplicationFactory<Program> CreateFactory(
        bool disableWorkers,
        out string secretsPath,
        bool requireHttps = false,
        int? httpsPort = null)
    {
        var dbPath = Path.Combine(_tempDir, $"test_{Guid.NewGuid():N}.db");
        var storageRoot = Path.Combine(_tempDir, $"jobs_{Guid.NewGuid():N}");
        secretsPath = Path.Combine(_tempDir, $"secrets_{Guid.NewGuid():N}", "auth.json");
        var localSecretsPath = secretsPath;
        var dpPath = Path.Combine(_tempDir, $"dp_{Guid.NewGuid():N}");

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", disableWorkers.ToString());
            builder.UseSetting("Security:RequireHttps", requireHttps.ToString());
            if (httpsPort.HasValue)
            {
                builder.UseSetting("Security:HttpsPort", httpsPort.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["RenderServer:DisableBackgroundWorkers"] = disableWorkers.ToString(),
                    ["Security:RequireHttps"] = requireHttps.ToString(),
                    ["Security:HttpsPort"] = httpsPort?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["Storage:RootPath"] = storageRoot,
                    ["Storage:DatabasePath"] = dbPath,
                    ["Storage:MinFreeBytes"] = "1048576",
                    ["Security:SecretsFilePath"] = localSecretsPath,
                    ["Security:DataProtectionKeysPath"] = dpPath,
                    ["Blender:DefaultProfile"] = "mock-blender",
                    ["Blender:Profiles:mock-blender:DisplayName"] = "Mock Blender 5.3",
                    ["Blender:Profiles:mock-blender:ExecutablePath"] = "mock-blender.exe"
                });
            });
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.RemoveAll<IRenderExecutor>();
                services.AddSingleton<IBlenderProfileResolver, FakeBlenderProfileResolver>();
                services.AddSingleton<IRenderExecutor, FakeRenderExecutor>();
            });
        });
    }

    private static byte[] BuildValidCompletePng(int width, int height, byte seed = 1)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = 2;
        WritePngChunk(ms, "IHDR", ihdr);

        byte[] compressedPixels;
        using (var zlibOut = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zlibOut, CompressionLevel.Fastest, leaveOpen: true))
            {
                var row = new byte[1 + (width * 3)];
                row[0] = 0;
                for (var x = 0; x < width; x++)
                {
                    row[1 + (x * 3)] = seed;
                    row[2 + (x * 3)] = (byte)((seed + x) & 0xFF);
                    row[3 + (x * 3)] = (byte)((seed * 3) & 0xFF);
                }

                for (var y = 0; y < height; y++)
                {
                    zlib.Write(row);
                }
            }

            compressedPixels = zlibOut.ToArray();
        }

        WritePngChunk(ms, "IDAT", compressedPixels);
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        var lenBuf = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        s.Write(lenBuf);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);

        var crcInput = new byte[typeBytes.Length + data.Length];
        typeBytes.CopyTo(crcInput, 0);
        data.CopyTo(crcInput, typeBytes.Length);
        uint crc = 0xFFFFFFFFu;
        foreach (var b in crcInput)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        var crcBuf = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc ^ 0xFFFFFFFFu);
        s.Write(crcBuf);
    }

    private sealed class CrossPlatformQuarantineBlocker : IDisposable
    {
        private readonly FileStream? _windowsLockStream;
        private readonly string? _unixLockedDir;
        private readonly UnixFileMode _originalUnixMode;

        private CrossPlatformQuarantineBlocker(FileStream? windowsLockStream, string? unixLockedDir, UnixFileMode originalUnixMode)
        {
            _windowsLockStream = windowsLockStream;
            _unixLockedDir = unixLockedDir;
            _originalUnixMode = originalUnixMode;
        }

        public static CrossPlatformQuarantineBlocker Lock(string filePath)
        {
            if (OperatingSystem.IsWindows())
            {
                return new CrossPlatformQuarantineBlocker(
                    new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read),
                    null,
                    default);
            }

            var parentDir = Path.GetDirectoryName(filePath)
                ?? throw new InvalidOperationException("Parent directory missing.");
            var original = File.GetUnixFileMode(parentDir);
            File.SetUnixFileMode(parentDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return new CrossPlatformQuarantineBlocker(null, parentDir, original);
        }

        public void Dispose()
        {
            _windowsLockStream?.Dispose();
            if (_unixLockedDir is not null && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_unixLockedDir, _originalUnixMode);
            }
        }
    }

    private sealed class FakeBlenderProfileResolver : IBlenderProfileResolver
    {
        private static readonly BlenderProfileStatusDto Profile = new(
            "mock-blender",
            "Mock Blender 5.3",
            "mock-blender.exe",
            true,
            "5.3.1",
            ["CPU"],
            [new BlenderDeviceDto("CPU", "CPU", false)],
            null,
            DateTime.UtcNow);

        public Task<IReadOnlyList<BlenderProfileStatusDto>> GetProfilesAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<BlenderProfileStatusDto>>([Profile]);

        public Task<BlenderProfileStatusDto?> GetProfileAsync(string profileKey, bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult<BlenderProfileStatusDto?>(Profile);
    }

    private sealed class FakeRenderExecutor : IRenderExecutor
    {
        public Task<BlenderValidationResult> ValidateSceneAsync(BlenderValidationRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new BlenderValidationResult(true, "5.3.1", "CPU", "Mock CPU", "{}", 64, 64, [], null));

        public async Task<RenderExecutionResult> ExecuteTaskAsync(
            RenderExecutionRequest request,
            Func<int, string, string?, CancellationToken, Task<bool>> onFrameRendered,
            CancellationToken userCancelToken,
            CancellationToken hostShutdownToken = default)
        {
            Directory.CreateDirectory(request.AttemptDirectory);
            await File.WriteAllTextAsync(request.LogFilePath, "Mock render log\n", CancellationToken.None);

            foreach (var frame in request.Task.PendingFrames)
            {
                if (userCancelToken.IsCancellationRequested)
                {
                    return new RenderExecutionResult(false, true, false, null, null, null, "Abgebrochen.");
                }

                if (hostShutdownToken.IsCancellationRequested)
                {
                    return new RenderExecutionResult(false, false, true, null, null, null, "Shutdown.", WasHostShutdown: true);
                }

                var filePath = Path.Combine(
                    request.AttemptDirectory,
                    FramePlanner.FormatFrameFileName(frame, request.Task.OutputFormat));
                await File.WriteAllBytesAsync(filePath, BuildValidCompletePng(64, 64, (byte)frame), CancellationToken.None);
                var accepted = await onFrameRendered(frame, filePath, null, CancellationToken.None);
                if (!accepted)
                {
                    return new RenderExecutionResult(false, false, false, 0, null, null, $"Frame {frame} wurde abgelehnt.");
                }
            }

            return new RenderExecutionResult(true, false, false, 0, "{\"resolvedBackend\":\"CPU\"}", "{}", null);
        }
    }
}
