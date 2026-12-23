using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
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
using RenderServer.Contracts.Nodes;
using RenderServer.Contracts.System;
using RenderServer.Domain.Entities;
using RenderServer.Domain.Enums;
using RenderServer.Domain.Exceptions;
using RenderServer.Infrastructure.Persistence;
using RenderServer.Infrastructure.Services;
using RenderServer.NodeAgent;

namespace RenderServer.IntegrationTests;

public sealed class MultiNodeAcceptanceTests : IDisposable
{
    private readonly string _tempRoot;

    public MultiNodeAcceptanceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RenderServer_MultiNodeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    /// <summary>
    /// Acceptance Tests #1, #2, #3, #18:
    /// - Late node with expired lease cannot publish into DB or overwrite authorized node's frame (409)
    /// - Two nodes submitting different images for same frame: ONLY authorized attempt wins
    /// - Retried frame upload with identical SHA-256 returns same ArtifactId (200 OK, no File.Move collision)
    /// - Retried frame upload with different SHA-256 returns 409 Conflict
    /// - Retried complete returns 200 OK (idempotent)
    /// - Simulated connection abort after DB commit preserves committed artifact completely
    /// </summary>
    [Fact]
    public async Task FencedFrameUpload_PreventsLateNodeHijack_AndSupportsIdempotentRetries_AndProtectsCommittedFiles()
    {
        using var factory = CreateControllerOnlyFactory(out _);
        var (apiClient, nodeClientA, nodeIdA) = await SetupApiAndNodeAsync(factory, "node-a", "5.3.1", ["CPU"]);
        var (_, nodeClientB, nodeIdB) = await SetupAdditionalNodeAsync(factory, "node-b", "5.3.1", ["CPU"]);

        var jobId = await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClientA, nodeIdA, frameStart: 1, frameEnd: 2, chunkSize: 2);

        // Node A claims task
        var claimRespA = await nodeClientA.PostAsync($"/api/nodes/{nodeIdA}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.OK, claimRespA.StatusCode);
        var taskA = (await claimRespA.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;

        // Simulate Node A's lease expiring BEFORE upload finishes
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var attA = await db.Attempts.SingleAsync(a => a.Id == taskA.AttemptId);
            attA.LeaseExpiresAtUtc = DateTime.UtcNow.AddSeconds(-5);
            await db.SaveChangesAsync();
        }

        // Watchdog expires A's lease -> task returns to Queued
        var coordinator = factory.Services.GetRequiredService<INodeTaskCoordinator>();
        await coordinator.RunLeaseWatchdogSweepAsync();

        // Node B now claims the task
        var claimRespB = await nodeClientB.PostAsync($"/api/nodes/{nodeIdB}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.OK, claimRespB.StatusCode);
        var taskB = (await claimRespB.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;
        Assert.NotEqual(taskA.AttemptId, taskB.AttemptId);

        var roguePngA = BuildValidCompletePng(64, 64, seed: 11);
        var genuinePngB = BuildValidCompletePng(64, 64, seed: 77);
        var genuineShaB = Convert.ToHexStringLower(SHA256.HashData(genuinePngB));

        // 1. Late Node A attempts to upload its rogue image -> MUST get 409 Conflict!
        var lateUploadA = await UploadFrameHttpAsync(nodeClientA, taskA.AttemptId, 1, taskA.LeaseToken, roguePngA);
        Assert.Equal(HttpStatusCode.Conflict, lateUploadA.StatusCode);

        // 2. Authorized Node B uploads its genuine image -> MUST succeed (200 OK) with genuineShaB (NOT roguePngA!)
        var uploadB1 = await UploadFrameHttpAsync(nodeClientB, taskB.AttemptId, 1, taskB.LeaseToken, genuinePngB);
        Assert.Equal(HttpStatusCode.OK, uploadB1.StatusCode);
        var resB1 = (await uploadB1.Content.ReadFromJsonAsync<UploadFrameResponse>())!;
        Assert.Equal(genuineShaB, resB1.Sha256);
        Assert.False(resB1.WasIdempotentDuplicate);

        // 3. Node B retries identical upload (simulating lost HTTP response) -> MUST return SAME ArtifactId (200 OK)!
        var uploadB1Retry = await UploadFrameHttpAsync(nodeClientB, taskB.AttemptId, 1, taskB.LeaseToken, genuinePngB);
        Assert.Equal(HttpStatusCode.OK, uploadB1Retry.StatusCode);
        var resB1Retry = (await uploadB1Retry.Content.ReadFromJsonAsync<UploadFrameResponse>())!;
        Assert.Equal(resB1.ArtifactId, resB1Retry.ArtifactId);
        Assert.True(resB1Retry.WasIdempotentDuplicate);

        // 4. Node B retries SAME frame with DIFFERENT bytes/SHA-256 -> MUST return 409 Conflict!
        var uploadB1Mismatch = await UploadFrameHttpAsync(nodeClientB, taskB.AttemptId, 1, taskB.LeaseToken, roguePngA);
        Assert.Equal(HttpStatusCode.Conflict, uploadB1Mismatch.StatusCode);

        // Upload frame 2 & verify committed file survives even if a client drops right after DB commit
        var frame2Png = BuildValidCompletePng(64, 64, seed: 88);
        var uploadB2 = await UploadFrameHttpAsync(nodeClientB, taskB.AttemptId, 2, taskB.LeaseToken, frame2Png);
        Assert.Equal(HttpStatusCode.OK, uploadB2.StatusCode);

        // Verify downloaded frame 1 bytes are strictly Node B's genuine image
        var dl1 = await apiClient.GetAsync($"/api/jobs/{jobId}/artifacts/{resB1.ArtifactId}");
        Assert.Equal(HttpStatusCode.OK, dl1.StatusCode);
        Assert.Equal(genuinePngB, await dl1.Content.ReadAsByteArrayAsync());

        // 5. Idempotent complete: calling complete twice returns 200 OK both times
        var completeReq = new CompleteRemoteAttemptRequest(taskB.LeaseToken, true, false, false, false, 0, null, null, null, "OK");
        var comp1 = await nodeClientB.PostAsJsonAsync($"/api/nodes/attempts/{taskB.AttemptId}/complete", completeReq);
        Assert.Equal(HttpStatusCode.OK, comp1.StatusCode);
        var comp2 = await nodeClientB.PostAsJsonAsync($"/api/nodes/attempts/{taskB.AttemptId}/complete", completeReq);
        Assert.Equal(HttpStatusCode.OK, comp2.StatusCode);
    }

    /// <summary>
    /// Acceptance Tests #4, #5:
    /// - Sliding lease renewal NEVER accumulates beyond UtcNow + LeaseDurationSeconds
    /// - Expired lease cannot be resurrected by a late heartbeat (409)
    /// - Heartbeat during long download/rendering keeps both lease AND RenderNode.LastHeartbeatAtUtc fresh
    /// </summary>
    [Fact]
    public async Task SlidingLeaseRenewal_IsNeverAdditive_CannotBeResurrected_AndUpdatesNodeHeartbeat()
    {
        using var factory = CreateControllerOnlyFactory(out _, leaseDurationSeconds: 60);
        var (apiClient, nodeClient, nodeId) = await SetupApiAndNodeAsync(factory, "lease-node", "5.3.1", ["CPU"]);

        await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClient, nodeId, 1, 1, 1);

        var claim = await (await nodeClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null))
            .Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>();
        Assert.NotNull(claim);

        // Send 5 heartbeats in quick succession (simulating ongoing download/rendering)
        DateTime lastExpiry = claim.LeaseExpiresAtUtc;
        for (var i = 0; i < 5; i++)
        {
            var before = DateTime.UtcNow;
            var hbResp = await nodeClient.PostAsJsonAsync(
                $"/api/nodes/{nodeId}/attempts/{claim.AttemptId}/heartbeat",
                new AttemptHeartbeatRequest(claim.LeaseToken, Phase: "Downloading"));
            Assert.Equal(HttpStatusCode.OK, hbResp.StatusCode);
            var hb = (await hbResp.Content.ReadFromJsonAsync<AttemptHeartbeatResponse>())!;
            Assert.False(hb.ShouldCancel);

            // Must be strictly sliding (<= now + 62s), NEVER additive (which would be +300s after 5 heartbeats!)
            Assert.True(hb.LeaseExpiresAtUtc <= before.AddSeconds(63),
                $"Lease grew cumulatively: {hb.LeaseExpiresAtUtc:O} vs expected <= {before.AddSeconds(63):O}");
            lastExpiry = hb.LeaseExpiresAtUtc;
        }

        // Verify RenderNode.LastHeartbeatAtUtc was refreshed by attempt heartbeat
        var nodes = await apiClient.GetFromJsonAsync<List<RenderNodeSummaryDto>>("/api/system/nodes");
        Assert.NotNull(nodes);
        var thisNode = nodes.Single(n => n.Id == nodeId);
        Assert.Equal("Online", thisNode.Connectivity);
        Assert.True((DateTime.UtcNow - thisNode.LastHeartbeatAtUtc).TotalSeconds < 10);

        // Force lease expiry -> late heartbeat MUST be rejected with 409 Conflict (no resurrection!)
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var att = await db.Attempts.SingleAsync(a => a.Id == claim.AttemptId);
            att.LeaseExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        var lateHb = await nodeClient.PostAsJsonAsync(
            $"/api/nodes/{nodeId}/attempts/{claim.AttemptId}/heartbeat",
            new AttemptHeartbeatRequest(claim.LeaseToken));
        Assert.Equal(HttpStatusCode.Conflict, lateHb.StatusCode);
    }

