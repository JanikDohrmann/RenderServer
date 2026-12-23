using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Contracts.Nodes;
using RenderServer.Domain.Exceptions;
using RenderServer.Web.Security;

namespace RenderServer.Web.Endpoints;

public static class NodeEndpoints
{
    public static void MapNodeEndpoints(this IEndpointRouteBuilder app)
    {
        var nodes = app.MapGroup("/api/nodes")
            .WithTags("Nodes")
            .RequireAuthorization(AuthPolicies.NodeOnly);

        nodes.MapPost("/register", async (
            RegisterNodeRequest request,
            ClaimsPrincipal user,
            INodeRegistryService registry,
            CancellationToken ct) =>
        {
            var nodeId = GetAuthenticatedNodeId(user);
            var response = await registry.RegisterNodeAsync(nodeId, request, ct);
            return Results.Ok(response);
        })
        .WithSummary("Render-Node registrieren und Capabilities melden")
        .Produces<RegisterNodeResponse>(StatusCodes.Status200OK);

        nodes.MapPost("/{nodeId:guid}/heartbeat", async (
            Guid nodeId,
            NodeIdleHeartbeatRequest? request,
            ClaimsPrincipal user,
            INodeRegistryService registry,
            CancellationToken ct) =>
        {
            if (GetAuthenticatedNodeId(user) != nodeId)
            {
                return Results.Forbid();
            }

            var response = await registry.RecordIdleHeartbeatAsync(nodeId, request ?? new NodeIdleHeartbeatRequest(), ct);
            return Results.Ok(response);
        })
        .WithSummary("Leerlauf-Heartbeat eines Render-Nodes")
        .Produces<NodeIdleHeartbeatResponse>(StatusCodes.Status200OK);

        nodes.MapPost("/{nodeId:guid}/tasks/claim", async (
            Guid nodeId,
            ClaimsPrincipal user,
            INodeTaskCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (GetAuthenticatedNodeId(user) != nodeId)
            {
                return Results.Forbid();
            }

            var claimed = await coordinator.ClaimNextRemoteRenderTaskAsync(nodeId, ct);
            return claimed is null ? Results.NoContent() : Results.Ok(claimed);
        })
        .WithSummary("Nächsten passenden Render-Task für einen Node reservieren")
        .Produces<ClaimedRemoteRenderTaskDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status204NoContent);

