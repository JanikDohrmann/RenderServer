using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using RenderServer.Contracts.Nodes;

namespace RenderServer.NodeAgent;

public sealed class LeaseExpiredException(string message) : Exception(message);

public sealed class NodeControllerClient(HttpClient httpClient)
{
    public async Task<RegisterNodeResponse> RegisterAsync(RegisterNodeRequest request, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync("/api/nodes/register", request, ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<RegisterNodeResponse>(ct))!;
    }

    public async Task<NodeIdleHeartbeatResponse> SendIdleHeartbeatAsync(Guid nodeId, int activeSlots, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync(
            $"/api/nodes/{nodeId}/heartbeat",
            new NodeIdleHeartbeatRequest(activeSlots),
            ct);
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<NodeIdleHeartbeatResponse>(ct))!;
    }

    public async Task<(ClaimedRemoteRenderTaskDto? Task, long SentTimestamp)> ClaimRenderTaskAsync(Guid nodeId, CancellationToken ct)
    {
        // Record monotonic send timestamp BEFORE sending the HTTP request for conservative lease guard!
        var sentTimestamp = Stopwatch.GetTimestamp();
        using var resp = await httpClient.PostAsync($"/api/nodes/{nodeId}/tasks/claim", content: null, ct);
        if (resp.StatusCode == HttpStatusCode.NoContent)
        {
            return (null, sentTimestamp);
        }

        resp.EnsureSuccessStatusCode();
        var task = await resp.Content.ReadFromJsonAsync<ClaimedRemoteRenderTaskDto>(ct);
        return (task, sentTimestamp);
    }

    public async Task<(ClaimedRemoteValidationTaskDto? Task, long SentTimestamp)> ClaimValidationTaskAsync(Guid nodeId, CancellationToken ct)
    {
        var sentTimestamp = Stopwatch.GetTimestamp();
        using var resp = await httpClient.PostAsync($"/api/nodes/{nodeId}/validations/claim", content: null, ct);
        if (resp.StatusCode == HttpStatusCode.NoContent)
        {
            return (null, sentTimestamp);
        }

        resp.EnsureSuccessStatusCode();
        var task = await resp.Content.ReadFromJsonAsync<ClaimedRemoteValidationTaskDto>(ct);
        return (task, sentTimestamp);
    }

    public async Task<(AttemptHeartbeatResponse Response, long SentTimestamp)> HeartbeatRenderAttemptAsync(
        Guid nodeId,
        Guid attemptId,
        AttemptHeartbeatRequest request,
        CancellationToken ct)
    {
        var sentTimestamp = Stopwatch.GetTimestamp();
        using var resp = await httpClient.PostAsJsonAsync($"/api/nodes/{nodeId}/attempts/{attemptId}/heartbeat", request, ct);
        if (resp.StatusCode == HttpStatusCode.Conflict)
        {
            throw new LeaseExpiredException(await resp.Content.ReadAsStringAsync(ct));
        }

        resp.EnsureSuccessStatusCode();
        var body = (await resp.Content.ReadFromJsonAsync<AttemptHeartbeatResponse>(ct))!;
        return (body, sentTimestamp);
    }

    public async Task<(AttemptHeartbeatResponse Response, long SentTimestamp)> HeartbeatValidationAttemptAsync(
        Guid nodeId,
        Guid validationAttemptId,
        AttemptHeartbeatRequest request,
        CancellationToken ct)
    {
        var sentTimestamp = Stopwatch.GetTimestamp();
        using var resp = await httpClient.PostAsJsonAsync($"/api/nodes/{nodeId}/validations/{validationAttemptId}/heartbeat", request, ct);
        if (resp.StatusCode == HttpStatusCode.Conflict)
        {
            throw new LeaseExpiredException(await resp.Content.ReadAsStringAsync(ct));
        }

        resp.EnsureSuccessStatusCode();
        var body = (await resp.Content.ReadFromJsonAsync<AttemptHeartbeatResponse>(ct))!;
        return (body, sentTimestamp);
    }

    public async Task DownloadScenePackageAsync(
        Guid jobId,
        string destinationFilePath,
        CancellationToken ct,
        Action<long, long?>? onProgress = null)
    {
        using var resp = await httpClient.GetAsync($"/api/nodes/jobs/{jobId}/scene", HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var totalBytes = resp.Content.Headers.ContentLength;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 262144, useAsync: true);

        if (onProgress is null)
        {
            await src.CopyToAsync(dst, 262144, ct);
            return;
        }

        var buffer = new byte[262144];
        long totalRead = 0;
        int read;
        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            totalRead += read;
            onProgress(totalRead, totalBytes);
        }
    }

    public async Task<UploadFrameResponse> UploadFrameAsync(
        Guid attemptId,
        int frameNumber,
        Guid leaseToken,
        string frameFilePath,
        string? previewFilePath,
        CancellationToken ct)
    {
        string sha256;
        const int hashBufferSize = 1024 * 1024;
        await using (var hashFs = new FileStream(
            frameFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            hashBufferSize,
            FileOptions.SequentialScan | FileOptions.Asynchronous))
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[hashBufferSize];
            int n;
            while ((n = await hashFs.ReadAsync(buf, ct)) > 0)
            {
                hasher.AppendData(buf, 0, n);
            }

            sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
        }

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(leaseToken.ToString("D")), "leaseToken");
        form.Add(new StringContent(sha256), "sha256");

        await using var frameFs = new FileStream(frameFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var frameContent = new StreamContent(frameFs);
        frameContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(frameContent, "frame", Path.GetFileName(frameFilePath));

        FileStream? previewFs = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(previewFilePath) && File.Exists(previewFilePath))
            {
                previewFs = new FileStream(previewFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                var previewContent = new StreamContent(previewFs);
                previewContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(previewContent, "preview", Path.GetFileName(previewFilePath));
            }

            using var resp = await httpClient.PostAsync($"/api/nodes/attempts/{attemptId}/frames/{frameNumber}", form, ct);
            if (resp.StatusCode == HttpStatusCode.Conflict)
            {
                throw new LeaseExpiredException(await resp.Content.ReadAsStringAsync(ct));
            }

            resp.EnsureSuccessStatusCode();
            return (await resp.Content.ReadFromJsonAsync<UploadFrameResponse>(ct))!;
        }
        finally
        {
            if (previewFs is not null)
            {
                await previewFs.DisposeAsync();
            }
        }
    }

    public async Task CompleteRenderAttemptAsync(Guid attemptId, CompleteRemoteAttemptRequest request, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync($"/api/nodes/attempts/{attemptId}/complete", request, ct);
        if (resp.StatusCode == HttpStatusCode.Conflict)
        {
            throw new LeaseExpiredException(await resp.Content.ReadAsStringAsync(ct));
        }

        resp.EnsureSuccessStatusCode();
    }

    public async Task CompleteValidationAttemptAsync(Guid validationAttemptId, CompleteRemoteValidationRequest request, CancellationToken ct)
    {
        using var resp = await httpClient.PostAsJsonAsync($"/api/nodes/validations/{validationAttemptId}/complete", request, ct);
        if (resp.StatusCode == HttpStatusCode.Conflict)
        {
            throw new LeaseExpiredException(await resp.Content.ReadAsStringAsync(ct));
        }

        resp.EnsureSuccessStatusCode();
    }
}