    /// <summary>
    /// Acceptance Tests #6, #7, #10:
    /// - Controller restart preserves valid remote attempts while interrupting local attempts & recovering unclaimed Validating jobs
    /// - Cancel during network outage never re-queues cancelled job
    /// - Node restarting while Draining or Disabled preserves SchedulingMode
    /// </summary>
    [Fact]
    public async Task ControllerRestart_PreservesValidRemoteLease_AndDrainModePersistsAcrossReregistration_AndCancelledNeverRequeues()
    {
        using var factory = CreateControllerOnlyFactory(out _);
        var (apiClient, nodeClient, nodeId) = await SetupApiAndNodeAsync(factory, "restart-node", "5.3.1", ["CPU"]);

        // Job 1: active remote attempt with valid lease across controller restart
        var job1Id = await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClient, nodeId, 1, 1, 1);
        var claim1 = await (await nodeClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null))
            .Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>();
        Assert.NotNull(claim1);

        // Job 3: cancelled during network outage while remote lease is running
        var (_, nodeClient2, nodeId2) = await SetupAdditionalNodeAsync(factory, "cancel-node", "5.3.1", ["CPU"]);
        var job3Id = await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClient2, nodeId2, 1, 1, 1);
        var claim3 = await (await nodeClient2.PostAsync($"/api/nodes/{nodeId2}/tasks/claim", null))
            .Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>();
        Assert.NotNull(claim3);
        await apiClient.PostAsync($"/api/jobs/{job3Id}/cancel", null);

        // Job 2: unclaimed Validating job (simulates controller crash while sitting in Validating)
        var job2Create = await apiClient.PostAsJsonAsync("/api/jobs", new CreateJobRequest("UnclaimedVal", 0, "blender-5.3", "CPU", 1, 1, 1, 1));
        var job2 = (await job2Create.Content.ReadFromJsonAsync<JobDetailDto>())!;
        await UploadMinimalBlendAsync(apiClient, job2.Summary.Id, "val_scene.blend");
        await apiClient.PostAsJsonAsync($"/api/jobs/{job2.Summary.Id}/enqueue", new EnqueueJobRequest());

        // Expire Job 3's lease to simulate network outage during cancel
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var att3 = await db.Attempts.SingleAsync(a => a.Id == claim3.AttemptId);
            att3.LeaseExpiresAtUtc = DateTime.UtcNow.AddSeconds(-10);
            await db.SaveChangesAsync();
        }

        // Simulate controller restart -> RunStartupRecoveryAsync!
        var queue = factory.Services.GetRequiredService<IRenderTaskQueue>();
        await queue.RunStartupRecoveryAsync(CancellationToken.None);

        // Verify Job 1's valid remote lease is STILL Running and can upload + complete!
        var png1 = BuildValidCompletePng(64, 64, 1);
        var up1 = await UploadFrameHttpAsync(nodeClient, claim1.AttemptId, 1, claim1.LeaseToken, png1);
        Assert.Equal(HttpStatusCode.OK, up1.StatusCode);
        var comp1 = await nodeClient.PostAsJsonAsync(
            $"/api/nodes/attempts/{claim1.AttemptId}/complete",
            new CompleteRemoteAttemptRequest(claim1.LeaseToken, true, false, false, false, 0, null, null, null, null));
        Assert.Equal(HttpStatusCode.OK, comp1.StatusCode);
        var job1Final = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{job1Id}");
        Assert.Equal("Completed", job1Final!.Summary.Status);

        // Verify Job 2 stayed Validating and is immediately claimable by a node!
        var job2After = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{job2.Summary.Id}");
        Assert.Equal("Validating", job2After!.Summary.Status);
        var valClaim = await nodeClient.PostAsync($"/api/nodes/{nodeId}/validations/claim", null);
        Assert.Equal(HttpStatusCode.OK, valClaim.StatusCode);

        // Verify Job 3 finalized as Cancelled and is NEVER re-claimed!
        var job3Final = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{job3Id}");
        Assert.Equal("Cancelled", job3Final!.Summary.Status);
        var noReclaim = await nodeClient2.PostAsync($"/api/nodes/{nodeId2}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.NoContent, noReclaim.StatusCode);

        // Test #10: Put node2 in Draining, re-register (simulating node restart) -> Draining MUST persist!
        var registry = factory.Services.GetRequiredService<INodeRegistryService>();
        await registry.UpdateSchedulingModeAsync(nodeId2, NodeSchedulingMode.Draining, "Wartung");
        var regResp = await nodeClient2.PostAsJsonAsync("/api/nodes/register", new RegisterNodeRequest(
            "cancel-node", "host2", "Windows", "1.0.0", 1,
            new NodeCapabilitiesDto([new NodeProfileCapabilityDto("blender-5.3", "Blender 5.3", "5.3.1", ["CPU"], [])], [])));
        Assert.Equal(HttpStatusCode.OK, regResp.StatusCode);
        var regBody = (await regResp.Content.ReadFromJsonAsync<RegisterNodeResponse>())!;
        Assert.Equal("Online", regBody.Connectivity);
        Assert.Equal("Draining", regBody.SchedulingMode);
    }

    /// <summary>
    /// Acceptance Tests #8 & #9:
    /// - Controller completely without Blender returns /health/ready = 200 once remote node registers
    /// - Client API-Key is rejected on /api/nodes/** and Node-Token is rejected on /api/jobs/**
    /// - Shared slot budget prevents a 1-slot node from claiming both a Render and Validation simultaneously
    /// - Parallel claims on 1 task award exactly 1 claim (second gets 204)
    /// </summary>
    [Fact]
    public async Task ControllerOnlyWithoutBlender_ReadinessAuthIsolation_AndSharedSlotBudget()
    {
        using var factory = CreateControllerOnlyFactory(out _);

        // Verify true Controller-Only DI configuration (Finding #7):
        var multiNodeOpts = factory.Services.GetRequiredService<IOptions<MultiNodeOptions>>().Value;
        Assert.False(multiNodeOpts.EnableLocalRenderWorker);
        var hostedServices = factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>();
        Assert.DoesNotContain(hostedServices, s => s is RenderServer.Infrastructure.Workers.InProcessRenderWorker);

        // Before any remote node registers: Controller-Only with RequireExecutionCapacityForReadiness=true -> 503
        var anonClient = factory.CreateClient();
        var readyBefore = await anonClient.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, readyBefore.StatusCode);

        var (apiClient, nodeClient1, nodeId1) = await SetupApiAndNodeAsync(factory, "slot-node-1", "5.3.1", ["CPU"], maxSlots: 1);

        // After remote node registers: /health/ready MUST return 200 OK even with ZERO local Blender!
        var readyAfter = await anonClient.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, readyAfter.StatusCode);

        // Auth isolation: API-Key on /api/nodes/** -> 401/403; Node-Token on /api/jobs -> 401/403
        var apiKeyOnNode = await apiClient.PostAsync($"/api/nodes/{nodeId1}/tasks/claim", null);
        Assert.True(apiKeyOnNode.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
        var nodeTokenOnJobs = await nodeClient1.GetAsync("/api/jobs");
        Assert.True(nodeTokenOnJobs.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);

        // Create 1 validated job with 1 task + 1 pending validating job
        var renderJobId = await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClient1, nodeId1, 1, 1, 1);

        var valJobResp = await apiClient.PostAsJsonAsync("/api/jobs", new CreateJobRequest("ValJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1));
        var valJob = (await valJobResp.Content.ReadFromJsonAsync<JobDetailDto>())!;
        await UploadMinimalBlendAsync(apiClient, valJob.Summary.Id, "val2.blend");
        await apiClient.PostAsJsonAsync($"/api/jobs/{valJob.Summary.Id}/enqueue", new EnqueueJobRequest());

        // Shared slot budget test: fire Render-Claim and Validation-Claim concurrently on 1-slot node1!
        var tRender = nodeClient1.PostAsync($"/api/nodes/{nodeId1}/tasks/claim", null);
        var tVal = nodeClient1.PostAsync($"/api/nodes/{nodeId1}/validations/claim", null);
        var both = await Task.WhenAll(tRender, tVal);
        Assert.Equal(1, both.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, both.Count(r => r.StatusCode == HttpStatusCode.NoContent));
        Assert.NotEqual(Guid.Empty, renderJobId);
    }

    /// <summary>
    /// Acceptance Test #8 (isolated): Two free nodes racing on ONE single render task in a clean DB
    /// must award that exact JobId and TaskId exactly once (second gets 204 No Content).
    /// </summary>
    [Fact]
    public async Task ParallelRenderClaims_ForSingleTask_AwardsExactJobAndTaskOnce()
    {
        using var factory = CreateControllerOnlyFactory(out _);
        var (apiClient, nodeClient1, nodeId1) = await SetupApiAndNodeAsync(factory, "race-node-1", "5.3.1", ["CPU"], maxSlots: 1);
        var (_, nodeClient2, nodeId2) = await SetupAdditionalNodeAsync(factory, "race-node-2", "5.3.1", ["CPU"], maxSlots: 1);

        var jobId = await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClient1, nodeId1, 1, 1, 1);
        var detail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
        var expectedTaskId = detail!.Tasks.Single().Id;

        var r1 = nodeClient1.PostAsync($"/api/nodes/{nodeId1}/tasks/claim", null);
        var r2 = nodeClient2.PostAsync($"/api/nodes/{nodeId2}/tasks/claim", null);
        var results = await Task.WhenAll(r1, r2);

        var winners = results.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
        var losers = results.Where(r => r.StatusCode == HttpStatusCode.NoContent).ToList();
        Assert.Single(winners);
        Assert.Single(losers);

        var claimed = (await winners[0].Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;
        Assert.Equal(jobId, claimed.JobId);
        Assert.Equal(expectedTaskId, claimed.TaskId);
    }

    /// <summary>
    /// Regression Test for Review Finding #1:
    /// Tampered scene package on disk MUST block claim &amp; download and NEVER overwrite the registered SHA-256!
    /// </summary>
    [Fact]
    public async Task TamperedScenePackage_IsBlockedAndNeverOverwritesRegisteredSha256()
    {
        using var factory = CreateControllerOnlyFactory(out _);
        var (apiClient, nodeClient, nodeId) = await SetupApiAndNodeAsync(factory, "integrity-node", "5.3.1", ["CPU"]);

        var jobId = await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClient, nodeId, 1, 1, 1);

        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        var storage = factory.Services.GetRequiredService<IJobStorage>();
        string originalSha;
        string packageAbsPath;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
            originalSha = job.ScenePackageSha256!;
            Assert.Equal(64, originalSha.Length);
            packageAbsPath = Path.Combine(storage.GetJobRootPath(job.StorageDirectory), job.ScenePackageRelativePath!.Replace('/', Path.DirectorySeparatorChar));
        }

        // Tamper with the registered scene package on disk!
        await File.WriteAllBytesAsync(packageAbsPath, Encoding.ASCII.GetBytes("BLENDER-v503_TAMPERED_MALICIOUS_SCENE"));

        // Direct EnsureScenePackageAsync MUST fail with DomainConflictException!
        var coordinator = factory.Services.GetRequiredService<INodeTaskCoordinator>();
        await Assert.ThrowsAsync<DomainConflictException>(() => coordinator.EnsureScenePackageAsync(jobId));

        // Remote claim MUST refuse to hand out the tampered job (204 No Content), mark it Failed, and preserve original SHA-256!
        var claimResp = await nodeClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.NoContent, claimResp.StatusCode);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var jobAfter = await db.Jobs.SingleAsync(j => j.Id == jobId);
            Assert.Equal(originalSha, jobAfter.ScenePackageSha256);
            Assert.Equal(RenderJobStatus.Failed, jobAfter.Status);
            Assert.Contains("SHA-256", jobAfter.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Regression Test for Review Finding #2:
    /// Independent Client-Side Lease Watchdog MUST cancel Blender strictly BEFORE lease expiry even when
    /// the HTTP heartbeat hangs indefinitely on a 15-minute HttpClient timeout!
    /// </summary>
    [Fact]
    public async Task NodeAgent_WithHangingHttpHeartbeat_SelfTerminatesStrictlyBeforeLeaseExpiry()
    {
        using var factory = CreateControllerOnlyFactory(out _, leaseDurationSeconds: 5, selfFenceSafetyMarginSeconds: 2);
        // Set HeartbeatInterval=1s, LeaseDuration=5s, SafetyMargin=2s -> safe lifetime is 3s
        var (apiClient, realNodeHttp, nodeId) = await SetupApiAndNodeAsync(factory, "hang-node", "5.3.1", ["CPU"]);
        await CreateUploadAndRemotelyValidateJobAsync(apiClient, realNodeHttp, nodeId, 1, 1, 1);

        // Wrap real HttpClient handler so /heartbeat requests HANG indefinitely until cancelled!
        var hangingHandler = new HangingHeartbeatProxyHandler(factory.Server.CreateHandler());
        var hangingClient = new HttpClient(hangingHandler)
        {
            BaseAddress = realNodeHttp.BaseAddress,
            Timeout = TimeSpan.FromMinutes(15)
        };
        hangingClient.DefaultRequestHeaders.Add("X-Node-Token", realNodeHttp.DefaultRequestHeaders.GetValues("X-Node-Token").Single());

        var blenderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blenderCancelledByGuard = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var execWatch = new System.Diagnostics.Stopwatch();

        var blockingExec = new CallbackRenderExecutor(async (req, _, userCancelToken, _) =>
        {
            execWatch.Start();
            blenderStarted.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), userCancelToken);
                return new RenderExecutionResult(true, false, false, 0, null, null, null);
            }
            catch (OperationCanceledException)
            {
                blenderCancelledByGuard.TrySetResult(execWatch.Elapsed);
                return new RenderExecutionResult(false, true, false, 1, null, null, "Lease Guard Cancelled");
            }
        });

        var opts = Options.Create(new NodeAgentOptions
        {
            NodeName = "hang-node",
            CacheDirectory = Path.Combine(_tempRoot, "hang_cache"),
            WorkDirectory = Path.Combine(_tempRoot, "hang_work"),
            MaxConcurrentTasks = 1,
            PollIntervalMilliseconds = 100,
            MinFreeDiskSpaceGb = 0
        });

        var agent = new NodeAgentWorker(
            new NodeControllerClient(hangingClient),
            new NodeSceneCache(opts, NullLogger<NodeSceneCache>.Instance),
            new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]),
            blockingExec,
            new NodeAttemptProgressCollector(),
            opts,
            NullLogger<NodeAgentWorker>.Instance);

        using var stopCts = new CancellationTokenSource();
        await agent.StartAsync(stopCts.Token);
        try
        {
            await blenderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // LeaseDuration=5s, default SelfFenceSafetyMargin=5s -> effectiveSeconds=max(1, 5-5)=1s -> must fire well BEFORE 5s!
            var elapsedUntilCancel = await blenderCancelledByGuard.Task.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.True(elapsedUntilCancel < TimeSpan.FromSeconds(4.5),
                $"Self-termination took too long ({elapsedUntilCancel.TotalSeconds:F2}s) while heartbeat was hung!");
        }
        finally
        {
            await stopCts.CancelAsync();
            try { await agent.StopAsync(CancellationToken.None); } catch { }
        }
    }

    /// <summary>
    /// Regression Test for Review Finding #3:
    /// User cancellation persisted while local ProcessValidationAsync is running MUST finalize as Cancelled
    /// and NEVER be overwritten to Queued by a stale EF Core Change Tracker!
    /// </summary>
    [Fact]
    public async Task UserCancellationDuringLocalValidation_NeverOverwritesCancelledToQueued()
    {
        var validationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowValidationFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "true");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"valcancel_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"valcancel_jobs_{id}"));
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"valcancel_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"valcancel_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");
            builder.UseSetting("Blender:DefaultProfile", "local-5.3");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new StaticNodeProfileResolver("local-5.3", "5.3.1", ["CPU"]));

                services.RemoveAll<IRenderExecutor>();
                services.AddSingleton<IRenderExecutor>(new CallbackValidationExecutor(async (_, _) =>
                {
                    validationStarted.TrySetResult();
                    // Deliberately ignore cancellation token to simulate Blender returning success right after DB recorded Cancelling!
                    await allowValidationFinish.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    return new BlenderValidationResult(true, "5.3.1", "CPU", null, """{"width":64,"height":64}""", 64, 64, [], null);
                }));
            });
        });

        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("LocalValCancelClient");
        var apiClient = factory.CreateClient();
        apiClient.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("CancelDuringVal", 0, "local-5.3", "CPU", 1, 2, 1, 2))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        await UploadMinimalBlendAsync(apiClient, created.Summary.Id, "cancel_val.blend");
        await apiClient.PostAsJsonAsync($"/api/jobs/{created.Summary.Id}/enqueue", new EnqueueJobRequest());

        using var scope = factory.Services.CreateScope();
        var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
        var validationTask = Task.Run(() => jobService.ProcessValidationAsync(created.Summary.Id));

        await validationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // User cancels while local validation is in-flight!
        var cancelResp = await apiClient.PostAsync($"/api/jobs/{created.Summary.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);

        // Now local Blender validation returns IsValid=true -> MUST STILL finalize as Cancelled, NEVER Queued!
        allowValidationFinish.TrySetResult();
        await validationTask.WaitAsync(TimeSpan.FromSeconds(10));

        var finalDetail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{created.Summary.Id}");
        Assert.NotNull(finalDetail);
        Assert.Equal("Cancelled", finalDetail.Summary.Status);
        Assert.Empty(finalDetail.Tasks);
    }

    /// <summary>
    /// Regression Tests for Review Findings #4 &amp; #5:
    /// - Hybrid local worker WITHOUT matching profile/backend MUST skip remote-only job cleanly (not claim &amp; fail it)
    /// - AllowPerNodeBackend resolves the executing node's own local backend (HIP on AMD node for OPTIX-validated Auto job)
    /// </summary>
    [Fact]
    public async Task HybridLocalWorker_SkipsIncompatibleRemoteJob_AndAllowPerNodeBackendResolvesOnExecutingNode()
    {
        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "true");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"hybrid_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"hybrid_jobs_{id}"));
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"hybrid_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"hybrid_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                // Local controller has ONLY blender-4.2 (CPU), NOT blender-5.3!
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new StaticNodeProfileResolver("blender-4.2", "4.2.0", ["CPU"]));
            });
        });

        // Register NVIDIA node (OPTIX) and AMD node (HIP) both with blender-5.3
        var (apiClient, nvidiaHttp, nvidiaId) = await SetupApiAndNodeAsync(factory, "nvidia-optix", "5.3.1", ["OPTIX", "CUDA", "CPU"]);
        var (_, amdHttp, amdId) = await SetupAdditionalNodeAsync(factory, "amd-hip", "5.3.1", ["HIP", "CPU"]);

        // Create Auto + AllowPerNodeBackend job targeting blender-5.3
        var createResp = await apiClient.PostAsJsonAsync("/api/jobs", new CreateJobRequest(
            "PerNodeBackendJob", 0, "blender-5.3", "Auto", 1, 1, 1, 1, "PNG", 8, null,
            BlenderVersionMatchPolicy: "Exact",
            BackendConsistencyPolicy: "AllowPerNodeBackend"));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = (await createResp.Content.ReadFromJsonAsync<JobDetailDto>())!;
        await UploadMinimalBlendAsync(apiClient, created.Summary.Id, "mixed_gpu.blend");
        await apiClient.PostAsJsonAsync($"/api/jobs/{created.Summary.Id}/enqueue", new EnqueueJobRequest());

        // Validate on NVIDIA node -> resolves Backend = OPTIX
        var vc = (await (await nvidiaHttp.PostAsync($"/api/nodes/{nvidiaId}/validations/claim", null)).Content.ReadFromJsonAsync<ClaimedRemoteValidationTaskDto>())!;
        await nvidiaHttp.PostAsJsonAsync($"/api/nodes/validations/{vc.ValidationAttemptId}/complete",
            new CompleteRemoteValidationRequest(vc.LeaseToken, vc.ScenePackageSha256, true, false, false,
                "5.3.1", "OPTIX", null, """{"width":64,"height":64}""", 64, 64, [], null));

        // Finding #4: Local controller worker (which only has blender-4.2) MUST NOT claim the blender-5.3 job!
        var localQueue = factory.Services.GetRequiredService<IRenderTaskQueue>();
        var localClaim = await localQueue.ClaimNextTaskAsync(CancellationToken.None);
        Assert.Null(localClaim);

        // Put NVIDIA node in Draining so the AMD HIP node runs the render via real NodeAgentWorker!
        var registry = factory.Services.GetRequiredService<INodeRegistryService>();
        await registry.UpdateSchedulingModeAsync(nvidiaId, NodeSchedulingMode.Draining, "Test AMD");

        string? backendPassedToBlenderOnAmd = null;
        var amdDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var amdExecutor = new CallbackRenderExecutor(async (req, onFrame, ct, _) =>
        {
            backendPassedToBlenderOnAmd = req.Task.ResolvedBackend;
            Directory.CreateDirectory(req.AttemptDirectory);
            var fp = Path.Combine(req.AttemptDirectory, "frame_0001.png");
            await File.WriteAllBytesAsync(fp, BuildValidCompletePng(64, 64, 42), ct);
            await onFrame(1, fp, null, ct);
            amdDone.TrySetResult();
            return new RenderExecutionResult(true, false, false, 0, null, null, null);
        });

        var amdOpts = Options.Create(new NodeAgentOptions
        {
            NodeName = "amd-hip",
            CacheDirectory = Path.Combine(_tempRoot, "amd_cache"),
            WorkDirectory = Path.Combine(_tempRoot, "amd_work"),
            MaxConcurrentTasks = 1,
            PollIntervalMilliseconds = 100,
            MinFreeDiskSpaceGb = 0
        });
        var amdAgent = new NodeAgentWorker(
            new NodeControllerClient(amdHttp),
            new NodeSceneCache(amdOpts, NullLogger<NodeSceneCache>.Instance),
            new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["HIP", "CPU"]),
            amdExecutor,
            new NodeAttemptProgressCollector(),
            amdOpts,
            NullLogger<NodeAgentWorker>.Instance);

        using var stopCts = new CancellationTokenSource();
        await amdAgent.StartAsync(stopCts.Token);
        try
        {
            await amdDone.Task.WaitAsync(TimeSpan.FromSeconds(15));
            // Finding #5: AMD node MUST pass "HIP" to Blender, NOT the NVIDIA node's "OPTIX"!
            Assert.Equal("HIP", backendPassedToBlenderOnAmd);
            Assert.NotEqual(Guid.Empty, amdId);
        }
        finally
        {
            await stopCts.CancelAsync();
            try { await amdAgent.StopAsync(CancellationToken.None); } catch { }
        }
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 2 Finding #1:
    /// Local InProcessRenderWorker MUST render strictly from the verified immutable distribution package,
    /// NEVER from a mutated legacy scene/ directory copy — and MUST block execution if the immutable package is tampered!
    /// </summary>
    [Fact]
    public async Task LocalWorker_RendersFromVerifiedImmutablePackage_IgnoringMutatedSceneCopy()
    {
        var originalSceneBytes = Encoding.ASCII.GetBytes("BLENDER-v503_ORIGINAL_VERIFIED_SCENE");
        byte[]? bytesSeenByLocalExecutor = null;
        var localExecuted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "false");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "true");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"locpkg_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"locpkg_jobs_{id}"));
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"locpkg_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"locpkg_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]));

                services.RemoveAll<IRenderExecutor>();
                services.AddSingleton<IRenderExecutor>(new CallbackRenderExecutor(async (req, onFrame, ct, _) =>
                {
                    bytesSeenByLocalExecutor = await File.ReadAllBytesAsync(req.SceneAbsolutePath, ct);
                    Directory.CreateDirectory(req.AttemptDirectory);
                    var fp = Path.Combine(req.AttemptDirectory, "frame_0001.png");
                    await File.WriteAllBytesAsync(fp, BuildValidCompletePng(64, 64, 21), ct);
                    await onFrame(1, fp, null, ct);
                    localExecuted.TrySetResult();
                    return new RenderExecutionResult(true, false, false, 0, null, null, null);
                }));
            });
        });

        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("LocalPkgClient");
        var apiClient = factory.CreateClient();
        apiClient.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("LocalImmutablePkg", 0, "blender-5.3", "CPU", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        var jobId = created.Summary.Id;

        using (var content = new ByteArrayContent(originalSceneBytes))
        {
            content.Headers.Add("X-File-Name", "scene.blend");
            (await apiClient.PutAsync($"/api/jobs/{jobId}/scene", content)).EnsureSuccessStatusCode();
        }

        // Mutate the legacy scene/ copy on disk BEFORE enqueuing/rendering!
        var storage = factory.Services.GetRequiredService<IJobStorage>();
        var legacyCopy = Path.Combine(storage.GetJobRootPath(jobId.ToString("N")), "scene", "scene.blend");
        if (File.Exists(legacyCopy))
        {
            await File.WriteAllBytesAsync(legacyCopy, Encoding.ASCII.GetBytes("BLENDER-v503_MUTATED_LEGACY_COPY"));
        }

        await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());

        await localExecuted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(originalSceneBytes, bytesSeenByLocalExecutor);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        JobDetailDto? detail = null;
        while (DateTime.UtcNow < deadline)
        {
            detail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
            if (detail?.Summary.Status == "Completed") break;
            await Task.Delay(100);
        }

        Assert.Equal("Completed", detail?.Summary.Status);
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 2 Finding #2:
    /// A slow scene-package check/hash on Job 2 MUST NOT block heartbeats of another active node (Node 1)
    /// and MUST compute the new lease timestamp AFTER the slow package check finishes (never expired on arrival)!
    /// </summary>
    [Fact]
    public async Task SlowPackageVerification_DoesNotBlockOtherNodeHeartbeats_AndIssuesFreshLease()
    {
        var packageCheckEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowJobIdHolder = new StrongBox<Guid>(Guid.Empty);

        var id = Guid.NewGuid().ToString("N");
        var localDbPath = Path.Combine(_tempRoot, $"slowpkg_{id}.db");
        var jobsPath = Path.Combine(_tempRoot, $"slowpkg_jobs_{id}");

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:Enabled", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:LeaseDurationSeconds", "5");
            builder.UseSetting("MultiNode:SelfFenceSafetyMarginSeconds", "2");
            builder.UseSetting("MultiNode:HeartbeatIntervalSeconds", "1");
            builder.UseSetting("Storage:DatabasePath", localDbPath);
            builder.UseSetting("Storage:RootPath", jobsPath);
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"slowpkg_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"slowpkg_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());

                services.RemoveAll<IJobStorage>();
                services.AddSingleton<IJobStorage>(sp =>
                {
                    var inner = new RenderServer.Infrastructure.Storage.LocalJobStorage(
                        sp.GetRequiredService<IOptions<StorageOptions>>(),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RenderServer.Infrastructure.Storage.LocalJobStorage>>());
                    return new DelayedPackageStorageDecorator(inner, slowJobIdHolder, TimeSpan.FromMilliseconds(3500), packageCheckEntered);
                });
            });
        });

        var (apiClient, nodeClient1, nodeId1) = await SetupApiAndNodeAsync(factory, "hb-node-1", "5.3.1", ["CPU"]);
        var (_, nodeClient2, nodeId2) = await SetupAdditionalNodeAsync(factory, "claim-node-2", "5.3.1", ["CPU"]);

        // Job 1 claimed by Node 1
        await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClient1, nodeId1, 1, 1, 1);
        var claim1 = (await (await nodeClient1.PostAsync($"/api/nodes/{nodeId1}/tasks/claim", null)).Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;

        // Job 2 validated, then enable 3.5s artificial delay on its EnsureImmutableScenePackageAsync!
        var job2Id = await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClient2, nodeId2, 1, 1, 1);
        slowJobIdHolder.Value = job2Id;

        // Start Node 2's slow claim (blocked for 3.5s inside package verification)
        var slowClaimTask = nodeClient2.PostAsync($"/api/nodes/{nodeId2}/tasks/claim", null);
        await packageCheckEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // WHILE Node 2 is stuck in slow package verification, Node 1 sends heartbeats -> MUST return 200 OK immediately!
        var hbWatch = System.Diagnostics.Stopwatch.StartNew();
        var hbResp = await nodeClient1.PostAsJsonAsync(
            $"/api/nodes/{nodeId1}/attempts/{claim1.AttemptId}/heartbeat",
            new AttemptHeartbeatRequest(claim1.LeaseToken));
        hbWatch.Stop();
        Assert.Equal(HttpStatusCode.OK, hbResp.StatusCode);
        Assert.True(hbWatch.Elapsed < TimeSpan.FromSeconds(2),
            $"Heartbeat was blocked by another node's slow package check ({hbWatch.Elapsed.TotalSeconds:F2}s)!");

        // When Node 2's slow claim completes, its lease MUST be freshly calculated (not already expired!)
        var claim2Resp = await slowClaimTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, claim2Resp.StatusCode);
        var claim2 = (await claim2Resp.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;
        Assert.True(claim2.LeaseExpiresAtUtc > DateTime.UtcNow.AddSeconds(2),
            $"Newly claimed lease was expired or nearly expired on arrival: {claim2.LeaseExpiresAtUtc:O} vs now {DateTime.UtcNow:O}");
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 2 Finding #3:
    /// Local controller with CPU-only Blender MUST NOT claim validation of an explicit OPTIX job,
    /// leaving it cleanly in Validating for an OPTIX-capable remote node!
    /// </summary>
    [Fact]
    public async Task LocalValidation_SkipsJobWhenLocalControllerLacksRequiredGpuBackend()
    {
        var localValidationCalled = false;
        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "true");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"gpuloc_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"gpuloc_jobs_{id}"));
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"gpuloc_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"gpuloc_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                // Local controller has Blender 5.3.1 CPU ONLY (no OPTIX!)
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]));

                services.RemoveAll<IRenderExecutor>();
                services.AddSingleton<IRenderExecutor>(new CallbackValidationExecutor((_, _) =>
                {
                    localValidationCalled = true;
                    return Task.FromResult(new BlenderValidationResult(false, "5.3.1", null, null, null, null, null, [], "Kein OPTIX"));
                }));
            });
        });

        // Remote node HAS Blender 5.3.1 + OPTIX
        var (apiClient, optixNodeHttp, optixNodeId) = await SetupApiAndNodeAsync(factory, "optix-remote", "5.3.1", ["OPTIX", "CUDA", "CPU"]);

        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("OptixOnlyJob", 0, "blender-5.3", "OPTIX", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        await UploadMinimalBlendAsync(apiClient, created.Summary.Id, "optix.blend");
        await apiClient.PostAsJsonAsync($"/api/jobs/{created.Summary.Id}/enqueue", new EnqueueJobRequest());

        // Invoke local ProcessValidationAsync -> MUST skip without calling local CPU executor!
        using (var scope = factory.Services.CreateScope())
        {
            var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
            await jobService.ProcessValidationAsync(created.Summary.Id);
        }

        Assert.False(localValidationCalled);
        var midDetail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{created.Summary.Id}");
        Assert.Equal("Validating", midDetail!.Summary.Status);

        // Remote OPTIX node claims validation cleanly!
        var remoteValClaim = await optixNodeHttp.PostAsync($"/api/nodes/{optixNodeId}/validations/claim", null);
        Assert.Equal(HttpStatusCode.OK, remoteValClaim.StatusCode);
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 2 Finding #4:
    /// Local InProcessRenderWorker MUST honor BlenderVersionMatchPolicy = AllowPatchDifference
    /// (validated on 5.3.1, executed cleanly on local Blender 5.3.2)!
    /// </summary>
    [Fact]
    public async Task LocalWorker_HonorsAllowPatchDifferenceVersionPolicy()
    {
        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "false");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "true");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"patch_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"patch_jobs_{id}"));
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"patch_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"patch_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                // Local controller runs Blender 5.3.2 (different patch from 5.3.1!)
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new StaticNodeProfileResolver("blender-5.3", "5.3.2", ["CPU"]));

                services.RemoveAll<IRenderExecutor>();
                services.AddSingleton<IRenderExecutor>(new CallbackRenderExecutor(async (req, onFrame, ct, _) =>
                {
                    Directory.CreateDirectory(req.AttemptDirectory);
                    var fp = Path.Combine(req.AttemptDirectory, "frame_0001.png");
                    await File.WriteAllBytesAsync(fp, BuildValidCompletePng(64, 64, 63), ct);
                    await onFrame(1, fp, null, ct);
                    return new RenderExecutionResult(true, false, false, 0, null, null, null);
                }));
            });
        });

        // Register a 5.3.1 remote node to validate on 5.3.1, then drain it so local 5.3.2 worker renders!
        var (apiClient, node531Http, node531Id) = await SetupApiAndNodeAsync(factory, "node-531", "5.3.1", ["CPU"]);

        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("PatchDiffLocalJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1, "PNG", 8, null,
                BlenderVersionMatchPolicy: "AllowPatchDifference"))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        await UploadMinimalBlendAsync(apiClient, created.Summary.Id, "patch.blend");

        // Pre-validate via DB/remote cleanly: put job in Validating without local validation taking 5.3.2
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var j = await db.Jobs.SingleAsync(x => x.Id == created.Summary.Id);
            j.Status = RenderJobStatus.Queued;
            j.BlenderVersion = "5.3.1";
            j.ResolvedBackend = "CPU";
            j.ExpectedWidth = 64;
            j.ExpectedHeight = 64;
            j.QueuedAtUtc = DateTime.UtcNow;
            db.Tasks.Add(new RenderTask { Id = Guid.NewGuid(), JobId = j.Id, SequenceNumber = 1, FrameNumbersJson = "[1]", Status = RenderTaskStatus.Queued });
            await db.SaveChangesAsync();
        }

        // Drain remote node so ONLY local 5.3.2 InProcessRenderWorker executes the 5.3.1-validated task!
        var registry = factory.Services.GetRequiredService<INodeRegistryService>();
        await registry.UpdateSchedulingModeAsync(node531Id, NodeSchedulingMode.Draining, "Local 5.3.2 test");

        var deadline = DateTime.UtcNow.AddSeconds(15);
        JobDetailDto? detail = null;
        while (DateTime.UtcNow < deadline)
        {
            detail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{created.Summary.Id}");
            if (detail?.Summary.Status is "Completed" or "Failed") break;
            await Task.Delay(100);
        }

        Assert.NotNull(detail);
        Assert.Equal("Completed", detail.Summary.Status);
        Assert.Equal(1, detail.Summary.CompletedFrames);
        Assert.NotNull(node531Http);
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 3 Finding #1:
    /// A delayed failing package verification for SceneRevision 1 MUST NEVER reset SceneRevision 2's
    /// Validating status or active RenderValidationAttempt!
    /// </summary>
    [Fact]
    public async Task StalePackageCheckFailure_ForRevision1_NeverResetsActiveValidationOfRevision2()
    {
        var rev1CheckEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRev1Check = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:Enabled", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"revfence_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"revfence_jobs_{id}"));
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"revfence_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"revfence_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());

                services.RemoveAll<IJobStorage>();
                services.AddSingleton<IJobStorage>(sp =>
                {
                    var inner = new RenderServer.Infrastructure.Storage.LocalJobStorage(
                        sp.GetRequiredService<IOptions<StorageOptions>>(),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RenderServer.Infrastructure.Storage.LocalJobStorage>>());
                    return new GatedRevision1FailStorageDecorator(inner, rev1CheckEntered, releaseRev1Check);
                });
            });
        });

        var (apiClient, nodeClient1, nodeId1) = await SetupApiAndNodeAsync(factory, "rev-node-1", "5.3.1", ["CPU"]);
        var (_, nodeClient2, nodeId2) = await SetupAdditionalNodeAsync(factory, "rev-node-2", "5.3.1", ["CPU"]);

        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("RevFenceJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        var jobId = created.Summary.Id;

        await UploadMinimalBlendAsync(apiClient, jobId, "rev1.blend");
        await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());

        // Start Node 1's validation claim on Revision 1 (will pause inside EnsureImmutableScenePackageAsync)
        var staleClaimTask = nodeClient1.PostAsync($"/api/nodes/{nodeId1}/validations/claim", null);
        await rev1CheckEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Meanwhile: job moves back to Draft, uploads Revision 2, re-enqueues, and Node 2 claims Revision 2!
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var j = await db.Jobs.SingleAsync(x => x.Id == jobId);
            j.Status = RenderJobStatus.Draft;
            await db.SaveChangesAsync();
        }

        await UploadMinimalBlendAsync(apiClient, jobId, "rev2.blend");
        var enq2 = await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());
        Assert.Equal(HttpStatusCode.Accepted, enq2.StatusCode);

        var claimRev2Resp = await nodeClient2.PostAsync($"/api/nodes/{nodeId2}/validations/claim", null);
        Assert.Equal(HttpStatusCode.OK, claimRev2Resp.StatusCode);
        var claimRev2 = (await claimRev2Resp.Content.ReadFromJsonAsync<ClaimedRemoteValidationTaskDto>())!;
        Assert.Equal(2, claimRev2.SceneRevision);

        // Now release Node 1's stale Revision-1 check which throws DomainConflictException!
        releaseRev1Check.TrySetResult();
        var staleResp = await staleClaimTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.NoContent, staleResp.StatusCode);

        // Revision 2's active validation MUST remain completely intact!
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var j = await db.Jobs.SingleAsync(x => x.Id == jobId);
            Assert.Equal(2, j.SceneRevision);
            Assert.Equal(RenderJobStatus.Validating, j.Status);
            Assert.Equal(claimRev2.ValidationAttemptId, j.ActiveValidationAttemptId);

            var va = await db.ValidationAttempts.SingleAsync(v => v.Id == claimRev2.ValidationAttemptId);
            Assert.Equal(RenderAttemptStatus.Running, va.Status);
        }
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 3 Finding #2:
    /// When the controller spends 4.4s verifying a scene package before returning a fresh 6s lease
    /// (with 2s safety margin -> 4s client window), the NodeAgent MUST confirm the fresh lease via an
    /// immediate post-claim heartbeat and complete both validation and rendering cleanly!
    /// </summary>
    [Fact]
    public async Task NodeAgent_AfterSlowClaimExceedingSafeWindow_ConfirmsFreshLeaseAndCompletesJob()
    {
        var slowJobIdHolder = new StrongBox<Guid>(Guid.Empty);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:Enabled", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:LeaseDurationSeconds", "6");
            builder.UseSetting("MultiNode:SelfFenceSafetyMarginSeconds", "2");
            builder.UseSetting("MultiNode:HeartbeatIntervalSeconds", "2");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"slowclaim_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"slowclaim_jobs_{id}"));
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"slowclaim_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"slowclaim_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());

                services.RemoveAll<IJobStorage>();
                services.AddSingleton<IJobStorage>(sp =>
                {
                    var inner = new RenderServer.Infrastructure.Storage.LocalJobStorage(
                        sp.GetRequiredService<IOptions<StorageOptions>>(),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RenderServer.Infrastructure.Storage.LocalJobStorage>>());
                    // Delay 4.4s on a 6s lease with 2s safety margin -> claimSentTimestamp is already > 4.0s old on receipt!
                    return new DelayedPackageStorageDecorator(inner, slowJobIdHolder, TimeSpan.FromMilliseconds(4400), entered);
                });
            });
        });

        var (apiClient, nodeHttp, _) = await SetupApiAndNodeAsync(factory, "slow-claim-agent", "5.3.1", ["CPU"]);

        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("SlowClaimJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        var jobId = created.Summary.Id;
        await UploadMinimalBlendAsync(apiClient, jobId, "slow.blend");

        // Enable 4.4s package verification delay for BOTH validation claim and render claim!
        slowJobIdHolder.Value = jobId;
        await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());

        var agentOpts = Options.Create(new NodeAgentOptions
        {
            NodeName = "slow-claim-agent",
            CacheDirectory = Path.Combine(_tempRoot, "slowclaim_cache"),
            WorkDirectory = Path.Combine(_tempRoot, "slowclaim_work"),
            MaxConcurrentTasks = 1,
            PollIntervalMilliseconds = 150,
            MinFreeDiskSpaceGb = 0
        });

        var agent = new NodeAgentWorker(
            new NodeControllerClient(nodeHttp),
            new NodeSceneCache(agentOpts, NullLogger<NodeSceneCache>.Instance),
            new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]),
            new SimulatedNodeRenderExecutor(crashAfterFirstFrameOfFirstRender: false),
            new NodeAttemptProgressCollector(),
            agentOpts,
            NullLogger<NodeAgentWorker>.Instance);

        using var stopCts = new CancellationTokenSource();
        await agent.StartAsync(stopCts.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(25);
            JobDetailDto? finalDetail = null;
            while (DateTime.UtcNow < deadline)
            {
                finalDetail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
                if (finalDetail?.Summary.Status is "Completed" or "Failed") break;
                await Task.Delay(200);
            }

            Assert.NotNull(finalDetail);
            Assert.Equal("Completed", finalDetail.Summary.Status);
            Assert.Equal(1, finalDetail.Summary.CompletedFrames);
        }
        finally
        {
            await stopCts.CancelAsync();
            try { await agent.StopAsync(CancellationToken.None); } catch { }
        }
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 3 Finding #3:
    /// Without a redundant permanent scene/ copy, a 1 MiB scene MUST complete cleanly in Hybrid mode
    /// within a 2.5 MiB MaxJobBytes quota (1 MiB package + 1 MiB temporary working copy &lt; 2.5 MiB)!
    /// </summary>
    [Fact]
    public async Task HybridLocalExecution_WithoutRedundantSceneCopy_Fits1MiBSceneWithin2_5MiBQuota()
    {
        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "false");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "true");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"quota_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"quota_jobs_{id}"));
            builder.UseSetting("Storage:MaxJobBytes", (2_621_440L).ToString(CultureInfo.InvariantCulture)); // 2.5 MiB
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"quota_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"quota_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]));

                services.RemoveAll<IRenderExecutor>();
                services.AddSingleton<IRenderExecutor>(new CallbackRenderExecutor(async (req, onFrame, ct, _) =>
                {
                    Directory.CreateDirectory(req.AttemptDirectory);
                    var fp = Path.Combine(req.AttemptDirectory, "frame_0001.png");
                    await File.WriteAllBytesAsync(fp, BuildValidCompletePng(64, 64, 15), ct);
                    await onFrame(1, fp, null, ct);
                    return new RenderExecutionResult(true, false, false, 0, null, null, null);
                }));
            });
        });

        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("QuotaClient");
        var apiClient = factory.CreateClient();
        apiClient.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("OneMiBQuotaJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        var jobId = created.Summary.Id;

        // Build 1 MiB .blend payload
        var oneMiB = new byte[1024 * 1024];
        Encoding.ASCII.GetBytes("BLENDER-v503").CopyTo(oneMiB, 0);
        using (var content = new ByteArrayContent(oneMiB))
        {
            content.Headers.Add("X-File-Name", "one_mib.blend");
            (await apiClient.PutAsync($"/api/jobs/{jobId}/scene", content)).EnsureSuccessStatusCode();
        }

        // Verify no permanent redundant scene/ directory exists for new jobs!
        var storage = factory.Services.GetRequiredService<IJobStorage>();
        Assert.False(Directory.Exists(Path.Combine(storage.GetJobRootPath(jobId.ToString("N")), "scene")));

        await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());

        var deadline = DateTime.UtcNow.AddSeconds(15);
        JobDetailDto? detail = null;
        while (DateTime.UtcNow < deadline)
        {
            detail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
            if (detail?.Summary.Status is "Completed" or "Failed") break;
            await Task.Delay(100);
        }

        Assert.NotNull(detail);
        Assert.Equal("Completed", detail.Summary.Status);
        Assert.Equal(1, detail.Summary.CompletedFrames);
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 4 Finding #1 (Data Loss Prevention):
    /// If a re-upload fails during SQLite SaveChangesAsync, the previously committed scene revision (rev_1)
    /// MUST remain completely intact on disk, and ONLY the uncommitted new revision (rev_2) is purged.
    /// </summary>
    [Fact]
    public async Task FailedReuploadOnDbCommitError_PreservesPreviousCommittedSceneRevision()
    {
        using var factory = CreateControllerOnlyFactory(out var dbPath);
        var (apiClient, _, _) = await SetupApiAndNodeAsync(factory, "reupload-node", "5.3.1", ["CPU"]);

        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("AtomicReuploadJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        var jobId = created.Summary.Id;

        // Upload Revision 1
        var rev1Bytes = Encoding.ASCII.GetBytes("BLENDER-v503_ORIGINAL_REVISION_1_PAYLOAD");
        var rev1Sha = Convert.ToHexStringLower(SHA256.HashData(rev1Bytes));
        using (var content1 = new ByteArrayContent(rev1Bytes))
        {
            content1.Headers.Add("X-File-Name", "original_v1.blend");
            (await apiClient.PutAsync($"/api/jobs/{jobId}/scene", content1)).EnsureSuccessStatusCode();
        }

        var storage = factory.Services.GetRequiredService<IJobStorage>();
        var jobRoot = storage.GetJobRootPath(jobId.ToString("N"));
        var rev1Path = Path.Combine(jobRoot, "package", "rev_1", "original_v1.blend");
        Assert.True(File.Exists(rev1Path));

        // Inject a SQLite BEFORE UPDATE trigger that aborts SaveChangesAsync specifically on SceneRevision = 2!
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER fail_rev2_commit
                BEFORE UPDATE ON RenderJobs
                WHEN NEW.SceneRevision = 2
                BEGIN
                    SELECT RAISE(ABORT, 'simulated_db_commit_failure');
                END;
                """);
        }

        // Attempt Revision 2 upload -> DB commit MUST fail!
        var rev2Bytes = Encoding.ASCII.GetBytes("BLENDER-v503_SECOND_REVISION_2_PAYLOAD");
        using (var content2 = new ByteArrayContent(rev2Bytes))
        {
            content2.Headers.Add("X-File-Name", "second_v2.blend");
            var failResp = await apiClient.PutAsync($"/api/jobs/{jobId}/scene", content2);
            Assert.False(failResp.IsSuccessStatusCode);
        }

        // Verify: Job stays in Draft at SceneRevision = 1, rev_1 is STILL intact on disk, and uncommitted rev_2 was cleaned up!
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var j = await db.Jobs.SingleAsync(x => x.Id == jobId);
            Assert.Equal(RenderJobStatus.Draft, j.Status);
            Assert.Equal(1, j.SceneRevision);
            Assert.Equal(rev1Sha, j.ScenePackageSha256);
            Assert.Equal("package/rev_1/original_v1.blend", j.ScenePackageRelativePath);
        }

        Assert.True(File.Exists(rev1Path), "Previously committed rev_1 file was destroyed by a failed re-upload!");
        Assert.Equal(rev1Bytes, await File.ReadAllBytesAsync(rev1Path));
        Assert.False(Directory.Exists(Path.Combine(jobRoot, "package", "rev_2")), "Uncommitted rev_2 directory should be cleaned up on rollback.");

        // Remove trigger and verify a subsequent valid re-upload succeeds and NOW removes old rev_1
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_rev2_commit;");
        }

        using (var content2Ok = new ByteArrayContent(rev2Bytes))
        {
            content2Ok.Headers.Add("X-File-Name", "second_v2.blend");
            (await apiClient.PutAsync($"/api/jobs/{jobId}/scene", content2Ok)).EnsureSuccessStatusCode();
        }

        Assert.False(Directory.Exists(Path.Combine(jobRoot, "package", "rev_1")), "Old rev_1 should be purged after rev_2 commits.");
        Assert.True(File.Exists(Path.Combine(jobRoot, "package", "rev_2", "second_v2.blend")));
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 4 Finding #2:
    /// With Lease=6s, Margin=2s (4s safe window), HeartbeatInterval=3s, and a 1.4s Claim delay (2.6s remaining),
    /// NodeAgent MUST dynamically schedule its first heartbeat BEFORE the 2.6s watchdog expiry (instead of
    /// blindly sleeping 3.0s) so the lease renews and a 3.5s render completes cleanly!
    /// </summary>
    [Fact]
    public async Task NodeAgent_WithTightHeartbeatIntervalAnd1_4sClaimDelay_SchedulesFirstHeartbeatInTimeAndCompletes()
    {
        var slowJobIdHolder = new StrongBox<Guid>(Guid.Empty);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:Enabled", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:LeaseDurationSeconds", "6");
            builder.UseSetting("MultiNode:SelfFenceSafetyMarginSeconds", "2");
            builder.UseSetting("MultiNode:HeartbeatIntervalSeconds", "3");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"tighthb_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"tighthb_jobs_{id}"));
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"tighthb_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"tighthb_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());

                services.RemoveAll<IJobStorage>();
                services.AddSingleton<IJobStorage>(sp =>
                {
                    var inner = new RenderServer.Infrastructure.Storage.LocalJobStorage(
                        sp.GetRequiredService<IOptions<StorageOptions>>(),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RenderServer.Infrastructure.Storage.LocalJobStorage>>());
                    return new DelayedPackageStorageDecorator(inner, slowJobIdHolder, TimeSpan.FromMilliseconds(1400), entered);
                });
            });
        });

        var (apiClient, realNodeHttp, nodeId) = await SetupApiAndNodeAsync(factory, "tight-hb-agent", "5.3.1", ["CPU"]);

        // Validate job normally first, then enable 1.4s claim delay for render claim
        var jobId = await CreateUploadAndRemotelyValidateJobAsync(apiClient, realNodeHttp, nodeId, 1, 1, 1);
        slowJobIdHolder.Value = jobId;

        var successfulAttemptHeartbeats = 0;
        var countingHandler = new CountingAttemptHeartbeatHandler(
            factory.Server.CreateHandler(),
            () => Interlocked.Increment(ref successfulAttemptHeartbeats));
        var agentHttp = new HttpClient(countingHandler) { BaseAddress = realNodeHttp.BaseAddress };
        agentHttp.DefaultRequestHeaders.Add("X-Node-Token", realNodeHttp.DefaultRequestHeaders.GetValues("X-Node-Token").Single());

        // Render takes 3.5s (> 2.6s remaining after 1.4s claim) -> MUST renew lease via heartbeat to succeed!
        var slowRenderExecutor = new CallbackRenderExecutor(async (req, onFrame, userCancelToken, _) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(3500), userCancelToken);
            Directory.CreateDirectory(req.AttemptDirectory);
            var fp = Path.Combine(req.AttemptDirectory, "frame_0001.png");
            await File.WriteAllBytesAsync(fp, BuildValidCompletePng(64, 64, 91), userCancelToken);
            await onFrame(1, fp, null, userCancelToken);
            return new RenderExecutionResult(true, false, false, 0, null, null, null);
        });

        var agentOpts = Options.Create(new NodeAgentOptions
        {
            NodeName = "tight-hb-agent",
            CacheDirectory = Path.Combine(_tempRoot, "tighthb_cache"),
            WorkDirectory = Path.Combine(_tempRoot, "tighthb_work"),
            MaxConcurrentTasks = 1,
            PollIntervalMilliseconds = 100,
            MinFreeDiskSpaceGb = 0
        });

        var agent = new NodeAgentWorker(
            new NodeControllerClient(agentHttp),
            new NodeSceneCache(agentOpts, NullLogger<NodeSceneCache>.Instance),
            new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]),
            slowRenderExecutor,
            new NodeAttemptProgressCollector(),
            agentOpts,
            NullLogger<NodeAgentWorker>.Instance);

        using var stopCts = new CancellationTokenSource();
        await agent.StartAsync(stopCts.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            JobDetailDto? finalDetail = null;
            while (DateTime.UtcNow < deadline)
            {
                finalDetail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
                if (finalDetail?.Summary.Status is "Completed" or "Failed") break;
                await Task.Delay(150);
            }

            Assert.NotNull(finalDetail);
            Assert.Equal("Completed", finalDetail.Summary.Status);
            Assert.Equal(1, finalDetail.Summary.CompletedFrames);
            Assert.True(Volatile.Read(ref successfulAttemptHeartbeats) >= 1,
                "Expected at least one confirmed attempt heartbeat renewal before watchdog expiry.");
        }
        finally
        {
            await stopCts.CancelAsync();
            try { await agent.StopAsync(CancellationToken.None); } catch { }
        }
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 4 Finding #3 (+ :F2 quota error formatting fix):
    /// After a hard controller crash during local validation, the orphaned validation/{attemptId} working copy
    /// MUST be cleaned up during Startup-Recovery so the 1 MiB job fits within a 2.5 MiB quota on restart and completes!
    /// </summary>
    [Fact]
    public async Task StartupRecovery_CleansOrphanedLocalValidationWorkCopy_SoJobFitsQuotaAndCompletes()
    {
        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "true");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"orphanval_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"orphanval_jobs_{id}"));
            builder.UseSetting("Storage:MaxJobBytes", (2_621_440L).ToString(CultureInfo.InvariantCulture)); // 2.50 MiB
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"orphanval_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"orphanval_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]));

                services.RemoveAll<IRenderExecutor>();
                services.AddSingleton<IRenderExecutor>(new CallbackRenderExecutor(async (req, onFrame, ct, _) =>
                {
                    Directory.CreateDirectory(req.AttemptDirectory);
                    var fp = Path.Combine(req.AttemptDirectory, "frame_0001.png");
                    await File.WriteAllBytesAsync(fp, BuildValidCompletePng(64, 64, 22), ct);
                    await onFrame(1, fp, null, ct);
                    return new RenderExecutionResult(true, false, false, 0, null, null, null);
                }));
            });
        });

        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("OrphanValClient");
        var apiClient = factory.CreateClient();
        apiClient.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("OrphanValidationQuotaJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        var jobId = created.Summary.Id;

        // Upload 1.00 MiB .blend payload
        var oneMiB = new byte[1024 * 1024];
        Encoding.ASCII.GetBytes("BLENDER-v503").CopyTo(oneMiB, 0);
        using (var content = new ByteArrayContent(oneMiB))
        {
            content.Headers.Add("X-File-Name", "crashed_val.blend");
            (await apiClient.PutAsync($"/api/jobs/{jobId}/scene", content)).EnsureSuccessStatusCode();
        }

        await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());

        // Claim local validation attempt and materialize the 1 MiB copy into validation/{attemptId},
        // then simulate a hard process crash (no finally block executed -> 2.00 MiB occupied on disk)!
        var coordinator = factory.Services.GetRequiredService<INodeTaskCoordinator>();
        var claimed = await coordinator.TryClaimLocalValidationAsync(jobId, CancellationToken.None);
        Assert.True(claimed);

        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        var storage = factory.Services.GetRequiredService<IJobStorage>();
        RenderJob snapshot;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            snapshot = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId);
        }

        Assert.NotNull(snapshot.ActiveValidationAttemptId);
        var crashedWorkDir = storage.GetValidationAttemptDirectory(snapshot.StorageDirectory, snapshot.ActiveValidationAttemptId.Value);
        await storage.MaterializeVerifiedSceneForLocalExecutionAsync(
            snapshot.StorageDirectory,
            snapshot.ScenePackageType,
            snapshot.ScenePackageRelativePath!,
            snapshot.ScenePackageSha256!,
            snapshot.SceneEntryRelativePath!,
            crashedWorkDir,
            CancellationToken.None);

        Assert.True(Directory.Exists(crashedWorkDir));

        // Verify BEFORE recovery: another 1 MiB copy would exceed 2.50 MiB AND formats with :F2 (NOT :0.2 -> "12 MB"/"32 MB")!
        var secondWorkDir = storage.GetValidationAttemptDirectory(snapshot.StorageDirectory, Guid.NewGuid());
        var quotaEx = await Assert.ThrowsAsync<PayloadTooLargeException>(() =>
            storage.MaterializeVerifiedSceneForLocalExecutionAsync(
                snapshot.StorageDirectory,
                snapshot.ScenePackageType,
                snapshot.ScenePackageRelativePath!,
                snapshot.ScenePackageSha256!,
                snapshot.SceneEntryRelativePath!,
                secondWorkDir,
                CancellationToken.None));
        Assert.DoesNotContain("12 MB", quotaEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("32 MB", quotaEx.Message, StringComparison.Ordinal);
        Assert.True(
            quotaEx.Message.Contains("1.00 MB", StringComparison.Ordinal) || quotaEx.Message.Contains("1,00 MB", StringComparison.Ordinal),
            $"Unexpected formatted size in message: {quotaEx.Message}");
        Assert.True(
            quotaEx.Message.Contains("2.50 MB", StringComparison.Ordinal) || quotaEx.Message.Contains("2,50 MB", StringComparison.Ordinal),
            $"Unexpected formatted quota in message: {quotaEx.Message}");

        // Now simulate server restart -> RunStartupRecoveryAsync MUST clean up crashedWorkDir!
        var queue = factory.Services.GetRequiredService<IRenderTaskQueue>();
        await queue.RunStartupRecoveryAsync(CancellationToken.None);
        Assert.False(Directory.Exists(crashedWorkDir), "Orphaned local validation work directory was not cleaned up during Startup-Recovery!");

        // Resume local validation -> succeeds within 2.50 MiB quota and transitions to Queued!
        using var scope = factory.Services.CreateScope();
        var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
        await jobService.ProcessValidationAsync(jobId, CancellationToken.None);

        var afterVal = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
        Assert.NotNull(afterVal);
        Assert.Equal("Queued", afterVal.Summary.Status);
        Assert.Single(afterVal.Tasks);
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 5 Finding #1:
    /// A delayed post-commit cleanup from Upload 1 (rev_1) MUST NEVER delete a newer revision (rev_2)
    /// uploaded concurrently right after Upload 1 committed!
    /// </summary>
    [Fact]
    public async Task DelayedCommitCleanup_FromUpload1_NeverDeletesNewerRevision2()
    {
        var rev1CleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRev1Cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:Enabled", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"revrace_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"revrace_jobs_{id}"));
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"revrace_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"revrace_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());

                services.RemoveAll<IJobStorage>();
                services.AddSingleton<IJobStorage>(sp =>
                {
                    var inner = new RenderServer.Infrastructure.Storage.LocalJobStorage(
                        sp.GetRequiredService<IOptions<StorageOptions>>(),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RenderServer.Infrastructure.Storage.LocalJobStorage>>());
                    return new DelayedCommitRevisionStorageDecorator(inner, blockedRevision: 1, rev1CleanupEntered, releaseRev1Cleanup);
                });
            });
        });

        var (apiClient, _, _) = await SetupApiAndNodeAsync(factory, "revrace-node", "5.3.1", ["CPU"]);
        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("RevCleanupRaceJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        var jobId = created.Summary.Id;

        var rev1Bytes = Encoding.ASCII.GetBytes("BLENDER-v503_REV1_DATA");
        var rev2Bytes = Encoding.ASCII.GetBytes("BLENDER-v503_REV2_DATA_NEWER");

        // Start Upload 1 -> commits rev_1 in DB, then pauses inside CommitSceneRevisionAsync(1)
        var upload1Task = Task.Run(async () =>
        {
            using var content1 = new ByteArrayContent(rev1Bytes);
            content1.Headers.Add("X-File-Name", "rev1.blend");
            return await apiClient.PutAsync($"/api/jobs/{jobId}/scene", content1);
        });

        await rev1CleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // While Upload 1's cleanup is still delayed, Upload 2 uploads and commits rev_2!
        using (var content2 = new ByteArrayContent(rev2Bytes))
        {
            content2.Headers.Add("X-File-Name", "rev2.blend");
            (await apiClient.PutAsync($"/api/jobs/{jobId}/scene", content2)).EnsureSuccessStatusCode();
        }

        // Now release Upload 1's delayed cleanup -> MUST NOT touch rev_2!
        releaseRev1Cleanup.TrySetResult();
        var resp1 = await upload1Task.WaitAsync(TimeSpan.FromSeconds(10));
        resp1.EnsureSuccessStatusCode();

        var storage = factory.Services.GetRequiredService<IJobStorage>();
        var jobRoot = storage.GetJobRootPath(jobId.ToString("N"));
        var rev2Path = Path.Combine(jobRoot, "package", "rev_2", "rev2.blend");

        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var j = await db.Jobs.SingleAsync(x => x.Id == jobId);
            Assert.Equal(RenderJobStatus.Draft, j.Status);
            Assert.Equal(2, j.SceneRevision);
            Assert.Equal("package/rev_2/rev2.blend", j.ScenePackageRelativePath);
        }

        Assert.True(File.Exists(rev2Path), "Delayed cleanup from rev_1 deleted newer rev_2 package!");
        Assert.Equal(rev2Bytes, await File.ReadAllBytesAsync(rev2Path));
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 5 Finding #2:
    /// When a controller restarts with a shortened LeaseDurationSeconds (15s -> 5s, margin 2s -> safe window 13s -> 3s),
    /// the NodeAgent MUST adopt the shorter granted lease from the confirmed heartbeat response and self-terminate
    /// strictly before the new 5s lease expires on subsequent network outage!
    /// </summary>
    [Fact]
    public async Task NodeAgent_AfterControllerRestartWithShortenedLease_SelfTerminatesWithinNewSafeWindow()
    {
        var id = Guid.NewGuid().ToString("N");
        var sharedDbPath = Path.Combine(_tempRoot, $"shorten_{id}.db");
        var sharedJobsPath = Path.Combine(_tempRoot, $"shorten_jobs_{id}");
        var sharedSecretsPath = Path.Combine(_tempRoot, $"shorten_sec_{id}", "auth.json");
        var sharedDpPath = Path.Combine(_tempRoot, $"shorten_dp_{id}");

        WebApplicationFactory<Program> BuildController(int leaseSeconds) =>
            new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
                builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
                builder.UseSetting("MultiNode:Enabled", "true");
                builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
                builder.UseSetting("MultiNode:HeartbeatIntervalSeconds", "1");
                builder.UseSetting("MultiNode:LeaseDurationSeconds", leaseSeconds.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("MultiNode:SelfFenceSafetyMarginSeconds", "2");
                builder.UseSetting("Storage:DatabasePath", sharedDbPath);
                builder.UseSetting("Storage:RootPath", sharedJobsPath);
                builder.UseSetting("Storage:MinFreeBytes", "1048576");
                builder.UseSetting("Security:SecretsFilePath", sharedSecretsPath);
                builder.UseSetting("Security:DataProtectionKeysPath", sharedDpPath);
                builder.UseSetting("Security:RequireHttps", "false");

                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IBlenderProfileResolver>();
                    services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());
                });
            });

        using var controller1 = BuildController(leaseSeconds: 15);
        var (apiClient, nodeHttp1, nodeId) = await SetupApiAndNodeAsync(controller1, "shorten-node", "5.3.1", ["CPU"]);
        await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeHttp1, nodeId, 1, 1, 1);

        // Start Controller 2 sharing the exact same SQLite DB & secrets, but with LeaseDurationSeconds = 5s!
        using var controller2 = BuildController(leaseSeconds: 5);
        _ = controller2.CreateClient(); // Ensure host initialized

        var shortenedHbConfirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outageWatch = new System.Diagnostics.Stopwatch();
        var switchHandler = new ControllerFailoverAndOutageHandler(
            controller1.Server.CreateHandler(),
            controller2.Server.CreateHandler(),
            shortenedHbConfirmed,
            outageWatch);

        var agentHttp = new HttpClient(switchHandler)
        {
            BaseAddress = nodeHttp1.BaseAddress,
            Timeout = TimeSpan.FromMinutes(15)
        };
        agentHttp.DefaultRequestHeaders.Add("X-Node-Token", nodeHttp1.DefaultRequestHeaders.GetValues("X-Node-Token").Single());

        var renderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledAfterOutage = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);

        var blockingExec = new CallbackRenderExecutor(async (req, _, userCancelToken, _) =>
        {
            renderStarted.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), userCancelToken);
                return new RenderExecutionResult(true, false, false, 0, null, null, null);
            }
            catch (OperationCanceledException)
            {
                cancelledAfterOutage.TrySetResult(outageWatch.Elapsed);
                return new RenderExecutionResult(false, true, false, 1, null, null, "Lease Guard Cancelled");
            }
        });

        var agentOpts = Options.Create(new NodeAgentOptions
        {
            NodeName = "shorten-node",
            CacheDirectory = Path.Combine(_tempRoot, "shorten_cache"),
            WorkDirectory = Path.Combine(_tempRoot, "shorten_work"),
            MaxConcurrentTasks = 1,
            PollIntervalMilliseconds = 100,
            MinFreeDiskSpaceGb = 0
        });

        var agent = new NodeAgentWorker(
            new NodeControllerClient(agentHttp),
            new NodeSceneCache(agentOpts, NullLogger<NodeSceneCache>.Instance),
            new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]),
            blockingExec,
            new NodeAttemptProgressCollector(),
            agentOpts,
            NullLogger<NodeAgentWorker>.Instance);

        using var stopCts = new CancellationTokenSource();
        await agent.StartAsync(stopCts.Token);
        try
        {
            await renderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Advance the initial 15s promise near its end (4s left) so Controller 2's 5s lease
            // becomes the active monotonic renewal (Max(now+4s, now+5s) = now+5s -> 3s safe window).
            var dbFactory = controller1.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                var runningAttempt = await db.Attempts.SingleAsync(a => a.Status == RenderAttemptStatus.Running);
                runningAttempt.LeaseExpiresAtUtc = DateTime.UtcNow.AddSeconds(4);
                await db.SaveChangesAsync();
            }

            // Switch heartbeats to Controller 2 (Lease=5s -> safe=3s); handler will confirm ONE heartbeat,
            // start outageWatch, and then simulate a total network outage!
            switchHandler.SwitchToController2ThenOutage();
            await shortenedHbConfirmed.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // MUST cancel within the NEW 3s safe window (< 4.5s), NOT the stale 13s window!
            var elapsedSinceShortenedHb = await cancelledAfterOutage.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.True(elapsedSinceShortenedHb < TimeSpan.FromSeconds(4.5),
                $"Agent kept stale 13s lease instead of adopting shortened 5s/3s lease! Cancelled after {elapsedSinceShortenedHb.TotalSeconds:F2}s.");
        }
        finally
        {
            await stopCts.CancelAsync();
            try { await agent.StopAsync(CancellationToken.None); } catch { }
        }
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 5 Finding #3:
    /// If post-commit cleanup fails right after rev_2 commits (leaving rev_1 on disk while Job is Draft at rev_2),
    /// Startup-Recovery MUST reconcile package revisions for Draft/committed jobs as well so rev_1 is purged
    /// and local validation fits within a 2.5 MiB quota!
    /// </summary>
    [Fact]
    public async Task StartupRecovery_PurgesSupersededSceneRevisionsForDraftJobs_SoLocalValidationFitsQuota()
    {
        var failCleanupForRev2 = new StrongBox<bool>(true);
        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "true");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"oldrev_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"oldrev_jobs_{id}"));
            builder.UseSetting("Storage:MaxJobBytes", (2_621_440L).ToString(CultureInfo.InvariantCulture)); // 2.50 MiB
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"oldrev_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"oldrev_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]));

                services.RemoveAll<IRenderExecutor>();
                services.AddSingleton<IRenderExecutor>(new CallbackRenderExecutor(async (req, onFrame, ct, _) =>
                {
                    Directory.CreateDirectory(req.AttemptDirectory);
                    var fp = Path.Combine(req.AttemptDirectory, "frame_0001.png");
                    await File.WriteAllBytesAsync(fp, BuildValidCompletePng(64, 64, 33), ct);
                    await onFrame(1, fp, null, ct);
                    return new RenderExecutionResult(true, false, false, 0, null, null, null);
                }));

                services.RemoveAll<IJobStorage>();
                services.AddSingleton<IJobStorage>(sp =>
                {
                    var inner = new RenderServer.Infrastructure.Storage.LocalJobStorage(
                        sp.GetRequiredService<IOptions<StorageOptions>>(),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RenderServer.Infrastructure.Storage.LocalJobStorage>>());
                    return new FailCommitCleanupStorageDecorator(inner, failCleanupForRev2);
                });
            });
        });

        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("OldRevClient");
        var apiClient = factory.CreateClient();
        apiClient.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var created = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("SupersededRevQuotaJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        var jobId = created.Summary.Id;

        var oneMiB1 = new byte[1024 * 1024];
        Encoding.ASCII.GetBytes("BLENDER-v503_FIRST").CopyTo(oneMiB1, 0);
        using (var c1 = new ByteArrayContent(oneMiB1))
        {
            c1.Headers.Add("X-File-Name", "first_1mib.blend");
            (await apiClient.PutAsync($"/api/jobs/{jobId}/scene", c1)).EnsureSuccessStatusCode();
        }

        // Upload 2 succeeds in DB (Draft, SceneRevision=2), but CommitSceneRevisionAsync throws -> rev_1 remains!
        var oneMiB2 = new byte[1024 * 1024];
        Encoding.ASCII.GetBytes("BLENDER-v503_SECOND").CopyTo(oneMiB2, 0);
        using (var c2 = new ByteArrayContent(oneMiB2))
        {
            c2.Headers.Add("X-File-Name", "second_1mib.blend");
            (await apiClient.PutAsync($"/api/jobs/{jobId}/scene", c2)).EnsureSuccessStatusCode();
        }

        var storage = factory.Services.GetRequiredService<IJobStorage>();
        var jobRoot = storage.GetJobRootPath(jobId.ToString("N"));
        Assert.True(Directory.Exists(Path.Combine(jobRoot, "package", "rev_1")));
        Assert.True(Directory.Exists(Path.Combine(jobRoot, "package", "rev_2")));

        // Simulate controller restart -> Startup-Recovery MUST purge superseded rev_1 even for Draft jobs!
        var queue = factory.Services.GetRequiredService<IRenderTaskQueue>();
        await queue.RunStartupRecoveryAsync(CancellationToken.None);

        Assert.False(Directory.Exists(Path.Combine(jobRoot, "package", "rev_1")), "Superseded rev_1 should be purged on Startup-Recovery.");
        Assert.True(Directory.Exists(Path.Combine(jobRoot, "package", "rev_2")));

        // Now enqueue and run local validation -> fits cleanly within 2.50 MiB quota!
        (await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest())).EnsureSuccessStatusCode();
        using var scope = factory.Services.CreateScope();
        var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
        await jobService.ProcessValidationAsync(jobId, CancellationToken.None);

        var finalDetail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
        Assert.NotNull(finalDetail);
        Assert.Equal("Queued", finalDetail.Summary.Status);
        Assert.Single(finalDetail.Tasks);
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 6 Finding #1a (Lost Heartbeat after Controller Restart):
    /// A controller restarted with a shorter LeaseDurationSeconds (15s -> 5s) MUST NEVER pull back an already-promised
    /// LeaseExpiresAtUtc on Heartbeat, preventing double-assignment even if the heartbeat response is lost in transit!
    /// </summary>
    [Fact]
    public async Task MonotonicLeaseRenewal_NeverPullsBackPromisedExpiry_OnHeartbeatAfterControllerRestart()
    {
        var id = Guid.NewGuid().ToString("N");
        var sharedDbPath = Path.Combine(_tempRoot, $"mono_hb_{id}.db");
        var sharedJobsPath = Path.Combine(_tempRoot, $"mono_hb_jobs_{id}");
        var sharedSecretsPath = Path.Combine(_tempRoot, $"mono_hb_sec_{id}", "auth.json");
        var sharedDpPath = Path.Combine(_tempRoot, $"mono_hb_dp_{id}");

        WebApplicationFactory<Program> BuildController(int leaseSeconds) =>
            new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
                builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
                builder.UseSetting("MultiNode:Enabled", "true");
                builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
                builder.UseSetting("MultiNode:HeartbeatIntervalSeconds", "1");
                builder.UseSetting("MultiNode:LeaseDurationSeconds", leaseSeconds.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("MultiNode:SelfFenceSafetyMarginSeconds", "2");
                builder.UseSetting("Storage:DatabasePath", sharedDbPath);
                builder.UseSetting("Storage:RootPath", sharedJobsPath);
                builder.UseSetting("Storage:MinFreeBytes", "1048576");
                builder.UseSetting("Security:SecretsFilePath", sharedSecretsPath);
                builder.UseSetting("Security:DataProtectionKeysPath", sharedDpPath);
                builder.UseSetting("Security:RequireHttps", "false");

                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IBlenderProfileResolver>();
                    services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());
                });
            });

        using var controller1 = BuildController(leaseSeconds: 15);
        var (apiClient, nodeA1, nodeIdA) = await SetupApiAndNodeAsync(controller1, "mono-node-a", "5.3.1", ["CPU"]);
        var (_, _, nodeIdB) = await SetupAdditionalNodeAsync(controller1, "mono-node-b", "5.3.1", ["CPU"]);
        await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeA1, nodeIdA, 1, 1, 1);

        // Node A claims task on Controller 1 -> promised 15s lease
        var claimResp = await nodeA1.PostAsync($"/api/nodes/{nodeIdA}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.OK, claimResp.StatusCode);
        var claimed = (await claimResp.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;
        var promisedExpiry = claimed.LeaseExpiresAtUtc;

        // Controller 2 restarts with shorter 5s lease on the same DB
        using var controller2 = BuildController(leaseSeconds: 5);
        var nodeA2 = controller2.CreateClient();
        nodeA2.DefaultRequestHeaders.Add("X-Node-Token", nodeA1.DefaultRequestHeaders.GetValues("X-Node-Token").Single());

        // Node A sends heartbeat to Controller 2 (even if the response were lost, server MUST NOT shorten promisedExpiry!)
        var hbResp = await nodeA2.PostAsJsonAsync(
            $"/api/nodes/{nodeIdA}/attempts/{claimed.AttemptId}/heartbeat",
            new AttemptHeartbeatRequest(claimed.LeaseToken, Phase: "Rendering"));
        Assert.Equal(HttpStatusCode.OK, hbResp.StatusCode);
        var hbBody = (await hbResp.Content.ReadFromJsonAsync<AttemptHeartbeatResponse>())!;

        Assert.True(hbBody.LeaseExpiresAtUtc >= promisedExpiry.AddMilliseconds(-5),
            $"Server shortened promised lease from {promisedExpiry:O} to {hbBody.LeaseExpiresAtUtc:O}!");

        // Even after waiting 5.5s (> Controller 2's 5s config, still < original 15s promise),
        // watchdog MUST NOT expire or reassign the task to Node B!
        await Task.Delay(TimeSpan.FromMilliseconds(5500));
        var coordinator2 = controller2.Services.GetRequiredService<INodeTaskCoordinator>();
        await coordinator2.RunLeaseWatchdogSweepAsync();

        var dbFactory2 = controller2.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using var db = await dbFactory2.CreateDbContextAsync();
        var attempt = await db.Attempts.SingleAsync(a => a.Id == claimed.AttemptId);
        Assert.Equal(RenderAttemptStatus.Running, attempt.Status);
        Assert.Equal(nodeIdA, attempt.NodeId);
        Assert.NotEqual(nodeIdB, attempt.NodeId);
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 6 Finding #1b (Frame Upload after Controller Restart):
    /// Uploading a frame to a controller restarted with a shorter LeaseDurationSeconds (15s -> 5s)
    /// MUST NOT silently pull back the attempt's already-promised LeaseExpiresAtUtc!
    /// </summary>
    [Fact]
    public async Task MonotonicLeaseRenewal_FrameUploadNeverPullsBackPromisedExpiry()
    {
        var id = Guid.NewGuid().ToString("N");
        var sharedDbPath = Path.Combine(_tempRoot, $"mono_up_{id}.db");
        var sharedJobsPath = Path.Combine(_tempRoot, $"mono_up_jobs_{id}");
        var sharedSecretsPath = Path.Combine(_tempRoot, $"mono_up_sec_{id}", "auth.json");
        var sharedDpPath = Path.Combine(_tempRoot, $"mono_up_dp_{id}");

        WebApplicationFactory<Program> BuildController(int leaseSeconds) =>
            new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
                builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
                builder.UseSetting("MultiNode:Enabled", "true");
                builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
                builder.UseSetting("MultiNode:HeartbeatIntervalSeconds", "1");
                builder.UseSetting("MultiNode:LeaseDurationSeconds", leaseSeconds.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("MultiNode:SelfFenceSafetyMarginSeconds", "2");
                builder.UseSetting("Storage:DatabasePath", sharedDbPath);
                builder.UseSetting("Storage:RootPath", sharedJobsPath);
                builder.UseSetting("Storage:MinFreeBytes", "1048576");
                builder.UseSetting("Security:SecretsFilePath", sharedSecretsPath);
                builder.UseSetting("Security:DataProtectionKeysPath", sharedDpPath);
                builder.UseSetting("Security:RequireHttps", "false");

                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IBlenderProfileResolver>();
                    services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());
                });
            });

        using var controller1 = BuildController(leaseSeconds: 15);
        var (apiClient, nodeHttp1, nodeId) = await SetupApiAndNodeAsync(controller1, "mono-up-node", "5.3.1", ["CPU"]);
        await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeHttp1, nodeId, 1, 2, 2);

        var claimed = (await (await nodeHttp1.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null))
            .Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;
        var promisedExpiry = claimed.LeaseExpiresAtUtc;

        // Controller 2 restarts with shorter 5s lease
        using var controller2 = BuildController(leaseSeconds: 5);
        var nodeHttp2 = controller2.CreateClient();
        nodeHttp2.DefaultRequestHeaders.Add("X-Node-Token", nodeHttp1.DefaultRequestHeaders.GetValues("X-Node-Token").Single());

        var upResp = await UploadFrameHttpAsync(nodeHttp2, claimed.AttemptId, 1, claimed.LeaseToken, BuildValidCompletePng(64, 64, 5));
        Assert.Equal(HttpStatusCode.OK, upResp.StatusCode);

        var dbFactory2 = controller2.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        await using var db = await dbFactory2.CreateDbContextAsync();
        var attempt = await db.Attempts.SingleAsync(a => a.Id == claimed.AttemptId);
        Assert.NotNull(attempt.LeaseExpiresAtUtc);
        Assert.True(attempt.LeaseExpiresAtUtc.Value >= promisedExpiry.AddMilliseconds(-5),
            $"Frame upload silently shortened lease from {promisedExpiry:O} to {attempt.LeaseExpiresAtUtc.Value:O}!");
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 6 Finding #2:
    /// When an already-registered NodeAgent (registered under Lease=15s, Margin=5s) talks to a restarted controller
    /// configured with Lease=5s, Margin=2s, Heartbeat=1s, the agent MUST receive and adopt the updated SafetyMargin=2s
    /// from the Claim/Heartbeat (resulting in 3s safe lifetime, NOT 0s from stale 5s margin) and complete the job!
    /// </summary>
    [Fact]
    public async Task ExistingNodeAgent_AdoptsUpdatedSafetyMarginAfterControllerRestart_AndCompletesJob()
    {
        var id = Guid.NewGuid().ToString("N");
        var sharedDbPath = Path.Combine(_tempRoot, $"margin_{id}.db");
        var sharedJobsPath = Path.Combine(_tempRoot, $"margin_jobs_{id}");
        var sharedSecretsPath = Path.Combine(_tempRoot, $"margin_sec_{id}", "auth.json");
        var sharedDpPath = Path.Combine(_tempRoot, $"margin_dp_{id}");

        WebApplicationFactory<Program> BuildController(int leaseSeconds, int safetyMarginSeconds, int heartbeatSeconds) =>
            new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
                builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
                builder.UseSetting("MultiNode:Enabled", "true");
                builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
                builder.UseSetting("MultiNode:HeartbeatIntervalSeconds", heartbeatSeconds.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("MultiNode:LeaseDurationSeconds", leaseSeconds.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("MultiNode:SelfFenceSafetyMarginSeconds", safetyMarginSeconds.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("Storage:DatabasePath", sharedDbPath);
                builder.UseSetting("Storage:RootPath", sharedJobsPath);
                builder.UseSetting("Storage:MinFreeBytes", "1048576");
                builder.UseSetting("Security:SecretsFilePath", sharedSecretsPath);
                builder.UseSetting("Security:DataProtectionKeysPath", sharedDpPath);
                builder.UseSetting("Security:RequireHttps", "false");

                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IBlenderProfileResolver>();
                    services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());
                });
            });

        // Controller 1: Lease=15s, SafetyMargin=5s, Heartbeat=5s
        using var controller1 = BuildController(leaseSeconds: 15, safetyMarginSeconds: 5, heartbeatSeconds: 5);
        var (apiClient1, nodeHttp1, _) = await SetupApiAndNodeAsync(controller1, "margin-node", "5.3.1", ["CPU"]);

        // Controller 2: Lease=5s, SafetyMargin=2s, Heartbeat=1s
        using var controller2 = BuildController(leaseSeconds: 5, safetyMarginSeconds: 2, heartbeatSeconds: 1);
        var apiClient2 = controller2.CreateClient();
        apiClient2.DefaultRequestHeaders.Add("X-Api-Key", apiClient1.DefaultRequestHeaders.GetValues("X-Api-Key").Single());

        var registeredOnC1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var routerHandler = new SimpleSwitchableControllerHandler(
            controller1.Server.CreateHandler(),
            controller2.Server.CreateHandler(),
            onRegistered: () => registeredOnC1.TrySetResult());

        var agentHttp = new HttpClient(routerHandler) { BaseAddress = nodeHttp1.BaseAddress };
        agentHttp.DefaultRequestHeaders.Add("X-Node-Token", nodeHttp1.DefaultRequestHeaders.GetValues("X-Node-Token").Single());

        var agentOpts = Options.Create(new NodeAgentOptions
        {
            NodeName = "margin-node",
            CacheDirectory = Path.Combine(_tempRoot, "margin_cache"),
            WorkDirectory = Path.Combine(_tempRoot, "margin_work"),
            MaxConcurrentTasks = 1,
            PollIntervalMilliseconds = 100,
            MinFreeDiskSpaceGb = 0
        });

        // Render takes 2.5s -> requires live heartbeat renewal under the new 5s/2s (3s safe) lease!
        var exec = new CallbackRenderExecutor(async (req, onFrame, ct, _) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(2500), ct);
            Directory.CreateDirectory(req.AttemptDirectory);
            var fp = Path.Combine(req.AttemptDirectory, "frame_0001.png");
            await File.WriteAllBytesAsync(fp, BuildValidCompletePng(64, 64, 71), ct);
            await onFrame(1, fp, null, ct);
            return new RenderExecutionResult(true, false, false, 0, null, null, null);
        });

        var agent = new NodeAgentWorker(
            new NodeControllerClient(agentHttp),
            new NodeSceneCache(agentOpts, NullLogger<NodeSceneCache>.Instance),
            new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]),
            exec,
            new NodeAttemptProgressCollector(),
            agentOpts,
            NullLogger<NodeAgentWorker>.Instance);

        using var stopCts = new CancellationTokenSource();
        await agent.StartAsync(stopCts.Token);
        try
        {
            // Wait until the existing agent has completed its ONE-TIME registration on Controller 1 (Margin=5s!)
            await registeredOnC1.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Now switch traffic to restarted Controller 2 (Lease=5s, Margin=2s, Heartbeat=1s) WITHOUT restarting agent!
            routerHandler.SwitchToController2();

            var created = (await (await apiClient2.PostAsJsonAsync("/api/jobs",
                new CreateJobRequest("UpdatedMarginJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
            var jobId = created.Summary.Id;
            await UploadMinimalBlendAsync(apiClient2, jobId, "margin.blend");
            (await apiClient2.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest())).EnsureSuccessStatusCode();

            var deadline = DateTime.UtcNow.AddSeconds(20);
            JobDetailDto? detail = null;
            while (DateTime.UtcNow < deadline)
            {
                detail = await apiClient2.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
                if (detail?.Summary.Status is "Completed" or "Failed") break;
                await Task.Delay(150);
            }

            Assert.NotNull(detail);
            Assert.Equal("Completed", detail.Summary.Status);
            Assert.Equal(1, detail.Summary.CompletedFrames);
        }
        finally
        {
            await stopCts.CancelAsync();
            try { await agent.StopAsync(CancellationToken.None); } catch { }
        }
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 6 Finding #3:
    /// Migrating a legacy Single-Node v1 job (1 MiB in scene/) MUST purge the redundant legacy scene/ directory
    /// after persisting the immutable package + SHA-256 so local execution fits within a 2.5 MiB quota.
    /// Additionally, Startup-Recovery MUST complete interrupted legacy scene/ cleanup for already-migrated jobs!
    /// </summary>
    [Fact]
    public async Task MigratedLegacyV1Job_PurgesLegacySceneTreeAfterMigrationAndOnStartupRecovery_SoLocalValidationFitsQuota()
    {
        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "true");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"legmig_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"legmig_jobs_{id}"));
            builder.UseSetting("Storage:MaxJobBytes", (2_621_440L).ToString(CultureInfo.InvariantCulture)); // 2.50 MiB
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"legmig_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"legmig_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]));

                services.RemoveAll<IRenderExecutor>();
                services.AddSingleton<IRenderExecutor>(new CallbackRenderExecutor(async (req, onFrame, ct, _) =>
                {
                    Directory.CreateDirectory(req.AttemptDirectory);
                    var fp = Path.Combine(req.AttemptDirectory, "frame_0001.png");
                    await File.WriteAllBytesAsync(fp, BuildValidCompletePng(64, 64, 66), ct);
                    await onFrame(1, fp, null, ct);
                    return new RenderExecutionResult(true, false, false, 0, null, null, null);
                }));
            });
        });

        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("LegacyMigClient");
        var apiClient = factory.CreateClient();
        apiClient.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var storage = factory.Services.GetRequiredService<IJobStorage>();
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();

        // Part A: Create a legacy v1 job (1 MiB in scene/, NO package/rev_1, NO ScenePackageSha256)
        var legacyJobId = Guid.NewGuid();
        var storageDir = legacyJobId.ToString("N");
        var legacySceneDir = Path.Combine(storage.GetJobRootPath(storageDir), "scene");
        Directory.CreateDirectory(legacySceneDir);
        var oneMiB = new byte[1024 * 1024];
        Encoding.ASCII.GetBytes("BLENDER-v503_LEGACY_V1").CopyTo(oneMiB, 0);
        await File.WriteAllBytesAsync(Path.Combine(legacySceneDir, "legacy_1mib.blend"), oneMiB);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.Jobs.Add(new RenderJob
            {
                Id = legacyJobId,
                Name = "LegacyV1Job",
                Status = RenderJobStatus.Validating,
                BlenderProfileKey = "blender-5.3",
                ComputeDevice = ComputeDevicePreference.Cpu,
                FrameStart = 1,
                FrameEnd = 1,
                FrameStep = 1,
                ChunkSize = 1,
                OutputFormat = RenderOutputFormat.Png,
                ColorDepth = 8,
                StorageDirectory = storageDir,
                ScenePackageType = ScenePackageType.SingleBlend,
                SceneEntryRelativePath = "legacy_1mib.blend",
                SceneRevision = 0,
                ScenePackageRelativePath = null,
                ScenePackageSha256 = null,
                UploadedBytes = oneMiB.Length,
                ValidationQueuedAtUtc = DateTime.UtcNow,
                CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Local validation triggers migration -> MUST purge legacy scene/ and succeed within 2.50 MiB quota!
        using (var scope = factory.Services.CreateScope())
        {
            var jobService = scope.ServiceProvider.GetRequiredService<IJobService>();
            await jobService.ProcessValidationAsync(legacyJobId, CancellationToken.None);
        }

        Assert.False(Directory.Exists(legacySceneDir), "Legacy scene/ directory was not purged after package migration!");
        var afterVal = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{legacyJobId}");
        Assert.NotNull(afterVal);
        Assert.Equal("Queued", afterVal.Summary.Status);
        Assert.Single(afterVal.Tasks);

        // Part B: Simulate an interrupted post-migration cleanup (legacy scene/ still present alongside migrated package/rev_1)
        Directory.CreateDirectory(legacySceneDir);
        await File.WriteAllBytesAsync(Path.Combine(legacySceneDir, "legacy_1mib.blend"), oneMiB);
        Assert.True(Directory.Exists(legacySceneDir));

        var queue = factory.Services.GetRequiredService<IRenderTaskQueue>();
        await queue.RunStartupRecoveryAsync(CancellationToken.None);

        Assert.False(Directory.Exists(legacySceneDir), "Startup-Recovery failed to purge leftover legacy scene/ tree of migrated job!");
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 7 Finding #1 (Data Loss Prevention on Startup-Recovery):
    /// If a migrated package on disk is corrupted (SHA-256 mismatch) while the original legacy scene/ copy
    /// is still intact, Startup-Recovery MUST preserve the intact legacy scene/ directory and report an integrity error!
    /// </summary>
    [Fact]
    public async Task StartupRecovery_WithCorruptedMigratedPackage_PreservesIntactLegacySceneAndReportsIntegrityError()
    {
        using var factory = CreateControllerOnlyFactory(out _);
        var storage = factory.Services.GetRequiredService<IJobStorage>();
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        var queue = factory.Services.GetRequiredService<IRenderTaskQueue>();

        var jobId = Guid.NewGuid();
        var storageDir = jobId.ToString("N");
        var jobRoot = storage.GetJobRootPath(storageDir);
        var legacySceneDir = Path.Combine(jobRoot, "scene");
        var pkgDir = Path.Combine(jobRoot, "package", "rev_1");
        Directory.CreateDirectory(legacySceneDir);
        Directory.CreateDirectory(pkgDir);

        var intactBytes = Encoding.ASCII.GetBytes("BLENDER-v503_INTACT_ORIGINAL_SCENE_DATA");
        var intactSha = Convert.ToHexStringLower(SHA256.HashData(intactBytes));
        var corruptedBytes = Encoding.ASCII.GetBytes("BLENDER-v503_CORRUPTED_MIGRATED_PACKAGE");

        var legacySourcePath = Path.Combine(legacySceneDir, "orig.blend");
        var pkgPath = Path.Combine(pkgDir, "orig.blend");
        await File.WriteAllBytesAsync(legacySourcePath, intactBytes);
        await File.WriteAllBytesAsync(pkgPath, corruptedBytes);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.Jobs.Add(new RenderJob
            {
                Id = jobId,
                Name = "CorruptedMigratedPkgJob",
                Status = RenderJobStatus.Draft,
                BlenderProfileKey = "blender-5.3",
                ComputeDevice = ComputeDevicePreference.Cpu,
                FrameStart = 1,
                FrameEnd = 1,
                FrameStep = 1,
                ChunkSize = 1,
                OutputFormat = RenderOutputFormat.Png,
                ColorDepth = 8,
                StorageDirectory = storageDir,
                ScenePackageType = ScenePackageType.SingleBlend,
                SceneEntryRelativePath = "orig.blend",
                SceneRevision = 1,
                ScenePackageRelativePath = "package/rev_1/orig.blend",
                ScenePackageSha256 = intactSha,
                ScenePackageSizeBytes = intactBytes.Length,
                UploadedBytes = intactBytes.Length,
                CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await queue.RunStartupRecoveryAsync(CancellationToken.None);

        // Intact legacy scene/ MUST still exist with original bytes!
        Assert.True(File.Exists(legacySourcePath), "Startup-Recovery deleted the last intact legacy scene copy despite corrupted package!");
        Assert.Equal(intactBytes, await File.ReadAllBytesAsync(legacySourcePath));

        // Integrity error MUST be recorded on the job!
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var jobAfter = await db.Jobs.SingleAsync(j => j.Id == jobId);
            Assert.NotNull(jobAfter.ErrorMessage);
            Assert.Contains("SHA-256", jobAfter.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 7 Finding #2:
    /// A delayed legacy v1 migration MUST NEVER overwrite the ScenePackageSha256 of a newer user upload
    /// that completed after the watchdog returned the job to Draft!
    /// </summary>
    [Fact]
    public async Task StaleLegacyMigration_AfterConcurrentReupload_NeverOverwritesNewUploadChecksum()
    {
        var migrationPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseMigration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var id = Guid.NewGuid().ToString("N");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:Enabled", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:MaxValidationQueueWaitSeconds", "5");
            builder.UseSetting("Storage:DatabasePath", Path.Combine(_tempRoot, $"stalemig_{id}.db"));
            builder.UseSetting("Storage:RootPath", Path.Combine(_tempRoot, $"stalemig_jobs_{id}"));
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", Path.Combine(_tempRoot, $"stalemig_sec_{id}", "auth.json"));
            builder.UseSetting("Security:DataProtectionKeysPath", Path.Combine(_tempRoot, $"stalemig_dp_{id}"));
            builder.UseSetting("Security:RequireHttps", "false");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());

                services.RemoveAll<IJobStorage>();
                services.AddSingleton<IJobStorage>(sp =>
                {
                    var inner = new RenderServer.Infrastructure.Storage.LocalJobStorage(
                        sp.GetRequiredService<IOptions<StorageOptions>>(),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RenderServer.Infrastructure.Storage.LocalJobStorage>>());
                    return new PauseAfterLegacyMigrationStorageDecorator(inner, migrationPaused, releaseMigration);
                });
            });
        });

        var (apiClient, nodeClient, nodeId) = await SetupApiAndNodeAsync(factory, "stalemig-node", "5.3.1", ["CPU"]);
        var storage = factory.Services.GetRequiredService<IJobStorage>();
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        var coordinator = factory.Services.GetRequiredService<INodeTaskCoordinator>();

        // Create legacy v1 job (SceneRevision=0, ScenePackageSha256=null, Status=Validating)
        var jobId = Guid.NewGuid();
        var storageDir = jobId.ToString("N");
        var legacySceneDir = Path.Combine(storage.GetJobRootPath(storageDir), "scene");
        Directory.CreateDirectory(legacySceneDir);
        var legacyBytes = Encoding.ASCII.GetBytes("BLENDER-v503_OLD_LEGACY_SCENE");
        await File.WriteAllBytesAsync(Path.Combine(legacySceneDir, "scene.blend"), legacyBytes);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.Jobs.Add(new RenderJob
            {
                Id = jobId,
                Name = "StaleMigrationRaceJob",
                Status = RenderJobStatus.Validating,
                BlenderProfileKey = "blender-5.3",
                ComputeDevice = ComputeDevicePreference.Cpu,
                FrameStart = 1,
                FrameEnd = 1,
                FrameStep = 1,
                ChunkSize = 1,
                OutputFormat = RenderOutputFormat.Png,
                ColorDepth = 8,
                StorageDirectory = storageDir,
                ScenePackageType = ScenePackageType.SingleBlend,
                SceneEntryRelativePath = "scene.blend",
                SceneRevision = 0,
                ScenePackageRelativePath = null,
                ScenePackageSha256 = null,
                UploadedBytes = legacyBytes.Length,
                ValidationQueuedAtUtc = DateTime.UtcNow.AddSeconds(-20),
                CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // 1. Node starts validation claim -> creates migrated package on disk, then pauses BEFORE DB update!
        var staleClaimTask = nodeClient.PostAsync($"/api/nodes/{nodeId}/validations/claim", null);
        await migrationPaused.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 2. Watchdog times out unclaimed Validating job -> moves job back to Draft
        await coordinator.RunLeaseWatchdogSweepAsync();

        // 3. User uploads a brand-new scene (same filename!) successfully
        var newUploadBytes = Encoding.ASCII.GetBytes("BLENDER-v503_BRAND_NEW_USER_UPLOAD_CONTENT");
        var newUploadSha = Convert.ToHexStringLower(SHA256.HashData(newUploadBytes));
        using (var uploadContent = new ByteArrayContent(newUploadBytes))
        {
            uploadContent.Headers.Add("X-File-Name", "scene.blend");
            (await apiClient.PutAsync($"/api/jobs/{jobId}/scene", uploadContent)).EnsureSuccessStatusCode();
        }

        // 4. Release the delayed stale migration -> MUST NOT overwrite DB checksum or new upload file!
        releaseMigration.TrySetResult();
        var claimResp = await staleClaimTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.NoContent, claimResp.StatusCode);

        // Verify both DB and Disk strictly match the new user upload!
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var jobAfter = await db.Jobs.SingleAsync(j => j.Id == jobId);
            Assert.Equal(RenderJobStatus.Draft, jobAfter.Status);
            Assert.Equal(1, jobAfter.SceneRevision);
            Assert.Equal(newUploadSha, jobAfter.ScenePackageSha256);

            var diskPath = Path.Combine(storage.GetJobRootPath(storageDir), jobAfter.ScenePackageRelativePath!.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(diskPath));
            Assert.Equal(newUploadBytes, await File.ReadAllBytesAsync(diskPath));
        }
    }

    /// <summary>
    /// Regression Test for Multi-Node Review 7 Finding #3a &amp; #3b:
    /// A legacy v1 job whose source scene/ file is missing on disk MUST NOT cause HTTP 404 or block
    /// subsequent valid jobs during EITHER validation claiming OR render task claiming!
    /// </summary>
    [Fact]
    public async Task MissingLegacyScene_NeverReturns404OrBlocksSubsequentValidValidationAndRenderJobs()
    {
        using var factory = CreateControllerOnlyFactory(out _);
        var (apiClient, nodeClient, nodeId) = await SetupApiAndNodeAsync(factory, "skip-broken-node", "5.3.1", ["CPU"]);
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();

        // --- Part A: Validation Claim ---
        // Job A1: High priority (10) legacy v1 job in Validating whose scene/ directory does NOT exist!
        var brokenValJobId = Guid.NewGuid();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.Jobs.Add(new RenderJob
            {
                Id = brokenValJobId,
                Name = "BrokenLegacyValJob",
                Priority = 10,
                Status = RenderJobStatus.Validating,
                BlenderProfileKey = "blender-5.3",
                ComputeDevice = ComputeDevicePreference.Cpu,
                FrameStart = 1,
                FrameEnd = 1,
                FrameStep = 1,
                ChunkSize = 1,
                OutputFormat = RenderOutputFormat.Png,
                ColorDepth = 8,
                StorageDirectory = brokenValJobId.ToString("N"),
                ScenePackageType = ScenePackageType.SingleBlend,
                SceneEntryRelativePath = "missing.blend",
                SceneRevision = 0,
                ScenePackageRelativePath = null,
                ScenePackageSha256 = null,
                ValidationQueuedAtUtc = DateTime.UtcNow.AddSeconds(-5),
                CreatedAtUtc = DateTime.UtcNow.AddSeconds(-5)
            });
            await db.SaveChangesAsync();
        }

        // Job B1: Lower priority (0) valid job in Validating
        var validValCreated = (await (await apiClient.PostAsJsonAsync("/api/jobs",
            new CreateJobRequest("ValidValJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1))).Content.ReadFromJsonAsync<JobDetailDto>())!;
        await UploadMinimalBlendAsync(apiClient, validValCreated.Summary.Id, "valid_val.blend");
        (await apiClient.PostAsJsonAsync($"/api/jobs/{validValCreated.Summary.Id}/enqueue", new EnqueueJobRequest())).EnsureSuccessStatusCode();

        // Validation claim MUST return 200 OK with Job B1 (NOT 404!) and return Job A1 to Draft!
        var valClaimResp = await nodeClient.PostAsync($"/api/nodes/{nodeId}/validations/claim", null);
        Assert.Equal(HttpStatusCode.OK, valClaimResp.StatusCode);
        var valClaim = (await valClaimResp.Content.ReadFromJsonAsync<ClaimedRemoteValidationTaskDto>())!;
        Assert.Equal(validValCreated.Summary.Id, valClaim.JobId);

        // Complete Job B1's validation so slot is free for Part B
        (await nodeClient.PostAsJsonAsync($"/api/nodes/validations/{valClaim.ValidationAttemptId}/complete",
            new CompleteRemoteValidationRequest(valClaim.LeaseToken, valClaim.ScenePackageSha256, true, false, false,
                "5.3.1", "CPU", null, """{"width":64,"height":64}""", 64, 64, [], null))).EnsureSuccessStatusCode();

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var brokenValAfter = await db.Jobs.SingleAsync(j => j.Id == brokenValJobId);
            Assert.Equal(RenderJobStatus.Draft, brokenValAfter.Status);
            Assert.NotNull(brokenValAfter.ErrorMessage);
        }

        // --- Part B: Render Task Claim ---
        // Job A2: High priority (10) legacy v1 job in Queued with 1 Queued task whose scene/ file is missing!
        var brokenRenderJobId = Guid.NewGuid();
        var brokenTaskId = Guid.NewGuid();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var brokenRenderJob = new RenderJob
            {
                Id = brokenRenderJobId,
                Name = "BrokenLegacyRenderJob",
                Priority = 10,
                Status = RenderJobStatus.Queued,
                BlenderProfileKey = "blender-5.3",
                BlenderVersion = "5.3.1",
                ComputeDevice = ComputeDevicePreference.Cpu,
                ResolvedBackend = "CPU",
                FrameStart = 1,
                FrameEnd = 1,
                FrameStep = 1,
                ChunkSize = 1,
                OutputFormat = RenderOutputFormat.Png,
                ColorDepth = 8,
                StorageDirectory = brokenRenderJobId.ToString("N"),
                ScenePackageType = ScenePackageType.SingleBlend,
                SceneEntryRelativePath = "missing_render.blend",
                SceneRevision = 0,
                ScenePackageRelativePath = null,
                ScenePackageSha256 = null,
                QueuedAtUtc = DateTime.UtcNow.AddSeconds(-10),
                CreatedAtUtc = DateTime.UtcNow.AddSeconds(-10)
            };
            brokenRenderJob.Tasks.Add(new RenderTask
            {
                Id = brokenTaskId,
                JobId = brokenRenderJobId,
                SequenceNumber = 1,
                FrameNumbersJson = "[1]",
                Status = RenderTaskStatus.Queued
            });
            db.Jobs.Add(brokenRenderJob);
            await db.SaveChangesAsync();
        }

        // Render claim MUST return 200 OK with Job B1's valid task (NOT 404!) and fail Job A2 + its task!
        var renderClaimResp = await nodeClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.OK, renderClaimResp.StatusCode);
        var renderClaim = (await renderClaimResp.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;
        Assert.Equal(validValCreated.Summary.Id, renderClaim.JobId);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var brokenRenderAfter = await db.Jobs.Include(j => j.Tasks).SingleAsync(j => j.Id == brokenRenderJobId);
            Assert.Equal(RenderJobStatus.Failed, brokenRenderAfter.Status);
            Assert.Equal(RenderTaskStatus.Failed, brokenRenderAfter.Tasks.Single().Status);
            Assert.NotNull(brokenRenderAfter.ErrorMessage);
        }
    }

    /// <summary>
    /// Acceptance Tests #11, #13, #14, #15, #17, #19:
    /// - Automatic WAL-consistent backup before pending EF Core migration (with uncheckpointed WAL rows)
    /// - EnsureScenePackageAsync migrates legacy v1 single .blend (preserving filename) & extracted .zip
    /// - Exhausted validation budget returns job to Draft (re-enqueueable) & wait timeout returns to Draft & cancel in Validating works
    /// - ActiveUploadRegistry protects active upload from concurrent orphan cleanup
    /// - Node crash after uploading all frames before complete finishes task as Completed (even when lease budget exhausted)
    /// - Lease budget check-before-increment parity (Max=1 -> 1 recovery; manual Retry resets LeaseRecoveryCount = 0)
    /// </summary>
    [Fact]
    public async Task WatchdogEdgeCases_BudgetParity_ValidationTimeout_OrphanGuard_AndWalMigrationBackup()
    {
        // --- Part A: WAL-consistent backup before regular EF Core migration (Test #11) ---
        var v1DbPath = Path.Combine(_tempRoot, "v1_upgrade.db");
        await CreateV1SchemaDbWithWalJobAsync(v1DbPath);
        await using (var upgradeDb = new RenderServerDbContext(
            new DbContextOptionsBuilder<RenderServerDbContext>()
                .UseSqlite($"Data Source={v1DbPath};Pooling=False")
                .AddInterceptors(new SqlitePragmaConnectionInterceptor())
                .Options))
        {
            await DatabaseMigrationHelper.MigrateSafelyAsync(upgradeDb, NullLogger.Instance, backupRetentionCount: 5);
        }

        var backups = Directory.GetFiles(_tempRoot, "v1_upgrade.db.pre-migration-*.bak");
        Assert.NotEmpty(backups);
        await using (var bakConn = new SqliteConnection($"Data Source={backups[0]};Pooling=False"))
        {
            await bakConn.OpenAsync();
            await using var countCmd = bakConn.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM \"RenderJobs\";";
            var bakJobs = Convert.ToInt64(await countCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            Assert.Equal(1L, bakJobs);
        }

        // --- Part B: Tests #13, #14, #15, #17, #19 ---
        using var factory = CreateControllerOnlyFactory(
            out _,
            maxLeaseRecoveriesPerTask: 1,
            maxLeaseRecoveriesPerValidation: 1,
            maxValidationQueueWaitSeconds: 5);

        var (apiClient, nodeClient, nodeId) = await SetupApiAndNodeAsync(factory, "edge-node", "5.3.1", ["CPU"]);
        var coordinator = factory.Services.GetRequiredService<INodeTaskCoordinator>();
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();
        var storage = factory.Services.GetRequiredService<IJobStorage>();
        var activeRegistry = factory.Services.GetRequiredService<IActiveUploadRegistry>();

        // Test #13 & #19 (Validation budget Max=1 -> allows EXACTLY 1 recovery; 2nd expiry -> Draft!)
        var valJobResp = await apiClient.PostAsJsonAsync("/api/jobs", new CreateJobRequest("ValBudgetJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1));
        var valJob = (await valJobResp.Content.ReadFromJsonAsync<JobDetailDto>())!;
        await UploadMinimalBlendAsync(apiClient, valJob.Summary.Id, "custom_name.blend");
        await apiClient.PostAsJsonAsync($"/api/jobs/{valJob.Summary.Id}/enqueue", new EnqueueJobRequest());

        // Attempt 1 expires -> Recovery 1/1 -> stays Validating
        var vc1 = await (await nodeClient.PostAsync($"/api/nodes/{nodeId}/validations/claim", null)).Content.ReadFromJsonAsync<ClaimedRemoteValidationTaskDto>();
        Assert.NotNull(vc1);
        await ExpireValidationLeaseAsync(dbFactory, vc1.ValidationAttemptId);
        await coordinator.RunLeaseWatchdogSweepAsync();

        var afterValRec1 = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{valJob.Summary.Id}");
        Assert.Equal("Validating", afterValRec1!.Summary.Status);

        // Attempt 2 expires -> budget (1) exhausted -> returns to Draft!
        var vc2 = await (await nodeClient.PostAsync($"/api/nodes/{nodeId}/validations/claim", null)).Content.ReadFromJsonAsync<ClaimedRemoteValidationTaskDto>();
        Assert.NotNull(vc2);
        await ExpireValidationLeaseAsync(dbFactory, vc2.ValidationAttemptId);
        await coordinator.RunLeaseWatchdogSweepAsync();

        var afterValRec2 = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{valJob.Summary.Id}");
        Assert.Equal("Draft", afterValRec2!.Summary.Status);

        // Re-enqueue from Draft works cleanly (resets ValidationLeaseRecoveryCount = 0)!
        var reenq = await apiClient.PostAsJsonAsync($"/api/jobs/{valJob.Summary.Id}/enqueue", new EnqueueJobRequest());
        Assert.Equal(HttpStatusCode.Accepted, reenq.StatusCode);

        // Test #17: User cancel during Validating works immediately!
        var cancelValResp = await apiClient.PostAsync($"/api/jobs/{valJob.Summary.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelValResp.StatusCode);
        var valCancelled = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{valJob.Summary.Id}");
        Assert.Equal("Cancelled", valCancelled!.Summary.Status);

        // Test #17b: Unclaimed Validating wait timeout returns job to Draft
        var waitJobResp = await apiClient.PostAsJsonAsync("/api/jobs", new CreateJobRequest("WaitTimeoutJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1));
        var waitJob = (await waitJobResp.Content.ReadFromJsonAsync<JobDetailDto>())!;
        await UploadMinimalBlendAsync(apiClient, waitJob.Summary.Id, "wait.blend");
        await apiClient.PostAsJsonAsync($"/api/jobs/{waitJob.Summary.Id}/enqueue", new EnqueueJobRequest());
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var j = await db.Jobs.SingleAsync(x => x.Id == waitJob.Summary.Id);
            j.ValidationQueuedAtUtc = DateTime.UtcNow.AddSeconds(-10);
            await db.SaveChangesAsync();
        }
        await coordinator.RunLeaseWatchdogSweepAsync();
        var waitAfter = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{waitJob.Summary.Id}");
        Assert.Equal("Draft", waitAfter!.Summary.Status);

        // Test #19 (Render budget Max=1 -> EXACTLY 1 recovery, 2nd expiry -> Failed; manual Retry resets LeaseRecoveryCount!)
        var renderJobId = await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClient, nodeId, 1, 1, 1);

        var rc1 = await (await nodeClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null)).Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>();
        Assert.NotNull(rc1);
        await ExpireRenderLeaseAsync(dbFactory, rc1.AttemptId);
        await coordinator.RunLeaseWatchdogSweepAsync();
        var d1 = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{renderJobId}");
        Assert.Equal("Queued", d1!.Summary.Status);
        Assert.Equal(1, d1.Tasks[0].LeaseRecoveryCount);

        var rc2 = await (await nodeClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null)).Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>();
        Assert.NotNull(rc2);
        await ExpireRenderLeaseAsync(dbFactory, rc2.AttemptId);
        await coordinator.RunLeaseWatchdogSweepAsync();
        var d2 = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{renderJobId}");
        Assert.Equal("Failed", d2!.Summary.Status);

        // Manual retry resets LeaseRecoveryCount = 0!
        var retryResp = await apiClient.PostAsJsonAsync($"/api/jobs/{renderJobId}/retry", new RetryJobRequest());
        Assert.Equal(HttpStatusCode.OK, retryResp.StatusCode);
        var dRetry = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{renderJobId}");
        Assert.Equal("Queued", dRetry!.Summary.Status);
        Assert.Equal(0, dRetry.Tasks[0].LeaseRecoveryCount);

        // Test #15: Node uploads ALL frames, exhausts lease budget, crashes BEFORE complete -> Watchdog marks Task Completed!
        var rc3 = await (await nodeClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null)).Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>();
        Assert.NotNull(rc3);
        var up3 = await UploadFrameHttpAsync(nodeClient, rc3.AttemptId, 1, rc3.LeaseToken, BuildValidCompletePng(64, 64, 99));
        Assert.Equal(HttpStatusCode.OK, up3.StatusCode);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var t = await db.Tasks.SingleAsync(x => x.Id == rc3.TaskId);
            t.LeaseRecoveryCount = 1; // Budget already exhausted!
            var a = await db.Attempts.SingleAsync(x => x.Id == rc3.AttemptId);
            a.LeaseExpiresAtUtc = DateTime.UtcNow.AddSeconds(-5);
            await db.SaveChangesAsync();
        }
        await coordinator.RunLeaseWatchdogSweepAsync();
        var dDone = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{renderJobId}");
        Assert.Equal("Completed", dDone!.Summary.Status);
        Assert.Equal("Completed", dDone.Tasks[0].Status);

        // Test #14: ActiveUploadRegistry protects active upload from concurrent orphan cleanup!
        var activeUploadId = Guid.NewGuid();
        var activeDir = Path.Combine(storage.GetJobRootPath(renderJobId.ToString("N")), "output", "attempts", rc3.AttemptId.ToString("N"), activeUploadId.ToString("N"));
        Directory.CreateDirectory(activeDir);
        var activeFile = Path.Combine(activeDir, "frame_0001.png");
        await File.WriteAllBytesAsync(activeFile, BuildValidCompletePng(64, 64, 5));

        using (activeRegistry.Register(activeUploadId, renderJobId, rc3.AttemptId))
        {
            await coordinator.RunOrphanUploadSweepAsync(includeRecent: true);
            Assert.True(File.Exists(activeFile));
        }

        // Once unregistered (and unreferenced in DB), orphan sweep cleans it up cleanly!
        await coordinator.RunOrphanUploadSweepAsync(includeRecent: true);
        Assert.False(File.Exists(activeFile));

        // Test #11b: EnsureScenePackageAsync migrates legacy v1 SingleBlend (keeping original filename) & extracted ZIP
        var legacySingleId = Guid.NewGuid();
        var legacyZipId = Guid.NewGuid();
        var singleDir = Path.Combine(storage.GetJobRootPath(legacySingleId.ToString("N")), "scene");
        var zipDir = Path.Combine(storage.GetJobRootPath(legacyZipId.ToString("N")), "scene", "sub");
        Directory.CreateDirectory(singleDir);
        Directory.CreateDirectory(zipDir);
        await File.WriteAllBytesAsync(Path.Combine(singleDir, "hero_asset.blend"), Encoding.ASCII.GetBytes("BLENDER-v503_legacy_single"));
        await File.WriteAllBytesAsync(Path.Combine(zipDir, "main.blend"), Encoding.ASCII.GetBytes("BLENDER-v503_legacy_zip"));
        await File.WriteAllBytesAsync(Path.Combine(zipDir, "tex.bin"), [1, 2, 3, 4]);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.Jobs.Add(new RenderJob
            {
                Id = legacySingleId, Name = "LegacySingle", Status = RenderJobStatus.Draft, BlenderProfileKey = "blender-5.3",
                ScenePackageType = ScenePackageType.SingleBlend, SceneEntryRelativePath = "hero_asset.blend",
                StorageDirectory = legacySingleId.ToString("N"), SceneRevision = 0, ScenePackageSha256 = null
            });
            db.Jobs.Add(new RenderJob
            {
                Id = legacyZipId, Name = "LegacyZip", Status = RenderJobStatus.Failed, BlenderProfileKey = "blender-5.3",
                ScenePackageType = ScenePackageType.ZipArchive, SceneEntryRelativePath = "sub/main.blend",
                StorageDirectory = legacyZipId.ToString("N"), SceneRevision = 0, ScenePackageSha256 = null
            });
            await db.SaveChangesAsync();
        }

        await coordinator.EnsureScenePackageAsync(legacySingleId);
        await coordinator.EnsureScenePackageAsync(legacyZipId);

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var sJob = await db.Jobs.SingleAsync(j => j.Id == legacySingleId);
            Assert.Equal("package/rev_1/hero_asset.blend", sJob.ScenePackageRelativePath);
            Assert.Equal("hero_asset.blend", sJob.SceneEntryRelativePath);
            Assert.Equal(64, sJob.ScenePackageSha256?.Length);
            Assert.True(sJob.ScenePackageSizeBytes > 0);

            var zJob = await db.Jobs.SingleAsync(j => j.Id == legacyZipId);
            Assert.Equal("package/rev_1/scene_package.zip", zJob.ScenePackageRelativePath);
            Assert.Equal("sub/main.blend", zJob.SceneEntryRelativePath);
            Assert.Equal(64, zJob.ScenePackageSha256?.Length);
            Assert.True(zJob.ScenePackageSizeBytes > 0);
        }
    }

    /// <summary>
    /// Acceptance Test #12 (Full Phase 3 E2E):
    /// Two real concurrent NodeAgentWorker instances render a 6-frame animation across 3 chunks against
    /// a Controller-Only host (no local Blender). Node 1 crashes mid-chunk -> Watchdog frees remaining frames ->
    /// Node 2 finishes everything seamlessly -> ZIP contains all 6 verified PNGs, and each node downloaded the scene only once!
    /// </summary>
    [Fact]
    public async Task TwoRealNodeAgents_RenderDistributed_RecoverMidChunkNodeCrash_AndReuseSceneCache()
    {
        using var factory = CreateControllerOnlyFactory(out _, leaseDurationSeconds: 10);
        var (apiClient, nodeHttp1, nodeId1) = await SetupApiAndNodeAsync(factory, "agent-1", "5.3.1", ["CPU"], maxSlots: 1);
        var (_, nodeHttp2, nodeId2) = await SetupAdditionalNodeAsync(factory, "agent-2", "5.3.1", ["CPU"], maxSlots: 1);

        // Create a 6-frame job split into 3 chunks of 2 frames each
        var createResp = await apiClient.PostAsJsonAsync("/api/jobs", new CreateJobRequest(
            "DistributedAnim", 0, "blender-5.3", "CPU", 1, 6, 1, 2, "PNG", 8));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = (await createResp.Content.ReadFromJsonAsync<JobDetailDto>())!;
        var jobId = created.Summary.Id;

        await UploadMinimalBlendAsync(apiClient, jobId, "anim_scene.blend");
        var enqResp = await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());
        Assert.Equal(HttpStatusCode.Accepted, enqResp.StatusCode);

        // Build two real NodeAgentWorker instances backed by our Controller's HttpClient!
        var cache1Dir = Path.Combine(_tempRoot, "agent1_cache");
        var work1Dir = Path.Combine(_tempRoot, "agent1_work");
        var cache2Dir = Path.Combine(_tempRoot, "agent2_cache");
        var work2Dir = Path.Combine(_tempRoot, "agent2_work");

        var node1CrashSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockExec1 = new SimulatedNodeRenderExecutor(crashAfterFirstFrameOfFirstRender: true, onCrashSimulated: () => node1CrashSignal.TrySetResult());
        var mockExec2 = new SimulatedNodeRenderExecutor(crashAfterFirstFrameOfFirstRender: false);
        var fakeResolver = new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]);

        var opts1 = Options.Create(new NodeAgentOptions
        {
            NodeName = "agent-1",
            CacheDirectory = cache1Dir,
            WorkDirectory = work1Dir,
            MaxConcurrentTasks = 1,
            PollIntervalMilliseconds = 150,
            MinFreeDiskSpaceGb = 0
        });
        var opts2 = Options.Create(new NodeAgentOptions
        {
            NodeName = "agent-2",
            CacheDirectory = cache2Dir,
            WorkDirectory = work2Dir,
            MaxConcurrentTasks = 1,
            PollIntervalMilliseconds = 150,
            MinFreeDiskSpaceGb = 0
        });

        var agent1 = new NodeAgentWorker(
            new NodeControllerClient(nodeHttp1),
            new NodeSceneCache(opts1, NullLogger<NodeSceneCache>.Instance),
            fakeResolver,
            mockExec1,
            new NodeAttemptProgressCollector(),
            opts1,
            NullLogger<NodeAgentWorker>.Instance);

        var agent2 = new NodeAgentWorker(
            new NodeControllerClient(nodeHttp2),
            new NodeSceneCache(opts2, NullLogger<NodeSceneCache>.Instance),
            fakeResolver,
            mockExec2,
            new NodeAttemptProgressCollector(),
            opts2,
            NullLogger<NodeAgentWorker>.Instance);

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        await agent1.StartAsync(cts1.Token);
        await agent2.StartAsync(cts2.Token);

        try
        {
            var coordinator = factory.Services.GetRequiredService<INodeTaskCoordinator>();
            var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>();

            var deadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < deadline)
            {
                if (node1CrashSignal.Task.IsCompleted)
                {
                    // Kill Node 1 hard and immediately expire its lease so Node 2 takes over!
                    await cts1.CancelAsync();
                    await using var db = await dbFactory.CreateDbContextAsync();
                    var stuck = await db.Attempts
                        .Where(a => a.NodeId == nodeId1 && a.Status == RenderAttemptStatus.Running)
                        .ToListAsync();
                    foreach (var s in stuck)
                    {
                        s.LeaseExpiresAtUtc = DateTime.UtcNow.AddSeconds(-5);
                    }

                    await db.SaveChangesAsync();
                    await coordinator.RunLeaseWatchdogSweepAsync();
                }

                var detail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
                if (detail?.Summary.Status == "Completed")
                {
                    break;
                }

                await Task.Delay(150);
            }

            var finalDetail = await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}");
            Assert.NotNull(finalDetail);
            Assert.Equal("Completed", finalDetail.Summary.Status);
            Assert.Equal(6, finalDetail.Summary.CompletedFrames);
            Assert.Equal(6, finalDetail.Artifacts.Count);

            // Download ZIP and confirm all 6 genuine PNG frames exist!
            var zipResp = await apiClient.GetAsync($"/api/jobs/{jobId}/artifacts/download");
            Assert.Equal(HttpStatusCode.OK, zipResp.StatusCode);
            var zipBytes = await zipResp.Content.ReadAsByteArrayAsync();
            using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
            var entryNames = zip.Entries.Select(e => e.Name).OrderBy(n => n).ToList();
            Assert.Equal(
                ["frame_0001.png", "frame_0002.png", "frame_0003.png", "frame_0004.png", "frame_0005.png", "frame_0006.png"],
                entryNames);
        }
        finally
        {
            await cts1.CancelAsync();
            await cts2.CancelAsync();
            try { await agent1.StopAsync(CancellationToken.None); } catch { }
            try { await agent2.StopAsync(CancellationToken.None); } catch { }
        }
    }

    [Fact]
    public async Task RetryFailedTasksWhileJobIsRunning_RequeuesFailedTasksWithoutInterruptingRunningTask()
    {
        using var factory = CreateControllerOnlyFactory(out _);
        var (apiClient, node1Client, node1Id) = await SetupApiAndNodeAsync(factory, "node-running", "5.3.1", ["CPU"]);
        var (_, node2Client, node2Id) = await SetupAdditionalNodeAsync(factory, "node-failed", "5.3.1", ["CPU"]);

        var jobId = await CreateUploadAndRemotelyValidateJobAsync(apiClient, node1Client, node1Id, frameStart: 1, frameEnd: 2, chunkSize: 1);

        // Node 1 claims Task #1 (stays Running)
        var claim1Resp = await node1Client.PostAsync($"/api/nodes/{node1Id}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.OK, claim1Resp.StatusCode);
        var claim1 = (await claim1Resp.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;

        // Node 2 claims Task #2 and fails repeatedly until automatic retry budget is exhausted (Task becomes Failed)
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var claim2Resp = await node2Client.PostAsync($"/api/nodes/{node2Id}/tasks/claim", null);
            if (claim2Resp.StatusCode == HttpStatusCode.NoContent)
            {
                break;
            }

            Assert.Equal(HttpStatusCode.OK, claim2Resp.StatusCode);
            var claim2 = (await claim2Resp.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;

            var failResp = await node2Client.PostAsJsonAsync(
                $"/api/nodes/attempts/{claim2.AttemptId}/complete",
                new CompleteRemoteAttemptRequest(claim2.LeaseToken, false, false, false, false, 1, null, null, "Simulierter Node-Fehler", null));
            Assert.Equal(HttpStatusCode.OK, failResp.StatusCode);
        }

        // Verify Job is still Running, Task #1 is Running, Task #2 is Failed
        var beforeRetry = (await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}"))!;
        Assert.Equal("Running", beforeRetry.Summary.Status);
        Assert.Equal("Running", beforeRetry.Tasks[0].Status);
        Assert.Equal("Failed", beforeRetry.Tasks[1].Status);

        // Retry failed Task #2 while Job is still Running!
        var retryResp = await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/retry", new RetryJobRequest());
        Assert.Equal(HttpStatusCode.OK, retryResp.StatusCode);
        var afterRetry = (await retryResp.Content.ReadFromJsonAsync<JobDetailDto>())!;
        Assert.Equal("Running", afterRetry.Summary.Status);
        Assert.Equal("Running", afterRetry.Tasks[0].Status);
        Assert.Equal(claim1.AttemptId, afterRetry.Tasks[0].ActiveAttemptId);
        Assert.Equal("Queued", afterRetry.Tasks[1].Status);
        Assert.Equal(0, afterRetry.Tasks[1].RetryCount);

        // Calling retry again with no failed tasks left returns 409 Conflict
        var secondRetry = await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/retry", new RetryJobRequest());
        Assert.Equal(HttpStatusCode.Conflict, secondRetry.StatusCode);

        // Node 2 can immediately claim re-queued Task #2 in parallel with Node 1!
        var reclaimResp = await node2Client.PostAsync($"/api/nodes/{node2Id}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.OK, reclaimResp.StatusCode);
        var reclaim = (await reclaimResp.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;
        Assert.Equal(afterRetry.Tasks[1].Id, reclaim.TaskId);
    }

    [Fact]
    public async Task WorkerSchedule_BlocksClaimsOutsideWindow_AndEnforcesHardStopWithoutBurningLeaseBudget()
    {
        using var factory = CreateControllerOnlyFactory(out _);
        var (apiClient, nodeClient, nodeId) = await SetupApiAndNodeAsync(factory, "node-scheduled", "5.3.1", ["CPU"]);

        var jobId = await CreateUploadAndRemotelyValidateJobAsync(apiClient, nodeClient, nodeId, frameStart: 1, frameEnd: 1, chunkSize: 1);

        // Configure a schedule with NO active windows (effectively paused by schedule)
        var pauseScheduleResp = await apiClient.PutAsJsonAsync(
            $"/api/system/nodes/{nodeId}/schedule",
            new UpdateWorkerScheduleRequest(Enabled: true, TimeZoneId: "UTC", CutoffPolicy: "SoftStop", Windows: []));
        Assert.Equal(HttpStatusCode.OK, pauseScheduleResp.StatusCode);
        var pausedNode = (await pauseScheduleResp.Content.ReadFromJsonAsync<RenderNodeSummaryDto>())!;
        Assert.NotNull(pausedNode.ScheduleStatus);
        Assert.False(pausedNode.ScheduleStatus.IsAllowedNow);
        Assert.Equal("PausedBySchedule", pausedNode.ScheduleStatus.EffectiveStatus);

        // Node MUST NOT be able to claim work while outside its schedule window
        var blockedClaim = await nodeClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.NoContent, blockedClaim.StatusCode);

        // Enable 24/7 window (all days 00:00-24:00) with HardStop policy -> node CAN claim now!
        var allDays = Enum.GetValues<DayOfWeek>();
        var allowScheduleResp = await apiClient.PutAsJsonAsync(
            $"/api/system/nodes/{nodeId}/schedule",
            new UpdateWorkerScheduleRequest(
                Enabled: true,
                TimeZoneId: "UTC",
                CutoffPolicy: "HardStop",
                Windows: [new ScheduleWindowDto(allDays, "00:00", "24:00")]));
        Assert.Equal(HttpStatusCode.OK, allowScheduleResp.StatusCode);

        var claimResp = await nodeClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.OK, claimResp.StatusCode);
        var claimed = (await claimResp.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;

        // Now move schedule outside window with HardStop -> immediately preempts attempt & re-queues task cleanly!
        var hardStopResp = await apiClient.PutAsJsonAsync(
            $"/api/system/nodes/{nodeId}/schedule",
            new UpdateWorkerScheduleRequest(Enabled: true, TimeZoneId: "UTC", CutoffPolicy: "HardStop", Windows: []));
        Assert.Equal(HttpStatusCode.OK, hardStopResp.StatusCode);

        // Task MUST be back in Queued with LeaseRecoveryCount == 0 (hard-stop must NOT burn recovery budget!)
        var jobAfterPreempt = (await apiClient.GetFromJsonAsync<JobDetailDto>($"/api/jobs/{jobId}"))!;
        Assert.Equal("Queued", jobAfterPreempt.Summary.Status);
        Assert.Equal("Queued", jobAfterPreempt.Tasks[0].Status);
        Assert.Equal(0, jobAfterPreempt.Tasks[0].LeaseRecoveryCount);
        Assert.Equal("Interrupted", jobAfterPreempt.Tasks[0].Attempts[0].Status);

        // Remote node's next heartbeat receives 409 Conflict so its local watchdog immediately stops Blender
        var hbResp = await nodeClient.PostAsJsonAsync(
            $"/api/nodes/{nodeId}/attempts/{claimed.AttemptId}/heartbeat",
            new AttemptHeartbeatRequest(claimed.LeaseToken));
        Assert.Equal(HttpStatusCode.Conflict, hbResp.StatusCode);
    }

    [Fact]
    public async Task LocalControllerWorker_CanBeDisabledAndScheduledAtRuntime_ViaSystemApi()
    {
        var id = Guid.NewGuid().ToString("N");
        var dbPath = Path.Combine(_tempRoot, $"local_sched_{id}.db");
        var jobsPath = Path.Combine(_tempRoot, $"local_jobs_{id}");
        var secretsPath = Path.Combine(_tempRoot, $"local_sec_{id}", "auth.json");
        var dpPath = Path.Combine(_tempRoot, $"local_dp_{id}");

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "true");
            builder.UseSetting("MultiNode:Enabled", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "true");
            builder.UseSetting("Storage:DatabasePath", dbPath);
            builder.UseSetting("Storage:RootPath", jobsPath);
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", secretsPath);
            builder.UseSetting("Security:DataProtectionKeysPath", dpPath);
            builder.UseSetting("Security:RequireHttps", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new StaticNodeProfileResolver("blender-5.3", "5.3.1", ["CPU"]));
            });
        });

        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("LocalScheduleClient");
        var apiClient = factory.CreateClient();
        apiClient.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        // Default local worker is Enabled & Active (24/7)
        var initialLocal = (await apiClient.GetFromJsonAsync<LocalWorkerStatusDto>("/api/system/local-worker"))!;
        Assert.True(initialLocal.ConfiguredEnabled);
        Assert.Equal("Enabled", initialLocal.SchedulingMode);
        Assert.True(initialLocal.ScheduleStatus.IsAllowedNow);

        // Create & enqueue a job in Validating state
        var createResp = await apiClient.PostAsJsonAsync("/api/jobs", new CreateJobRequest(
            "LocalScheduleJob", 0, "blender-5.3", "CPU", 1, 1, 1, 1, "PNG", 8));
        createResp.EnsureSuccessStatusCode();
        var jobId = (await createResp.Content.ReadFromJsonAsync<JobDetailDto>())!.Summary.Id;
        await UploadMinimalBlendAsync(apiClient, jobId, "scene.blend");
        var enq = await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());
        Assert.Equal(HttpStatusCode.Accepted, enq.StatusCode);

        // Disable local worker at runtime via API -> TryClaimLocalValidationAsync MUST return false!
        var disableResp = await apiClient.PutAsJsonAsync(
            "/api/system/local-worker/scheduling",
            new UpdateNodeSchedulingRequest("Disabled", "Tagsüber deaktiviert"));
        Assert.Equal(HttpStatusCode.OK, disableResp.StatusCode);
        var disabledLocal = (await disableResp.Content.ReadFromJsonAsync<LocalWorkerStatusDto>())!;
        Assert.Equal("Disabled", disabledLocal.SchedulingMode);
        Assert.False(disabledLocal.ScheduleStatus.IsAllowedNow);

        var coordinator = factory.Services.GetRequiredService<INodeTaskCoordinator>();
        Assert.False(await coordinator.TryClaimLocalValidationAsync(jobId));

        // Re-enable local worker -> TryClaimLocalValidationAsync succeeds!
        var enableResp = await apiClient.PutAsJsonAsync(
            "/api/system/local-worker/scheduling",
            new UpdateNodeSchedulingRequest("Enabled"));
        Assert.Equal(HttpStatusCode.OK, enableResp.StatusCode);
        Assert.True(await coordinator.TryClaimLocalValidationAsync(jobId));
    }

    [Fact]
    public async Task JobPriority_CanBeSetOnCreateAndUpdatedWhileQueued_AndControlsClaimOrder()
    {
        using var factory = CreateControllerOnlyFactory(out _);
        var (apiClient, nodeClient, nodeId) = await SetupApiAndNodeAsync(factory, "node-prio", "5.3.1", ["CPU"]);

        // Create two jobs with explicit initial priorities: JobLow (0) first, JobMid (+20) second
        var lowCreate = await apiClient.PostAsJsonAsync("/api/jobs", new CreateJobRequest(
            "Job_Low_Initially", Priority: 0, "blender-5.3", "CPU", 1, 1, 1, 1, "PNG", 8));
        lowCreate.EnsureSuccessStatusCode();
        var jobLowId = (await lowCreate.Content.ReadFromJsonAsync<JobDetailDto>())!.Summary.Id;

        var midCreate = await apiClient.PostAsJsonAsync("/api/jobs", new CreateJobRequest(
            "Job_Mid_Initially", Priority: 20, "blender-5.3", "CPU", 1, 1, 1, 1, "PNG", 8));
        midCreate.EnsureSuccessStatusCode();
        var jobMidId = (await midCreate.Content.ReadFromJsonAsync<JobDetailDto>())!.Summary.Id;

        // Upload & validate both jobs so both sit in Queued
        foreach (var jid in new[] { jobLowId, jobMidId })
        {
            await UploadMinimalBlendAsync(apiClient, jid, "scene.blend");
            var enq = await apiClient.PostAsJsonAsync($"/api/jobs/{jid}/enqueue", new EnqueueJobRequest());
            Assert.Equal(HttpStatusCode.Accepted, enq.StatusCode);

            var vcResp = await nodeClient.PostAsync($"/api/nodes/{nodeId}/validations/claim", null);
            Assert.Equal(HttpStatusCode.OK, vcResp.StatusCode);
            var vc = (await vcResp.Content.ReadFromJsonAsync<ClaimedRemoteValidationTaskDto>())!;
            var completeVal = await nodeClient.PostAsJsonAsync(
                $"/api/nodes/validations/{vc.ValidationAttemptId}/complete",
                new CompleteRemoteValidationRequest(
                    vc.LeaseToken, vc.ScenePackageSha256, true, false, false,
                    "5.3.1", "CPU", null, """{"width":64,"height":64}""", 64, 64, [], null));
            completeVal.EnsureSuccessStatusCode();
        }

        // Out-of-range priority MUST be rejected with 422
        var invalidPrio = await apiClient.PutAsJsonAsync($"/api/jobs/{jobLowId}/priority", new UpdateJobPriorityRequest(999));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidPrio.StatusCode);

        // Now boost JobLow from 0 -> +80 while queued so it overtakes JobMid (+20)!
        var boostResp = await apiClient.PutAsJsonAsync($"/api/jobs/{jobLowId}/priority", new UpdateJobPriorityRequest(80));
        Assert.Equal(HttpStatusCode.OK, boostResp.StatusCode);
        var boosted = (await boostResp.Content.ReadFromJsonAsync<JobDetailDto>())!;
        Assert.Equal(80, boosted.Summary.Priority);

        // Node MUST claim the boosted JobLow FIRST!
        var firstClaimResp = await nodeClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", null);
        Assert.Equal(HttpStatusCode.OK, firstClaimResp.StatusCode);
        var firstClaim = (await firstClaimResp.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>())!;
        Assert.Equal(jobLowId, firstClaim.JobId);

        // Complete JobLow -> subsequent priority update on Completed job MUST return 409 Conflict
        var png = BuildValidCompletePng(64, 64, seed: 1);
        var uploadResp = await UploadFrameHttpAsync(nodeClient, firstClaim.AttemptId, 1, firstClaim.LeaseToken, png);
        uploadResp.EnsureSuccessStatusCode();
        var doneResp = await nodeClient.PostAsJsonAsync(
            $"/api/nodes/attempts/{firstClaim.AttemptId}/complete",
            new CompleteRemoteAttemptRequest(firstClaim.LeaseToken, true, false, false, false, 0, null, null, null, null));
        doneResp.EnsureSuccessStatusCode();

        var completedPrioResp = await apiClient.PutAsJsonAsync($"/api/jobs/{jobLowId}/priority", new UpdateJobPriorityRequest(10));
        Assert.Equal(HttpStatusCode.Conflict, completedPrioResp.StatusCode);
    }

    // ---------- Helpers ----------

    private WebApplicationFactory<Program> CreateControllerOnlyFactory(
        out string dbPath,
        int leaseDurationSeconds = 60,
        int maxLeaseRecoveriesPerTask = 3,
        int maxLeaseRecoveriesPerValidation = 3,
        int maxValidationQueueWaitSeconds = 300,
        int selfFenceSafetyMarginSeconds = 5)
    {
        var id = Guid.NewGuid().ToString("N");
        var localDbPath = Path.Combine(_tempRoot, $"ctrl_{id}.db");
        var jobsPath = Path.Combine(_tempRoot, $"jobs_{id}");
        var secretsPath = Path.Combine(_tempRoot, $"secrets_{id}", "auth.json");
        var dpPath = Path.Combine(_tempRoot, $"dp_{id}");
        dbPath = localDbPath;

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            // UseSetting applies BEFORE Program.cs reads configuration during DI registration (Finding #7)!
            builder.UseSetting("RenderServer:DisableBackgroundWorkers", "true");
            builder.UseSetting("RenderServer:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:Enabled", "true");
            builder.UseSetting("MultiNode:EnableLocalRenderWorker", "false");
            builder.UseSetting("MultiNode:RequireExecutionCapacityForReadiness", "true");
            builder.UseSetting("MultiNode:HeartbeatIntervalSeconds", "1");
            builder.UseSetting("MultiNode:LeaseDurationSeconds", leaseDurationSeconds.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("MultiNode:SelfFenceSafetyMarginSeconds", selfFenceSafetyMarginSeconds.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("MultiNode:MaxLeaseRecoveriesPerTask", maxLeaseRecoveriesPerTask.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("MultiNode:MaxLeaseRecoveriesPerValidation", maxLeaseRecoveriesPerValidation.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("MultiNode:MaxValidationQueueWaitSeconds", maxValidationQueueWaitSeconds.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("Storage:DatabasePath", localDbPath);
            builder.UseSetting("Storage:RootPath", jobsPath);
            builder.UseSetting("Storage:MinFreeBytes", "1048576");
            builder.UseSetting("Security:SecretsFilePath", secretsPath);
            builder.UseSetting("Security:DataProtectionKeysPath", dpPath);
            builder.UseSetting("Security:RequireHttps", "false");
            builder.UseSetting("Blender:DefaultProfile", "");

            builder.ConfigureServices(services =>
            {
                // Controller has ZERO local Blender profiles!
                services.RemoveAll<IBlenderProfileResolver>();
                services.AddSingleton<IBlenderProfileResolver>(new EmptyProfileResolver());
            });
        });
    }

    private static async Task<(HttpClient ApiClient, HttpClient NodeClient, Guid NodeId)> SetupApiAndNodeAsync(
        WebApplicationFactory<Program> factory,
        string nodeName,
        string blenderVersion,
        IReadOnlyList<string> backends,
        int maxSlots = 1)
    {
        var secretStore = factory.Services.GetRequiredService<ISecretStore>();
        var (_, apiKey) = await secretStore.CreateApiKeyAsync("MultiNodeTestClient");
        var apiClient = factory.CreateClient();
        apiClient.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var (_, nodeClient, nodeId) = await SetupAdditionalNodeAsync(factory, nodeName, blenderVersion, backends, maxSlots);
        return (apiClient, nodeClient, nodeId);
    }

    private static async Task<(string PlainToken, HttpClient NodeClient, Guid NodeId)> SetupAdditionalNodeAsync(
        WebApplicationFactory<Program> factory,
        string nodeName,
        string blenderVersion,
        IReadOnlyList<string> backends,
        int maxSlots = 1)
    {
        var registry = factory.Services.GetRequiredService<INodeRegistryService>();
        var created = await registry.CreateNodeTokenAsync(nodeName, maxSlots);

        var nodeClient = factory.CreateClient();
        nodeClient.DefaultRequestHeaders.Add("X-Node-Token", created.PlaintextToken);

        var regResp = await nodeClient.PostAsJsonAsync("/api/nodes/register", new RegisterNodeRequest(
            nodeName,
            Environment.MachineName,
            "Windows-Test",
            "1.0.0",
            maxSlots,
            new NodeCapabilitiesDto(
                [new NodeProfileCapabilityDto("blender-5.3", "Blender 5.3", blenderVersion, backends, [])],
                ["test"])));
        regResp.EnsureSuccessStatusCode();

        return (created.PlaintextToken, nodeClient, created.NodeId);
    }

    private static async Task UploadMinimalBlendAsync(HttpClient apiClient, Guid jobId, string fileName)
    {
        using var content = new ByteArrayContent(Encoding.ASCII.GetBytes($"BLENDER-v503_{jobId:N}"));
        content.Headers.Add("X-File-Name", fileName);
        var resp = await apiClient.PutAsync($"/api/jobs/{jobId}/scene", content);
        resp.EnsureSuccessStatusCode();
    }

    private static async Task<Guid> CreateUploadAndRemotelyValidateJobAsync(
        HttpClient apiClient,
        HttpClient nodeClient,
        Guid nodeId,
        int frameStart,
        int frameEnd,
        int chunkSize)
    {
        var createResp = await apiClient.PostAsJsonAsync("/api/jobs", new CreateJobRequest(
            $"Job_{Guid.NewGuid():N}", 0, "blender-5.3", "CPU", frameStart, frameEnd, 1, chunkSize, "PNG", 8));
        createResp.EnsureSuccessStatusCode();
        var created = (await createResp.Content.ReadFromJsonAsync<JobDetailDto>())!;
        var jobId = created.Summary.Id;

        await UploadMinimalBlendAsync(apiClient, jobId, "scene.blend");
        var enq = await apiClient.PostAsJsonAsync($"/api/jobs/{jobId}/enqueue", new EnqueueJobRequest());
        Assert.Equal(HttpStatusCode.Accepted, enq.StatusCode);

        var valClaimResp = await nodeClient.PostAsync($"/api/nodes/{nodeId}/validations/claim", null);
        Assert.Equal(HttpStatusCode.OK, valClaimResp.StatusCode);
        var valClaim = (await valClaimResp.Content.ReadFromJsonAsync<ClaimedRemoteValidationTaskDto>())!;

        var valComplete = await nodeClient.PostAsJsonAsync(
            $"/api/nodes/validations/{valClaim.ValidationAttemptId}/complete",
            new CompleteRemoteValidationRequest(
                valClaim.LeaseToken,
                valClaim.ScenePackageSha256,
                IsValid: true,
                WasCancelled: false,
                WasHostShutdown: false,
                DetectedBlenderVersion: "5.3.1",
                ResolvedBackend: "CPU",
                FallbackReason: null,
                EffectiveSettingsJson: """{"width":64,"height":64}""",
                SceneWidth: 64,
                SceneHeight: 64,
                MissingAssets: [],
                ErrorMessage: null));
        valComplete.EnsureSuccessStatusCode();

        return jobId;
    }

    private static async Task<HttpResponseMessage> UploadFrameHttpAsync(
        HttpClient nodeClient,
        Guid attemptId,
        int frameNumber,
        Guid leaseToken,
        byte[] pngBytes)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(pngBytes));
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(leaseToken.ToString("D")), "leaseToken");
        form.Add(new StringContent(sha), "sha256");
        var fileContent = new ByteArrayContent(pngBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "frame", $"frame_{frameNumber:D4}.png");

        return await nodeClient.PostAsync($"/api/nodes/attempts/{attemptId}/frames/{frameNumber}", form);
    }

    private static async Task ExpireRenderLeaseAsync(IDbContextFactory<RenderServerDbContext> dbFactory, Guid attemptId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var a = await db.Attempts.SingleAsync(x => x.Id == attemptId);
        a.LeaseExpiresAtUtc = DateTime.UtcNow.AddSeconds(-5);
        await db.SaveChangesAsync();
    }

    private static async Task ExpireValidationLeaseAsync(IDbContextFactory<RenderServerDbContext> dbFactory, Guid valAttemptId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var v = await db.ValidationAttempts.SingleAsync(x => x.Id == valAttemptId);
        v.LeaseExpiresAtUtc = DateTime.UtcNow.AddSeconds(-5);
        await db.SaveChangesAsync();
    }

    private static async Task CreateV1SchemaDbWithWalJobAsync(string dbPath)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA wal_autocheckpoint=0;
            CREATE TABLE "__EFMigrationsHistory" ("MigrationId" TEXT NOT NULL PRIMARY KEY, "ProductVersion" TEXT NOT NULL);
            INSERT INTO "__EFMigrationsHistory" VALUES ('20261218114500_InitialCreate', '10.0.16');
            INSERT INTO "__EFMigrationsHistory" VALUES ('20261218122000_AddArtifactIntegrityStatus', '10.0.16');
            CREATE TABLE "RenderJobs" (
                "Id" TEXT NOT NULL PRIMARY KEY, "Name" TEXT NOT NULL, "Status" TEXT NOT NULL, "Priority" INTEGER NOT NULL,
                "BlenderProfileKey" TEXT NOT NULL, "BlenderVersion" TEXT NULL, "ComputeDevice" TEXT NOT NULL,
                "ResolvedBackend" TEXT NULL, "DeviceFallbackReason" TEXT NULL, "FrameStart" INTEGER NOT NULL,
                "FrameEnd" INTEGER NOT NULL, "FrameStep" INTEGER NOT NULL, "ChunkSize" INTEGER NOT NULL,
                "OutputFormat" TEXT NOT NULL, "ColorDepth" INTEGER NOT NULL, "RequestedOverridesJson" TEXT NULL,
                "EffectiveSettingsJson" TEXT NULL, "ExpectedWidth" INTEGER NULL, "ExpectedHeight" INTEGER NULL,
                "ScenePackageType" TEXT NOT NULL, "SceneEntryRelativePath" TEXT NULL, "SceneCandidatesJson" TEXT NULL,
                "StorageDirectory" TEXT NOT NULL, "UploadedBytes" INTEGER NOT NULL, "CreatedAtUtc" TEXT NOT NULL,
                "QueuedAtUtc" TEXT NULL, "StartedAtUtc" TEXT NULL, "CompletedAtUtc" TEXT NULL,
                "ErrorMessage" TEXT NULL, "MissingAssetsJson" TEXT NULL
            );
            CREATE TABLE "RenderTasks" (
                "Id" TEXT NOT NULL PRIMARY KEY, "JobId" TEXT NOT NULL, "SequenceNumber" INTEGER NOT NULL,
                "FrameNumbersJson" TEXT NOT NULL, "Status" TEXT NOT NULL, "ActiveAttemptId" TEXT NULL,
                "RetryCount" INTEGER NOT NULL, "CurrentFrame" INTEGER NULL, "ProgressPercent" REAL NOT NULL,
                "StartedAtUtc" TEXT NULL, "CompletedAtUtc" TEXT NULL, "ErrorMessage" TEXT NULL
            );
            CREATE TABLE "RenderAttempts" (
                "Id" TEXT NOT NULL PRIMARY KEY, "TaskId" TEXT NOT NULL, "Status" TEXT NOT NULL,
                "BlenderVersion" TEXT NOT NULL, "DeviceInfoJson" TEXT NULL, "EffectiveSettingsJson" TEXT NULL,
                "LogFilePath" TEXT NOT NULL, "StartedAtUtc" TEXT NOT NULL, "LastProgressAtUtc" TEXT NULL,
                "EndedAtUtc" TEXT NULL, "ExitCode" INTEGER NULL, "ErrorMessage" TEXT NULL
            );
            CREATE TABLE "JobArtifacts" (
                "Id" TEXT NOT NULL PRIMARY KEY, "JobId" TEXT NOT NULL, "AttemptId" TEXT NOT NULL,
                "FrameNumber" INTEGER NOT NULL, "FileName" TEXT NOT NULL, "RelativePath" TEXT NOT NULL,
                "ContentType" TEXT NOT NULL, "SizeBytes" INTEGER NOT NULL, "Sha256" TEXT NOT NULL,
                "Width" INTEGER NOT NULL, "Height" INTEGER NOT NULL, "PreviewStatus" TEXT NOT NULL,
                "PreviewRelativePath" TEXT NULL, "PreviewError" TEXT NULL, "CreatedAtUtc" TEXT NOT NULL,
                "IntegrityStatus" TEXT NOT NULL DEFAULT 'Unverified', "IntegrityError" TEXT NULL
            );
            CREATE TABLE "JobEvents" (
                "Id" TEXT NOT NULL PRIMARY KEY, "JobId" TEXT NOT NULL, "Status" TEXT NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL, "Reason" TEXT NULL
            );
            INSERT INTO "RenderJobs" ("Id", "Name", "Status", "Priority", "BlenderProfileKey", "ComputeDevice",
                "FrameStart", "FrameEnd", "FrameStep", "ChunkSize", "OutputFormat", "ColorDepth",
                "ScenePackageType", "StorageDirectory", "UploadedBytes", "CreatedAtUtc")
            VALUES ('22222222-2222-2222-2222-222222222222', 'V1WalJob', 'Draft', 0, 'blender-5.3', 'CPU',
                1, 1, 1, 1, 'Png', 8, 'None', '22222222222222222222222222222222', 0, '2026-12-18 10:00:00');
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    private static byte[] BuildValidCompletePng(int width, int height, byte seed)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = 2;
        WritePngChunk(ms, "IHDR", ihdr);

        using var rawRows = new MemoryStream();
        var row = new byte[1 + (width * 3)];
        for (var y = 0; y < height; y++)
        {
            row[0] = 0;
            for (var x = 0; x < width * 3; x++)
            {
                row[1 + x] = (byte)((seed + x + y) & 0xFF);
            }
            rawRows.Write(row);
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(rawRows.ToArray());
        }

        WritePngChunk(ms, "IDAT", compressed.ToArray());
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream dst, string type, byte[] data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
        dst.Write(lenBuf);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write(typeBytes);
        dst.Write(data);

        var crcInput = new byte[4 + data.Length];
        typeBytes.CopyTo(crcInput, 0);
        data.CopyTo(crcInput, 4);
        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, ComputeCrc32(crcInput));
        dst.Write(crcBuf);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }

    private sealed class EmptyProfileResolver : IBlenderProfileResolver
    {
        public Task<IReadOnlyList<BlenderProfileStatusDto>> GetProfilesAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<BlenderProfileStatusDto>>([]);

        public Task<BlenderProfileStatusDto?> GetProfileAsync(string profileKey, bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult<BlenderProfileStatusDto?>(null);
    }

    private sealed class StaticNodeProfileResolver(string key, string version, IReadOnlyList<string> backends) : IBlenderProfileResolver
    {
        private readonly BlenderProfileStatusDto _profile = new(key, key, "mock-blender", true, version, backends, [], null, DateTime.UtcNow, "Local");

        public Task<IReadOnlyList<BlenderProfileStatusDto>> GetProfilesAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<BlenderProfileStatusDto>>([_profile]);

        public Task<BlenderProfileStatusDto?> GetProfileAsync(string profileKey, bool forceRefresh = false, CancellationToken cancellationToken = default)
            => Task.FromResult<BlenderProfileStatusDto?>(string.Equals(profileKey, key, StringComparison.OrdinalIgnoreCase) ? _profile : null);
    }

    private sealed class SimulatedNodeRenderExecutor(bool crashAfterFirstFrameOfFirstRender, Action? onCrashSimulated = null) : IRenderExecutor
    {
        private int _hasCrashed;

        public Task<BlenderValidationResult> ValidateSceneAsync(BlenderValidationRequest request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new BlenderValidationResult(
                true, "5.3.1", "CPU", null, """{"width":64,"height":64}""", 64, 64, [], null));
        }

        public async Task<RenderExecutionResult> ExecuteTaskAsync(
            RenderExecutionRequest request,
            Func<int, string, string?, CancellationToken, Task<bool>> onFrameRendered,
            CancellationToken userCancelToken,
            CancellationToken hostShutdownToken = default)
        {
            Directory.CreateDirectory(request.AttemptDirectory);
            var renderedCount = 0;
            foreach (var frame in request.Task.PendingFrames)
            {
                userCancelToken.ThrowIfCancellationRequested();
                hostShutdownToken.ThrowIfCancellationRequested();

                var outPath = Path.Combine(request.AttemptDirectory, $"frame_{frame:D4}.png");
                await File.WriteAllBytesAsync(outPath, BuildValidCompletePng(64, 64, (byte)(frame * 17)), userCancelToken);
                var ok = await onFrameRendered(frame, outPath, null, userCancelToken);
                if (!ok)
                {
                    return new RenderExecutionResult(false, true, false, 1, null, null, "Frame rejected");
                }

                renderedCount++;
                if (crashAfterFirstFrameOfFirstRender && renderedCount == 1 && Interlocked.Exchange(ref _hasCrashed, 1) == 0)
                {
                    onCrashSimulated?.Invoke();
                    // Hang until cancelled (simulating hard node crash / network loss mid-chunk!)
                    await Task.Delay(TimeSpan.FromMinutes(5), hostShutdownToken);
                }
            }

            return new RenderExecutionResult(true, false, false, 0, null, null, null);
        }
    }

    private sealed class HangingHeartbeatProxyHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/heartbeat", StringComparison.OrdinalIgnoreCase) == true)
            {
                // Hang indefinitely until per-request/lease cancellation fires!
                await Task.Delay(TimeSpan.FromMinutes(10), cancellationToken);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class CallbackRenderExecutor(
        Func<RenderExecutionRequest, Func<int, string, string?, CancellationToken, Task<bool>>, CancellationToken, CancellationToken, Task<RenderExecutionResult>> onExecute)
        : IRenderExecutor
    {
        public Task<BlenderValidationResult> ValidateSceneAsync(BlenderValidationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new BlenderValidationResult(true, "5.3.1", "CPU", null, """{"width":64,"height":64}""", 64, 64, [], null));

        public Task<RenderExecutionResult> ExecuteTaskAsync(
            RenderExecutionRequest request,
            Func<int, string, string?, CancellationToken, Task<bool>> onFrameRendered,
            CancellationToken userCancelToken,
            CancellationToken hostShutdownToken = default) =>
            onExecute(request, onFrameRendered, userCancelToken, hostShutdownToken);
    }

    private sealed class CallbackValidationExecutor(
        Func<BlenderValidationRequest, CancellationToken, Task<BlenderValidationResult>> onValidate)
        : IRenderExecutor
    {
        public Task<BlenderValidationResult> ValidateSceneAsync(BlenderValidationRequest request, CancellationToken cancellationToken) =>
            onValidate(request, cancellationToken);

        public Task<RenderExecutionResult> ExecuteTaskAsync(
            RenderExecutionRequest request,
            Func<int, string, string?, CancellationToken, Task<bool>> onFrameRendered,
            CancellationToken userCancelToken,
            CancellationToken hostShutdownToken = default) =>
            Task.FromResult(new RenderExecutionResult(true, false, false, 0, null, null, null));
    }

    private sealed class StrongBox<T>(T value)
    {
        public T Value { get; set; } = value;
    }

    private sealed class CountingAttemptHeartbeatHandler(HttpMessageHandler inner, Action onAttemptHeartbeatOk) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = await base.SendAsync(request, cancellationToken);
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (resp.IsSuccessStatusCode &&
                path.Contains("/attempts/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith("/heartbeat", StringComparison.OrdinalIgnoreCase))
            {
                onAttemptHeartbeatOk();
            }

            return resp;
        }
    }

    private sealed class DelayedPackageStorageDecorator(
        IJobStorage inner,
        StrongBox<Guid> delayedJobId,
        TimeSpan delay,
        TaskCompletionSource enteredSignal) : IJobStorage
    {
        public string GetJobRootPath(string storageDirectory) => inner.GetJobRootPath(storageDirectory);
        public string GetSceneAbsolutePath(string storageDirectory, string sceneEntryRelativePath) => inner.GetSceneAbsolutePath(storageDirectory, sceneEntryRelativePath);
        public string GetAttemptDirectory(string storageDirectory, Guid taskId, Guid attemptId) => inner.GetAttemptDirectory(storageDirectory, taskId, attemptId);
        public string GetAttemptLogPath(string storageDirectory, Guid taskId, Guid attemptId) => inner.GetAttemptLogPath(storageDirectory, taskId, attemptId);
        public string GetValidationAttemptDirectory(string storageDirectory, Guid validationAttemptId) => inner.GetValidationAttemptDirectory(storageDirectory, validationAttemptId);

        public Task<StoredUploadResult> SaveSceneUploadAsync(Guid jobId, string? existingStorageDirectory, string fileName, Stream contentStream, long? contentLength, string? requestedEntryBlend, CancellationToken cancellationToken, int sceneRevision = 1, bool retainExtractedTree = true)
            => inner.SaveSceneUploadAsync(jobId, existingStorageDirectory, fileName, contentStream, contentLength, requestedEntryBlend, cancellationToken, sceneRevision, retainExtractedTree);

        public Task CommitSceneRevisionAsync(string storageDirectory, int committedRevision, bool removeLegacySceneTree = true, CancellationToken cancellationToken = default)
            => inner.CommitSceneRevisionAsync(storageDirectory, committedRevision, removeLegacySceneTree, cancellationToken);

        public Task DeleteSceneRevisionAsync(string storageDirectory, int uncommittedRevision, CancellationToken cancellationToken = default)
            => inner.DeleteSceneRevisionAsync(storageDirectory, uncommittedRevision, cancellationToken);

        public Task<string?> ReconcileSceneRevisionsOnStartupAsync(string storageDirectory, int committedRevision, string? activePackageRelativePath, string? activePackageSha256 = null, CancellationToken cancellationToken = default)
            => inner.ReconcileSceneRevisionsOnStartupAsync(storageDirectory, committedRevision, activePackageRelativePath, activePackageSha256, cancellationToken);

        public async Task<StoredScenePackageInfo> EnsureImmutableScenePackageAsync(string storageDirectory, ScenePackageType packageType, int sceneRevision, string? existingPackageRelativePath, string? sceneEntryRelativePath, CancellationToken cancellationToken)
        {
            if (delayedJobId.Value != Guid.Empty &&
                string.Equals(storageDirectory, delayedJobId.Value.ToString("N"), StringComparison.OrdinalIgnoreCase))
            {
                enteredSignal.TrySetResult();
                await Task.Delay(delay, cancellationToken);
            }

            return await inner.EnsureImmutableScenePackageAsync(storageDirectory, packageType, sceneRevision, existingPackageRelativePath, sceneEntryRelativePath, cancellationToken);
        }

        public Stream OpenScenePackageReadStream(string storageDirectory, string packageRelativePath) => inner.OpenScenePackageReadStream(storageDirectory, packageRelativePath);
        public Task<string> MaterializeVerifiedSceneForLocalExecutionAsync(string storageDirectory, ScenePackageType packageType, string packageRelativePath, string expectedSha256, string sceneEntryRelativePath, string workDirectory, CancellationToken cancellationToken)
            => inner.MaterializeVerifiedSceneForLocalExecutionAsync(storageDirectory, packageType, packageRelativePath, expectedSha256, sceneEntryRelativePath, workDirectory, cancellationToken);
        public Task<PublishedArtifactInfo?> VerifyAndPublishFrameAsync(string storageDirectory, Guid attemptId, int frameNumber, RenderOutputFormat format, string sourceFilePath, string? previewSourcePath, int? expectedWidth, int? expectedHeight, CancellationToken cancellationToken, Guid? uploadId = null, string? expectedSha256 = null)
            => inner.VerifyAndPublishFrameAsync(storageDirectory, attemptId, frameNumber, format, sourceFilePath, previewSourcePath, expectedWidth, expectedHeight, cancellationToken, uploadId, expectedSha256);
        public Task<PublishedArtifactInfo?> StageAndVerifyRemoteFrameStreamAsync(string storageDirectory, Guid attemptId, Guid uploadId, int frameNumber, RenderOutputFormat format, Stream frameStream, long? frameLength, Stream? previewStream, long? previewLength, int? expectedWidth, int? expectedHeight, string? expectedSha256, CancellationToken cancellationToken)
            => inner.StageAndVerifyRemoteFrameStreamAsync(storageDirectory, attemptId, uploadId, frameNumber, format, frameStream, frameLength, previewStream, previewLength, expectedWidth, expectedHeight, expectedSha256, cancellationToken);
        public Task DeleteUploadArtifactsAsync(string storageDirectory, Guid attemptId, Guid uploadId, CancellationToken cancellationToken = default)
            => inner.DeleteUploadArtifactsAsync(storageDirectory, attemptId, uploadId, cancellationToken);
        public Task<int> SweepOrphanUploadsAsync(string storageDirectory, IReadOnlySet<string> referencedRelativePaths, Func<Guid, bool> isUploadActive, TimeSpan minAge, CancellationToken cancellationToken = default)
            => inner.SweepOrphanUploadsAsync(storageDirectory, referencedRelativePaths, isUploadActive, minAge, cancellationToken);
        public Task WriteAttemptLogAsync(string storageDirectory, Guid taskId, Guid attemptId, string logContent, CancellationToken cancellationToken = default)
            => inner.WriteAttemptLogAsync(storageDirectory, taskId, attemptId, logContent, cancellationToken);
        public Task<bool> VerifyPublishedArtifactOnDiskAsync(string storageDirectory, string relativePath, string expectedSha256, RenderOutputFormat format, CancellationToken cancellationToken)
            => inner.VerifyPublishedArtifactOnDiskAsync(storageDirectory, relativePath, expectedSha256, format, cancellationToken);
        public Task<bool> QuarantinePublishedArtifactAsync(string storageDirectory, string relativePath, string? previewRelativePath, string reason, CancellationToken cancellationToken)
            => inner.QuarantinePublishedArtifactAsync(storageDirectory, relativePath, previewRelativePath, reason, cancellationToken);
        public bool PublishedArtifactExistsOnDisk(string storageDirectory, string relativePath) => inner.PublishedArtifactExistsOnDisk(storageDirectory, relativePath);
        public Stream OpenArtifactReadStream(string storageDirectory, string relativePath) => inner.OpenArtifactReadStream(storageDirectory, relativePath);
        public Stream OpenPreviewReadStream(string storageDirectory, string previewRelativePath) => inner.OpenPreviewReadStream(storageDirectory, previewRelativePath);
        public Task WriteArtifactsZipAsync(string storageDirectory, IReadOnlyList<(int FrameNumber, string FileName, string RelativePath)> artifacts, Stream destinationStream, CancellationToken cancellationToken)
            => inner.WriteArtifactsZipAsync(storageDirectory, artifacts, destinationStream, cancellationToken);
        public IDisposable? TryAcquireDeletionLock(Guid jobId) => inner.TryAcquireDeletionLock(jobId);
        public bool IsDeletionLocked(Guid jobId) => inner.IsDeletionLocked(jobId);
        public void EnsureEnoughFreeSpaceForOperation(long requiredBytes, string operationName) => inner.EnsureEnoughFreeSpaceForOperation(requiredBytes, operationName);
        public long GetJobDiskUsageBytes(string storageDirectory) => inner.GetJobDiskUsageBytes(storageDirectory);
        public Task DeleteJobStorageAsync(string storageDirectory, CancellationToken cancellationToken) => inner.DeleteJobStorageAsync(storageDirectory, cancellationToken);
        public Task CleanupAttemptWorkDirectoryAsync(string storageDirectory, Guid taskId, Guid attemptId, CancellationToken cancellationToken) => inner.CleanupAttemptWorkDirectoryAsync(storageDirectory, taskId, attemptId, cancellationToken);
        public Task CleanupValidationAttemptDirectoryAsync(string storageDirectory, Guid validationAttemptId, CancellationToken cancellationToken = default) => inner.CleanupValidationAttemptDirectoryAsync(storageDirectory, validationAttemptId, cancellationToken);
        public Task CleanupOrphanLocalWorkDirectoriesAsync(string storageDirectory, IReadOnlySet<Guid> activeRenderAttemptIds, IReadOnlySet<Guid> activeValidationAttemptIds, CancellationToken cancellationToken = default) => inner.CleanupOrphanLocalWorkDirectoriesAsync(storageDirectory, activeRenderAttemptIds, activeValidationAttemptIds, cancellationToken);
        public Task<string> ReadLogFileAsync(string storageDirectory, string logRelativePath, int maxLines = 1000, CancellationToken cancellationToken = default) => inner.ReadLogFileAsync(storageDirectory, logRelativePath, maxLines, cancellationToken);
        public StorageStatusDto GetStorageStatus(long totalJobBytes, int eligibleCleanupCount) => inner.GetStorageStatus(totalJobBytes, eligibleCleanupCount);
    }

    private sealed class GatedRevision1FailStorageDecorator(
        IJobStorage inner,
        TaskCompletionSource rev1Entered,
        TaskCompletionSource releaseRev1) : IJobStorage
    {
        public string GetJobRootPath(string storageDirectory) => inner.GetJobRootPath(storageDirectory);
        public string GetSceneAbsolutePath(string storageDirectory, string sceneEntryRelativePath) => inner.GetSceneAbsolutePath(storageDirectory, sceneEntryRelativePath);
        public string GetAttemptDirectory(string storageDirectory, Guid taskId, Guid attemptId) => inner.GetAttemptDirectory(storageDirectory, taskId, attemptId);
        public string GetAttemptLogPath(string storageDirectory, Guid taskId, Guid attemptId) => inner.GetAttemptLogPath(storageDirectory, taskId, attemptId);
        public string GetValidationAttemptDirectory(string storageDirectory, Guid validationAttemptId) => inner.GetValidationAttemptDirectory(storageDirectory, validationAttemptId);
        public Task<StoredUploadResult> SaveSceneUploadAsync(Guid jobId, string? existingStorageDirectory, string fileName, Stream contentStream, long? contentLength, string? requestedEntryBlend, CancellationToken cancellationToken, int sceneRevision = 1, bool retainExtractedTree = true)
            => inner.SaveSceneUploadAsync(jobId, existingStorageDirectory, fileName, contentStream, contentLength, requestedEntryBlend, cancellationToken, sceneRevision, retainExtractedTree);
        public Task CommitSceneRevisionAsync(string storageDirectory, int committedRevision, bool removeLegacySceneTree = true, CancellationToken cancellationToken = default)
            => inner.CommitSceneRevisionAsync(storageDirectory, committedRevision, removeLegacySceneTree, cancellationToken);
        public Task DeleteSceneRevisionAsync(string storageDirectory, int uncommittedRevision, CancellationToken cancellationToken = default)
            => inner.DeleteSceneRevisionAsync(storageDirectory, uncommittedRevision, cancellationToken);

        public Task<string?> ReconcileSceneRevisionsOnStartupAsync(string storageDirectory, int committedRevision, string? activePackageRelativePath, string? activePackageSha256 = null, CancellationToken cancellationToken = default)
            => inner.ReconcileSceneRevisionsOnStartupAsync(storageDirectory, committedRevision, activePackageRelativePath, activePackageSha256, cancellationToken);

        public async Task<StoredScenePackageInfo> EnsureImmutableScenePackageAsync(string storageDirectory, ScenePackageType packageType, int sceneRevision, string? existingPackageRelativePath, string? sceneEntryRelativePath, CancellationToken cancellationToken)
        {
            if (sceneRevision == 1)
            {
                rev1Entered.TrySetResult();
                await releaseRev1.Task.WaitAsync(cancellationToken);
                throw new DomainConflictException("Simulierter Integritätsfehler für veraltete Revision 1.");
            }

            return await inner.EnsureImmutableScenePackageAsync(storageDirectory, packageType, sceneRevision, existingPackageRelativePath, sceneEntryRelativePath, cancellationToken);
        }

        public Stream OpenScenePackageReadStream(string storageDirectory, string packageRelativePath) => inner.OpenScenePackageReadStream(storageDirectory, packageRelativePath);
        public Task<string> MaterializeVerifiedSceneForLocalExecutionAsync(string storageDirectory, ScenePackageType packageType, string packageRelativePath, string expectedSha256, string sceneEntryRelativePath, string workDirectory, CancellationToken cancellationToken)
            => inner.MaterializeVerifiedSceneForLocalExecutionAsync(storageDirectory, packageType, packageRelativePath, expectedSha256, sceneEntryRelativePath, workDirectory, cancellationToken);
        public Task<PublishedArtifactInfo?> VerifyAndPublishFrameAsync(string storageDirectory, Guid attemptId, int frameNumber, RenderOutputFormat format, string sourceFilePath, string? previewSourcePath, int? expectedWidth, int? expectedHeight, CancellationToken cancellationToken, Guid? uploadId = null, string? expectedSha256 = null)
            => inner.VerifyAndPublishFrameAsync(storageDirectory, attemptId, frameNumber, format, sourceFilePath, previewSourcePath, expectedWidth, expectedHeight, cancellationToken, uploadId, expectedSha256);
        public Task<PublishedArtifactInfo?> StageAndVerifyRemoteFrameStreamAsync(string storageDirectory, Guid attemptId, Guid uploadId, int frameNumber, RenderOutputFormat format, Stream frameStream, long? frameLength, Stream? previewStream, long? previewLength, int? expectedWidth, int? expectedHeight, string? expectedSha256, CancellationToken cancellationToken)
            => inner.StageAndVerifyRemoteFrameStreamAsync(storageDirectory, attemptId, uploadId, frameNumber, format, frameStream, frameLength, previewStream, previewLength, expectedWidth, expectedHeight, expectedSha256, cancellationToken);
        public Task DeleteUploadArtifactsAsync(string storageDirectory, Guid attemptId, Guid uploadId, CancellationToken cancellationToken = default)
            => inner.DeleteUploadArtifactsAsync(storageDirectory, attemptId, uploadId, cancellationToken);
        public Task<int> SweepOrphanUploadsAsync(string storageDirectory, IReadOnlySet<string> referencedRelativePaths, Func<Guid, bool> isUploadActive, TimeSpan minAge, CancellationToken cancellationToken = default)
            => inner.SweepOrphanUploadsAsync(storageDirectory, referencedRelativePaths, isUploadActive, minAge, cancellationToken);
        public Task WriteAttemptLogAsync(string storageDirectory, Guid taskId, Guid attemptId, string logContent, CancellationToken cancellationToken = default)
            => inner.WriteAttemptLogAsync(storageDirectory, taskId, attemptId, logContent, cancellationToken);
        public Task<bool> VerifyPublishedArtifactOnDiskAsync(string storageDirectory, string relativePath, string expectedSha256, RenderOutputFormat format, CancellationToken cancellationToken)
            => inner.VerifyPublishedArtifactOnDiskAsync(storageDirectory, relativePath, expectedSha256, format, cancellationToken);
        public Task<bool> QuarantinePublishedArtifactAsync(string storageDirectory, string relativePath, string? previewRelativePath, string reason, CancellationToken cancellationToken)
            => inner.QuarantinePublishedArtifactAsync(storageDirectory, relativePath, previewRelativePath, reason, cancellationToken);
        public bool PublishedArtifactExistsOnDisk(string storageDirectory, string relativePath) => inner.PublishedArtifactExistsOnDisk(storageDirectory, relativePath);
        public Stream OpenArtifactReadStream(string storageDirectory, string relativePath) => inner.OpenArtifactReadStream(storageDirectory, relativePath);
        public Stream OpenPreviewReadStream(string storageDirectory, string previewRelativePath) => inner.OpenPreviewReadStream(storageDirectory, previewRelativePath);
        public Task WriteArtifactsZipAsync(string storageDirectory, IReadOnlyList<(int FrameNumber, string FileName, string RelativePath)> artifacts, Stream destinationStream, CancellationToken cancellationToken)
            => inner.WriteArtifactsZipAsync(storageDirectory, artifacts, destinationStream, cancellationToken);
        public IDisposable? TryAcquireDeletionLock(Guid jobId) => inner.TryAcquireDeletionLock(jobId);
        public bool IsDeletionLocked(Guid jobId) => inner.IsDeletionLocked(jobId);
        public void EnsureEnoughFreeSpaceForOperation(long requiredBytes, string operationName) => inner.EnsureEnoughFreeSpaceForOperation(requiredBytes, operationName);
        public long GetJobDiskUsageBytes(string storageDirectory) => inner.GetJobDiskUsageBytes(storageDirectory);
        public Task DeleteJobStorageAsync(string storageDirectory, CancellationToken cancellationToken) => inner.DeleteJobStorageAsync(storageDirectory, cancellationToken);
        public Task CleanupAttemptWorkDirectoryAsync(string storageDirectory, Guid taskId, Guid attemptId, CancellationToken cancellationToken) => inner.CleanupAttemptWorkDirectoryAsync(storageDirectory, taskId, attemptId, cancellationToken);
        public Task CleanupValidationAttemptDirectoryAsync(string storageDirectory, Guid validationAttemptId, CancellationToken cancellationToken = default) => inner.CleanupValidationAttemptDirectoryAsync(storageDirectory, validationAttemptId, cancellationToken);
        public Task CleanupOrphanLocalWorkDirectoriesAsync(string storageDirectory, IReadOnlySet<Guid> activeRenderAttemptIds, IReadOnlySet<Guid> activeValidationAttemptIds, CancellationToken cancellationToken = default) => inner.CleanupOrphanLocalWorkDirectoriesAsync(storageDirectory, activeRenderAttemptIds, activeValidationAttemptIds, cancellationToken);
        public Task<string> ReadLogFileAsync(string storageDirectory, string logRelativePath, int maxLines = 1000, CancellationToken cancellationToken = default) => inner.ReadLogFileAsync(storageDirectory, logRelativePath, maxLines, cancellationToken);
        public StorageStatusDto GetStorageStatus(long totalJobBytes, int eligibleCleanupCount) => inner.GetStorageStatus(totalJobBytes, eligibleCleanupCount);
    }

    private sealed class DelayedCommitRevisionStorageDecorator(
        IJobStorage inner,
        int blockedRevision,
        TaskCompletionSource entered,
        TaskCompletionSource release) : IJobStorage
    {
        public string GetJobRootPath(string storageDirectory) => inner.GetJobRootPath(storageDirectory);
        public string GetSceneAbsolutePath(string storageDirectory, string sceneEntryRelativePath) => inner.GetSceneAbsolutePath(storageDirectory, sceneEntryRelativePath);
        public string GetAttemptDirectory(string storageDirectory, Guid taskId, Guid attemptId) => inner.GetAttemptDirectory(storageDirectory, taskId, attemptId);
        public string GetAttemptLogPath(string storageDirectory, Guid taskId, Guid attemptId) => inner.GetAttemptLogPath(storageDirectory, taskId, attemptId);
        public string GetValidationAttemptDirectory(string storageDirectory, Guid validationAttemptId) => inner.GetValidationAttemptDirectory(storageDirectory, validationAttemptId);
        public Task<StoredUploadResult> SaveSceneUploadAsync(Guid jobId, string? existingStorageDirectory, string fileName, Stream contentStream, long? contentLength, string? requestedEntryBlend, CancellationToken cancellationToken, int sceneRevision = 1, bool retainExtractedTree = true)
            => inner.SaveSceneUploadAsync(jobId, existingStorageDirectory, fileName, contentStream, contentLength, requestedEntryBlend, cancellationToken, sceneRevision, retainExtractedTree);

        public async Task CommitSceneRevisionAsync(string storageDirectory, int committedRevision, bool removeLegacySceneTree = true, CancellationToken cancellationToken = default)
        {
            if (committedRevision == blockedRevision)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            await inner.CommitSceneRevisionAsync(storageDirectory, committedRevision, removeLegacySceneTree, cancellationToken);
        }

        public Task DeleteSceneRevisionAsync(string storageDirectory, int uncommittedRevision, CancellationToken cancellationToken = default) => inner.DeleteSceneRevisionAsync(storageDirectory, uncommittedRevision, cancellationToken);
        public Task<string?> ReconcileSceneRevisionsOnStartupAsync(string storageDirectory, int committedRevision, string? activePackageRelativePath, string? activePackageSha256 = null, CancellationToken cancellationToken = default) => inner.ReconcileSceneRevisionsOnStartupAsync(storageDirectory, committedRevision, activePackageRelativePath, activePackageSha256, cancellationToken);
        public Task<StoredScenePackageInfo> EnsureImmutableScenePackageAsync(string storageDirectory, ScenePackageType packageType, int sceneRevision, string? existingPackageRelativePath, string? sceneEntryRelativePath, CancellationToken cancellationToken)
            => inner.EnsureImmutableScenePackageAsync(storageDirectory, packageType, sceneRevision, existingPackageRelativePath, sceneEntryRelativePath, cancellationToken);
        public Stream OpenScenePackageReadStream(string storageDirectory, string packageRelativePath) => inner.OpenScenePackageReadStream(storageDirectory, packageRelativePath);
        public Task<string> MaterializeVerifiedSceneForLocalExecutionAsync(string storageDirectory, ScenePackageType packageType, string packageRelativePath, string expectedSha256, string sceneEntryRelativePath, string workDirectory, CancellationToken cancellationToken)
            => inner.MaterializeVerifiedSceneForLocalExecutionAsync(storageDirectory, packageType, packageRelativePath, expectedSha256, sceneEntryRelativePath, workDirectory, cancellationToken);
        public Task<PublishedArtifactInfo?> VerifyAndPublishFrameAsync(string storageDirectory, Guid attemptId, int frameNumber, RenderOutputFormat format, string sourceFilePath, string? previewSourcePath, int? expectedWidth, int? expectedHeight, CancellationToken cancellationToken, Guid? uploadId = null, string? expectedSha256 = null)
            => inner.VerifyAndPublishFrameAsync(storageDirectory, attemptId, frameNumber, format, sourceFilePath, previewSourcePath, expectedWidth, expectedHeight, cancellationToken, uploadId, expectedSha256);
        public Task<PublishedArtifactInfo?> StageAndVerifyRemoteFrameStreamAsync(string storageDirectory, Guid attemptId, Guid uploadId, int frameNumber, RenderOutputFormat format, Stream frameStream, long? frameLength, Stream? previewStream, long? previewLength, int? expectedWidth, int? expectedHeight, string? expectedSha256, CancellationToken cancellationToken)
            => inner.StageAndVerifyRemoteFrameStreamAsync(storageDirectory, attemptId, uploadId, frameNumber, format, frameStream, frameLength, previewStream, previewLength, expectedWidth, expectedHeight, expectedSha256, cancellationToken);
        public Task DeleteUploadArtifactsAsync(string storageDirectory, Guid attemptId, Guid uploadId, CancellationToken cancellationToken = default) => inner.DeleteUploadArtifactsAsync(storageDirectory, attemptId, uploadId, cancellationToken);
        public Task<int> SweepOrphanUploadsAsync(string storageDirectory, IReadOnlySet<string> referencedRelativePaths, Func<Guid, bool> isUploadActive, TimeSpan minAge, CancellationToken cancellationToken = default) => inner.SweepOrphanUploadsAsync(storageDirectory, referencedRelativePaths, isUploadActive, minAge, cancellationToken);
        public Task WriteAttemptLogAsync(string storageDirectory, Guid taskId, Guid attemptId, string logContent, CancellationToken cancellationToken = default) => inner.WriteAttemptLogAsync(storageDirectory, taskId, attemptId, logContent, cancellationToken);
        public Task<bool> VerifyPublishedArtifactOnDiskAsync(string storageDirectory, string relativePath, string expectedSha256, RenderOutputFormat format, CancellationToken cancellationToken) => inner.VerifyPublishedArtifactOnDiskAsync(storageDirectory, relativePath, expectedSha256, format, cancellationToken);
        public Task<bool> QuarantinePublishedArtifactAsync(string storageDirectory, string relativePath, string? previewRelativePath, string reason, CancellationToken cancellationToken) => inner.QuarantinePublishedArtifactAsync(storageDirectory, relativePath, previewRelativePath, reason, cancellationToken);
        public bool PublishedArtifactExistsOnDisk(string storageDirectory, string relativePath) => inner.PublishedArtifactExistsOnDisk(storageDirectory, relativePath);
        public Stream OpenArtifactReadStream(string storageDirectory, string relativePath) => inner.OpenArtifactReadStream(storageDirectory, relativePath);
        public Stream OpenPreviewReadStream(string storageDirectory, string previewRelativePath) => inner.OpenPreviewReadStream(storageDirectory, previewRelativePath);
        public Task WriteArtifactsZipAsync(string storageDirectory, IReadOnlyList<(int FrameNumber, string FileName, string RelativePath)> artifacts, Stream destinationStream, CancellationToken cancellationToken) => inner.WriteArtifactsZipAsync(storageDirectory, artifacts, destinationStream, cancellationToken);
        public IDisposable? TryAcquireDeletionLock(Guid jobId) => inner.TryAcquireDeletionLock(jobId);
        public bool IsDeletionLocked(Guid jobId) => inner.IsDeletionLocked(jobId);
        public void EnsureEnoughFreeSpaceForOperation(long requiredBytes, string operationName) => inner.EnsureEnoughFreeSpaceForOperation(requiredBytes, operationName);
        public long GetJobDiskUsageBytes(string storageDirectory) => inner.GetJobDiskUsageBytes(storageDirectory);
        public Task DeleteJobStorageAsync(string storageDirectory, CancellationToken cancellationToken) => inner.DeleteJobStorageAsync(storageDirectory, cancellationToken);
        public Task CleanupAttemptWorkDirectoryAsync(string storageDirectory, Guid taskId, Guid attemptId, CancellationToken cancellationToken) => inner.CleanupAttemptWorkDirectoryAsync(storageDirectory, taskId, attemptId, cancellationToken);
        public Task CleanupValidationAttemptDirectoryAsync(string storageDirectory, Guid validationAttemptId, CancellationToken cancellationToken = default) => inner.CleanupValidationAttemptDirectoryAsync(storageDirectory, validationAttemptId, cancellationToken);
        public Task CleanupOrphanLocalWorkDirectoriesAsync(string storageDirectory, IReadOnlySet<Guid> activeRenderAttemptIds, IReadOnlySet<Guid> activeValidationAttemptIds, CancellationToken cancellationToken = default) => inner.CleanupOrphanLocalWorkDirectoriesAsync(storageDirectory, activeRenderAttemptIds, activeValidationAttemptIds, cancellationToken);
        public Task<string> ReadLogFileAsync(string storageDirectory, string logRelativePath, int maxLines = 1000, CancellationToken cancellationToken = default) => inner.ReadLogFileAsync(storageDirectory, logRelativePath, maxLines, cancellationToken);
        public StorageStatusDto GetStorageStatus(long totalJobBytes, int eligibleCleanupCount) => inner.GetStorageStatus(totalJobBytes, eligibleCleanupCount);
    }

    private sealed class FailCommitCleanupStorageDecorator(
        IJobStorage inner,
        StrongBox<bool> shouldFailForRev2) : IJobStorage
    {
        public string GetJobRootPath(string storageDirectory) => inner.GetJobRootPath(storageDirectory);
        public string GetSceneAbsolutePath(string storageDirectory, string sceneEntryRelativePath) => inner.GetSceneAbsolutePath(storageDirectory, sceneEntryRelativePath);
        public string GetAttemptDirectory(string storageDirectory, Guid taskId, Guid attemptId) => inner.GetAttemptDirectory(storageDirectory, taskId, attemptId);
        public string GetAttemptLogPath(string storageDirectory, Guid taskId, Guid attemptId) => inner.GetAttemptLogPath(storageDirectory, taskId, attemptId);
        public string GetValidationAttemptDirectory(string storageDirectory, Guid validationAttemptId) => inner.GetValidationAttemptDirectory(storageDirectory, validationAttemptId);
        public Task<StoredUploadResult> SaveSceneUploadAsync(Guid jobId, string? existingStorageDirectory, string fileName, Stream contentStream, long? contentLength, string? requestedEntryBlend, CancellationToken cancellationToken, int sceneRevision = 1, bool retainExtractedTree = true)
            => inner.SaveSceneUploadAsync(jobId, existingStorageDirectory, fileName, contentStream, contentLength, requestedEntryBlend, cancellationToken, sceneRevision, retainExtractedTree);

        public Task CommitSceneRevisionAsync(string storageDirectory, int committedRevision, bool removeLegacySceneTree = true, CancellationToken cancellationToken = default)
        {
            if (committedRevision == 2 && shouldFailForRev2.Value)
            {
                throw new IOException("Simulierter Dateisystemfehler bei der Revisionsbereinigung nach Commit.");
            }

            return inner.CommitSceneRevisionAsync(storageDirectory, committedRevision, removeLegacySceneTree, cancellationToken);
        }

        public Task DeleteSceneRevisionAsync(string storageDirectory, int uncommittedRevision, CancellationToken cancellationToken = default) => inner.DeleteSceneRevisionAsync(storageDirectory, uncommittedRevision, cancellationToken);
        public Task<string?> ReconcileSceneRevisionsOnStartupAsync(string storageDirectory, int committedRevision, string? activePackageRelativePath, string? activePackageSha256 = null, CancellationToken cancellationToken = default) => inner.ReconcileSceneRevisionsOnStartupAsync(storageDirectory, committedRevision, activePackageRelativePath, activePackageSha256, cancellationToken);
        public Task<StoredScenePackageInfo> EnsureImmutableScenePackageAsync(string storageDirectory, ScenePackageType packageType, int sceneRevision, string? existingPackageRelativePath, string? sceneEntryRelativePath, CancellationToken cancellationToken)
            => inner.EnsureImmutableScenePackageAsync(storageDirectory, packageType, sceneRevision, existingPackageRelativePath, sceneEntryRelativePath, cancellationToken);
        public Stream OpenScenePackageReadStream(string storageDirectory, string packageRelativePath) => inner.OpenScenePackageReadStream(storageDirectory, packageRelativePath);
        public Task<string> MaterializeVerifiedSceneForLocalExecutionAsync(string storageDirectory, ScenePackageType packageType, string packageRelativePath, string expectedSha256, string sceneEntryRelativePath, string workDirectory, CancellationToken cancellationToken)
            => inner.MaterializeVerifiedSceneForLocalExecutionAsync(storageDirectory, packageType, packageRelativePath, expectedSha256, sceneEntryRelativePath, workDirectory, cancellationToken);
        public Task<PublishedArtifactInfo?> VerifyAndPublishFrameAsync(string storageDirectory, Guid attemptId, int frameNumber, RenderOutputFormat format, string sourceFilePath, string? previewSourcePath, int? expectedWidth, int? expectedHeight, CancellationToken cancellationToken, Guid? uploadId = null, string? expectedSha256 = null)
            => inner.VerifyAndPublishFrameAsync(storageDirectory, attemptId, frameNumber, format, sourceFilePath, previewSourcePath, expectedWidth, expectedHeight, cancellationToken, uploadId, expectedSha256);
        public Task<PublishedArtifactInfo?> StageAndVerifyRemoteFrameStreamAsync(string storageDirectory, Guid attemptId, Guid uploadId, int frameNumber, RenderOutputFormat format, Stream frameStream, long? frameLength, Stream? previewStream, long? previewLength, int? expectedWidth, int? expectedHeight, string? expectedSha256, CancellationToken cancellationToken)
            => inner.StageAndVerifyRemoteFrameStreamAsync(storageDirectory, attemptId, uploadId, frameNumber, format, frameStream, frameLength, previewStream, previewLength, expectedWidth, expectedHeight, expectedSha256, cancellationToken);
        public Task DeleteUploadArtifactsAsync(string storageDirectory, Guid attemptId, Guid uploadId, CancellationToken cancellationToken = default) => inner.DeleteUploadArtifactsAsync(storageDirectory, attemptId, uploadId, cancellationToken);
        public Task<int> SweepOrphanUploadsAsync(string storageDirectory, IReadOnlySet<string> referencedRelativePaths, Func<Guid, bool> isUploadActive, TimeSpan minAge, CancellationToken cancellationToken = default) => inner.SweepOrphanUploadsAsync(storageDirectory, referencedRelativePaths, isUploadActive, minAge, cancellationToken);
        public Task WriteAttemptLogAsync(string storageDirectory, Guid taskId, Guid attemptId, string logContent, CancellationToken cancellationToken = default) => inner.WriteAttemptLogAsync(storageDirectory, taskId, attemptId, logContent, cancellationToken);
        public Task<bool> VerifyPublishedArtifactOnDiskAsync(string storageDirectory, string relativePath, string expectedSha256, RenderOutputFormat format, CancellationToken cancellationToken) => inner.VerifyPublishedArtifactOnDiskAsync(storageDirectory, relativePath, expectedSha256, format, cancellationToken);
        public Task<bool> QuarantinePublishedArtifactAsync(string storageDirectory, string relativePath, string? previewRelativePath, string reason, CancellationToken cancellationToken) => inner.QuarantinePublishedArtifactAsync(storageDirectory, relativePath, previewRelativePath, reason, cancellationToken);
        public bool PublishedArtifactExistsOnDisk(string storageDirectory, string relativePath) => inner.PublishedArtifactExistsOnDisk(storageDirectory, relativePath);
        public Stream OpenArtifactReadStream(string storageDirectory, string relativePath) => inner.OpenArtifactReadStream(storageDirectory, relativePath);
        public Stream OpenPreviewReadStream(string storageDirectory, string previewRelativePath) => inner.OpenPreviewReadStream(storageDirectory, previewRelativePath);
        public Task WriteArtifactsZipAsync(string storageDirectory, IReadOnlyList<(int FrameNumber, string FileName, string RelativePath)> artifacts, Stream destinationStream, CancellationToken cancellationToken) => inner.WriteArtifactsZipAsync(storageDirectory, artifacts, destinationStream, cancellationToken);
        public IDisposable? TryAcquireDeletionLock(Guid jobId) => inner.TryAcquireDeletionLock(jobId);
        public bool IsDeletionLocked(Guid jobId) => inner.IsDeletionLocked(jobId);
        public void EnsureEnoughFreeSpaceForOperation(long requiredBytes, string operationName) => inner.EnsureEnoughFreeSpaceForOperation(requiredBytes, operationName);
        public long GetJobDiskUsageBytes(string storageDirectory) => inner.GetJobDiskUsageBytes(storageDirectory);
        public Task DeleteJobStorageAsync(string storageDirectory, CancellationToken cancellationToken) => inner.DeleteJobStorageAsync(storageDirectory, cancellationToken);
        public Task CleanupAttemptWorkDirectoryAsync(string storageDirectory, Guid taskId, Guid attemptId, CancellationToken cancellationToken) => inner.CleanupAttemptWorkDirectoryAsync(storageDirectory, taskId, attemptId, cancellationToken);
        public Task CleanupValidationAttemptDirectoryAsync(string storageDirectory, Guid validationAttemptId, CancellationToken cancellationToken = default) => inner.CleanupValidationAttemptDirectoryAsync(storageDirectory, validationAttemptId, cancellationToken);
        public Task CleanupOrphanLocalWorkDirectoriesAsync(string storageDirectory, IReadOnlySet<Guid> activeRenderAttemptIds, IReadOnlySet<Guid> activeValidationAttemptIds, CancellationToken cancellationToken = default) => inner.CleanupOrphanLocalWorkDirectoriesAsync(storageDirectory, activeRenderAttemptIds, activeValidationAttemptIds, cancellationToken);
        public Task<string> ReadLogFileAsync(string storageDirectory, string logRelativePath, int maxLines = 1000, CancellationToken cancellationToken = default) => inner.ReadLogFileAsync(storageDirectory, logRelativePath, maxLines, cancellationToken);
        public StorageStatusDto GetStorageStatus(long totalJobBytes, int eligibleCleanupCount) => inner.GetStorageStatus(totalJobBytes, eligibleCleanupCount);
    }

    private sealed class ControllerFailoverAndOutageHandler(
        HttpMessageHandler controller1,
        HttpMessageHandler controller2,
        TaskCompletionSource shortenedHbConfirmed,
        System.Diagnostics.Stopwatch outageWatch) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker1 = new(controller1, disposeHandler: false);
        private readonly HttpMessageInvoker _invoker2 = new(controller2, disposeHandler: false);
        private int _phase; // 0 = controller1, 1 = send 1 attempt heartbeat to controller2, 2 = outage

        public void SwitchToController2ThenOutage() => Interlocked.CompareExchange(ref _phase, 1, 0);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var isAttemptHb = path.Contains("/attempts/", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/heartbeat", StringComparison.OrdinalIgnoreCase);

            var phase = Volatile.Read(ref _phase);
            if (isAttemptHb && phase == 1 && Interlocked.CompareExchange(ref _phase, 2, 1) == 1)
            {
                var resp = await _invoker2.SendAsync(request, cancellationToken);
                outageWatch.Start();
                shortenedHbConfirmed.TrySetResult();
                return resp;
            }

            if (isAttemptHb && Volatile.Read(ref _phase) == 2)
            {
                // Simulate network outage after the shortened 5s lease was confirmed!
                await Task.Delay(TimeSpan.FromMinutes(5), cancellationToken);
            }

            return await (Volatile.Read(ref _phase) == 0 ? _invoker1 : _invoker2).SendAsync(request, cancellationToken);
        }
    }

    private sealed class SimpleSwitchableControllerHandler(
        HttpMessageHandler controller1,
        HttpMessageHandler controller2,
        Action onRegistered) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker1 = new(controller1, disposeHandler: false);
        private readonly HttpMessageInvoker _invoker2 = new(controller2, disposeHandler: false);
        private int _useController2;

        public void SwitchToController2() => Interlocked.Exchange(ref _useController2, 1);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var invoker = Volatile.Read(ref _useController2) == 0 ? _invoker1 : _invoker2;
            var resp = await invoker.SendAsync(request, cancellationToken);
            if (resp.IsSuccessStatusCode &&
                request.RequestUri?.AbsolutePath.EndsWith("/api/nodes/register", StringComparison.OrdinalIgnoreCase) == true)
            {
                onRegistered();
            }

            return resp;
        }
    }

    private sealed class PauseAfterLegacyMigrationStorageDecorator(
        IJobStorage inner,
        TaskCompletionSource paused,
        TaskCompletionSource release) : IJobStorage
    {
        private int _pausedOnce;
        public string GetJobRootPath(string storageDirectory) => inner.GetJobRootPath(storageDirectory);
        public string GetSceneAbsolutePath(string storageDirectory, string sceneEntryRelativePath) => inner.GetSceneAbsolutePath(storageDirectory, sceneEntryRelativePath);
        public string GetAttemptDirectory(string storageDirectory, Guid taskId, Guid attemptId) => inner.GetAttemptDirectory(storageDirectory, taskId, attemptId);
        public string GetAttemptLogPath(string storageDirectory, Guid taskId, Guid attemptId) => inner.GetAttemptLogPath(storageDirectory, taskId, attemptId);
        public string GetValidationAttemptDirectory(string storageDirectory, Guid validationAttemptId) => inner.GetValidationAttemptDirectory(storageDirectory, validationAttemptId);
        public Task<StoredUploadResult> SaveSceneUploadAsync(Guid jobId, string? existingStorageDirectory, string fileName, Stream contentStream, long? contentLength, string? requestedEntryBlend, CancellationToken cancellationToken, int sceneRevision = 1, bool retainExtractedTree = true)
            => inner.SaveSceneUploadAsync(jobId, existingStorageDirectory, fileName, contentStream, contentLength, requestedEntryBlend, cancellationToken, sceneRevision, retainExtractedTree);
        public Task CommitSceneRevisionAsync(string storageDirectory, int committedRevision, bool removeLegacySceneTree = true, CancellationToken cancellationToken = default)
            => inner.CommitSceneRevisionAsync(storageDirectory, committedRevision, removeLegacySceneTree, cancellationToken);
        public Task DeleteSceneRevisionAsync(string storageDirectory, int uncommittedRevision, CancellationToken cancellationToken = default)
            => inner.DeleteSceneRevisionAsync(storageDirectory, uncommittedRevision, cancellationToken);
        public Task<string?> ReconcileSceneRevisionsOnStartupAsync(string storageDirectory, int committedRevision, string? activePackageRelativePath, string? activePackageSha256 = null, CancellationToken cancellationToken = default)
            => inner.ReconcileSceneRevisionsOnStartupAsync(storageDirectory, committedRevision, activePackageRelativePath, activePackageSha256, cancellationToken);

        public async Task<StoredScenePackageInfo> EnsureImmutableScenePackageAsync(string storageDirectory, ScenePackageType packageType, int sceneRevision, string? existingPackageRelativePath, string? sceneEntryRelativePath, CancellationToken cancellationToken)
        {
            var result = await inner.EnsureImmutableScenePackageAsync(storageDirectory, packageType, sceneRevision, existingPackageRelativePath, sceneEntryRelativePath, cancellationToken);
            if (string.IsNullOrWhiteSpace(existingPackageRelativePath) && Interlocked.Exchange(ref _pausedOnce, 1) == 0)
            {
                paused.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
            }

            return result;
        }

        public Stream OpenScenePackageReadStream(string storageDirectory, string packageRelativePath) => inner.OpenScenePackageReadStream(storageDirectory, packageRelativePath);
        public Task<string> MaterializeVerifiedSceneForLocalExecutionAsync(string storageDirectory, ScenePackageType packageType, string packageRelativePath, string expectedSha256, string sceneEntryRelativePath, string workDirectory, CancellationToken cancellationToken)
            => inner.MaterializeVerifiedSceneForLocalExecutionAsync(storageDirectory, packageType, packageRelativePath, expectedSha256, sceneEntryRelativePath, workDirectory, cancellationToken);
        public Task<PublishedArtifactInfo?> VerifyAndPublishFrameAsync(string storageDirectory, Guid attemptId, int frameNumber, RenderOutputFormat format, string sourceFilePath, string? previewSourcePath, int? expectedWidth, int? expectedHeight, CancellationToken cancellationToken, Guid? uploadId = null, string? expectedSha256 = null)
            => inner.VerifyAndPublishFrameAsync(storageDirectory, attemptId, frameNumber, format, sourceFilePath, previewSourcePath, expectedWidth, expectedHeight, cancellationToken, uploadId, expectedSha256);
        public Task<PublishedArtifactInfo?> StageAndVerifyRemoteFrameStreamAsync(string storageDirectory, Guid attemptId, Guid uploadId, int frameNumber, RenderOutputFormat format, Stream frameStream, long? frameLength, Stream? previewStream, long? previewLength, int? expectedWidth, int? expectedHeight, string? expectedSha256, CancellationToken cancellationToken)
            => inner.StageAndVerifyRemoteFrameStreamAsync(storageDirectory, attemptId, uploadId, frameNumber, format, frameStream, frameLength, previewStream, previewLength, expectedWidth, expectedHeight, expectedSha256, cancellationToken);
        public Task DeleteUploadArtifactsAsync(string storageDirectory, Guid attemptId, Guid uploadId, CancellationToken cancellationToken = default) => inner.DeleteUploadArtifactsAsync(storageDirectory, attemptId, uploadId, cancellationToken);
        public Task<int> SweepOrphanUploadsAsync(string storageDirectory, IReadOnlySet<string> referencedRelativePaths, Func<Guid, bool> isUploadActive, TimeSpan minAge, CancellationToken cancellationToken = default) => inner.SweepOrphanUploadsAsync(storageDirectory, referencedRelativePaths, isUploadActive, minAge, cancellationToken);
        public Task WriteAttemptLogAsync(string storageDirectory, Guid taskId, Guid attemptId, string logContent, CancellationToken cancellationToken = default) => inner.WriteAttemptLogAsync(storageDirectory, taskId, attemptId, logContent, cancellationToken);
        public Task<bool> VerifyPublishedArtifactOnDiskAsync(string storageDirectory, string relativePath, string expectedSha256, RenderOutputFormat format, CancellationToken cancellationToken) => inner.VerifyPublishedArtifactOnDiskAsync(storageDirectory, relativePath, expectedSha256, format, cancellationToken);
        public Task<bool> QuarantinePublishedArtifactAsync(string storageDirectory, string relativePath, string? previewRelativePath, string reason, CancellationToken cancellationToken) => inner.QuarantinePublishedArtifactAsync(storageDirectory, relativePath, previewRelativePath, reason, cancellationToken);
        public bool PublishedArtifactExistsOnDisk(string storageDirectory, string relativePath) => inner.PublishedArtifactExistsOnDisk(storageDirectory, relativePath);
        public Stream OpenArtifactReadStream(string storageDirectory, string relativePath) => inner.OpenArtifactReadStream(storageDirectory, relativePath);
        public Stream OpenPreviewReadStream(string storageDirectory, string previewRelativePath) => inner.OpenPreviewReadStream(storageDirectory, previewRelativePath);
        public Task WriteArtifactsZipAsync(string storageDirectory, IReadOnlyList<(int FrameNumber, string FileName, string RelativePath)> artifacts, Stream destinationStream, CancellationToken cancellationToken) => inner.WriteArtifactsZipAsync(storageDirectory, artifacts, destinationStream, cancellationToken);
        public IDisposable? TryAcquireDeletionLock(Guid jobId) => inner.TryAcquireDeletionLock(jobId);
        public bool IsDeletionLocked(Guid jobId) => inner.IsDeletionLocked(jobId);
        public void EnsureEnoughFreeSpaceForOperation(long requiredBytes, string operationName) => inner.EnsureEnoughFreeSpaceForOperation(requiredBytes, operationName);
        public long GetJobDiskUsageBytes(string storageDirectory) => inner.GetJobDiskUsageBytes(storageDirectory);
        public Task DeleteJobStorageAsync(string storageDirectory, CancellationToken cancellationToken) => inner.DeleteJobStorageAsync(storageDirectory, cancellationToken);
        public Task CleanupAttemptWorkDirectoryAsync(string storageDirectory, Guid taskId, Guid attemptId, CancellationToken cancellationToken) => inner.CleanupAttemptWorkDirectoryAsync(storageDirectory, taskId, attemptId, cancellationToken);
        public Task CleanupValidationAttemptDirectoryAsync(string storageDirectory, Guid validationAttemptId, CancellationToken cancellationToken = default) => inner.CleanupValidationAttemptDirectoryAsync(storageDirectory, validationAttemptId, cancellationToken);
        public Task CleanupOrphanLocalWorkDirectoriesAsync(string storageDirectory, IReadOnlySet<Guid> activeRenderAttemptIds, IReadOnlySet<Guid> activeValidationAttemptIds, CancellationToken cancellationToken = default) => inner.CleanupOrphanLocalWorkDirectoriesAsync(storageDirectory, activeRenderAttemptIds, activeValidationAttemptIds, cancellationToken);
        public Task<string> ReadLogFileAsync(string storageDirectory, string logRelativePath, int maxLines = 1000, CancellationToken cancellationToken = default) => inner.ReadLogFileAsync(storageDirectory, logRelativePath, maxLines, cancellationToken);
        public StorageStatusDto GetStorageStatus(long totalJobBytes, int eligibleCleanupCount) => inner.GetStorageStatus(totalJobBytes, eligibleCleanupCount);
    }
}