        nodes.MapPost("/{nodeId:guid}/attempts/{attemptId:guid}/heartbeat", async (
            Guid nodeId,
            Guid attemptId,
            AttemptHeartbeatRequest request,
            ClaimsPrincipal user,
            INodeTaskCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (GetAuthenticatedNodeId(user) != nodeId)
            {
                return Results.Forbid();
            }

            var response = await coordinator.HeartbeatRenderAttemptAsync(nodeId, attemptId, request, ct);
            return Results.Ok(response);
        })
        .WithSummary("Lease-Verlängerung und Fortschritt für aktiven Render-Attempt")
        .Produces<AttemptHeartbeatResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status409Conflict);

        nodes.MapGet("/jobs/{jobId:guid}/scene", async (
            Guid jobId,
            HttpContext httpContext,
            ClaimsPrincipal user,
            INodeTaskCoordinator coordinator,
            CancellationToken ct) =>
        {
            var nodeId = GetAuthenticatedNodeId(user);
            var opened = await coordinator.OpenScenePackageForNodeAsync(nodeId, jobId, ct);
            if (opened is null)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var (stream, fileName, contentType, sha256, sizeBytes, deletionLock) = opened.Value;
            var etag = $"\"{sha256}\"";

            if (httpContext.Request.Headers.IfNoneMatch.Any(v =>
                    string.Equals(v?.Trim().Trim('"'), sha256, StringComparison.OrdinalIgnoreCase)))
            {
                await stream.DisposeAsync();
                deletionLock?.Dispose();
                httpContext.Response.Headers.ETag = etag;
                httpContext.Response.Headers["X-Scene-Sha256"] = sha256;
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            httpContext.Response.Headers.ETag = etag;
            httpContext.Response.Headers["X-Scene-Sha256"] = sha256;
            httpContext.Response.Headers.ContentLength = sizeBytes;
            httpContext.Response.OnCompleted(() =>
            {
                deletionLock?.Dispose();
                return Task.CompletedTask;
            });

            return Results.File(stream, contentType, fileName, enableRangeProcessing: false);
        })
        .WithSummary("Unveränderliches Szenenpaket für einen Node mit aktivem Lease streamen")
        .Produces(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status304NotModified)
        .Produces(StatusCodes.Status403Forbidden);

        nodes.MapPost("/attempts/{attemptId:guid}/frames/{frameNumber:int}", async (
            Guid attemptId,
            int frameNumber,
            HttpRequest request,
            ClaimsPrincipal user,
            INodeTaskCoordinator coordinator,
            IOptions<StorageOptions> storageOptions,
            CancellationToken ct) =>
        {
            var bodyFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyFeature is { IsReadOnly: false })
            {
                bodyFeature.MaxRequestBodySize = storageOptions.Value.MaxUploadBytes;
            }

            var nodeId = GetAuthenticatedNodeId(user);

            if (!request.HasFormContentType)
            {
                throw new DomainValidationException("Frame-Upload erfordert multipart/form-data.");
            }

            var form = await request.ReadFormAsync(ct);
            var leaseTokenRaw = form["leaseToken"].FirstOrDefault() ?? request.Headers["X-Lease-Token"].FirstOrDefault();
            if (!Guid.TryParse(leaseTokenRaw, out var leaseToken))
            {
                throw new DomainValidationException("Fehlendes oder ungültiges LeaseToken.");
            }

            var expectedSha256 = form["sha256"].FirstOrDefault() ?? request.Headers["X-Frame-Sha256"].FirstOrDefault();
            var frameFile = form.Files.GetFile("frame") ?? (form.Files.Count > 0 ? form.Files[0] : null);
            if (frameFile is null)
            {
                throw new DomainValidationException("Multipart-Formular enthält keine 'frame'-Datei.");
            }

            var previewFile = form.Files.GetFile("preview");
            await using var frameStream = frameFile.OpenReadStream();
            await using var previewStream = previewFile?.OpenReadStream();

            var result = await coordinator.UploadRemoteFrameAsync(
                nodeId,
                attemptId,
                frameNumber,
                leaseToken,
                expectedSha256,
                frameStream,
                frameFile.Length,
                previewStream,
                previewFile?.Length,
                ct);

            return Results.Ok(result);
        })
        .DisableAntiforgery()
        .WithSummary("Gerendertes Frame (und optionale PNG-Vorschau) gefenct hochladen")
        .Produces<UploadFrameResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status409Conflict);

        nodes.MapPost("/attempts/{attemptId:guid}/complete", async (
            Guid attemptId,
            CompleteRemoteAttemptRequest request,
            ClaimsPrincipal user,
            INodeTaskCoordinator coordinator,
            CancellationToken ct) =>
        {
            var nodeId = GetAuthenticatedNodeId(user);
            await coordinator.CompleteRemoteRenderAttemptAsync(nodeId, attemptId, request, ct);
            return Results.Ok(new { completed = true });
        })
        .WithSummary("Remote-Render-Attempt abschließen (idempotent)")
        .Produces(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status409Conflict);

        nodes.MapPost("/{nodeId:guid}/validations/claim", async (
            Guid nodeId,
            ClaimsPrincipal user,
            INodeTaskCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (GetAuthenticatedNodeId(user) != nodeId)
            {
                return Results.Forbid();
            }

            var claimed = await coordinator.ClaimNextRemoteValidationTaskAsync(nodeId, ct);
            return claimed is null ? Results.NoContent() : Results.Ok(claimed);
        })
        .WithSummary("Ausstehende Szenen-Validierung für einen Node reservieren (geteiltes Slot-Budget)")
        .Produces<ClaimedRemoteValidationTaskDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status204NoContent);

        nodes.MapPost("/{nodeId:guid}/validations/{validationAttemptId:guid}/heartbeat", async (
            Guid nodeId,
            Guid validationAttemptId,
            AttemptHeartbeatRequest request,
            ClaimsPrincipal user,
            INodeTaskCoordinator coordinator,
            CancellationToken ct) =>
        {
            if (GetAuthenticatedNodeId(user) != nodeId)
            {
                return Results.Forbid();
            }

            var response = await coordinator.HeartbeatValidationAttemptAsync(nodeId, validationAttemptId, request, ct);
            return Results.Ok(response);
        })
        .WithSummary("Lease-Verlängerung für aktiven Remote-Validierungs-Attempt")
        .Produces<AttemptHeartbeatResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status409Conflict);

        nodes.MapPost("/validations/{validationAttemptId:guid}/complete", async (
            Guid validationAttemptId,
            CompleteRemoteValidationRequest request,
            ClaimsPrincipal user,
            INodeTaskCoordinator coordinator,
            CancellationToken ct) =>
        {
            var nodeId = GetAuthenticatedNodeId(user);
            await coordinator.CompleteRemoteValidationAttemptAsync(nodeId, validationAttemptId, request, ct);
            return Results.Ok(new { completed = true });
        })
        .WithSummary("Remote-Validierung gefenct abschließen (idempotent)")
        .Produces(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static Guid GetAuthenticatedNodeId(ClaimsPrincipal user)
    {
        var raw = user.FindFirstValue(NodeTokenAuthenticationHandler.NodeIdClaimType);
        if (!Guid.TryParse(raw, out var nodeId) || nodeId == Guid.Empty)
        {
            throw new DomainConflictException("Node-Identität im Authentifizierungstoken fehlt.");
        }

        return nodeId;
    }
}
