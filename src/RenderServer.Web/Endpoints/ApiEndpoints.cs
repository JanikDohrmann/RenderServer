using System.IO.Pipelines;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Contracts.Events;
using RenderServer.Contracts.Jobs;
using RenderServer.Domain.Exceptions;
using RenderServer.Web.Security;

namespace RenderServer.Web.Endpoints;

public static class ApiEndpoints
{
    public static void MapRenderServerApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api")
            .RequireAuthorization(AuthPolicies.ApiKeyOnly);

        // System
        var system = api.MapGroup("/system").WithTags("System");

        system.MapGet("/blender-profiles", async (
            bool? refresh,
            IBlenderProfileCatalog profileCatalog,
            CancellationToken ct) =>
        {
            var profiles = await profileCatalog.GetAllProfilesAsync(refresh ?? false, ct);
            return Results.Ok(profiles);
        })
        .WithSummary("Verfügbare Blender-Profile (lokal und Remote-Nodes) abrufen")
        .WithDescription("Liefert alle konfigurierten lokalen sowie auf aktiven Remote-Nodes verfügbaren Blender-Profile inkl. Version und Cycles-Backends.")
        .Produces<IReadOnlyList<Contracts.System.BlenderProfileStatusDto>>(StatusCodes.Status200OK);

        system.MapGet("/nodes", async (
            INodeRegistryService nodeRegistry,
            CancellationToken ct) =>
        {
            var list = await nodeRegistry.ListNodesAsync(ct);
            return Results.Ok(list);
        })
        .WithSummary("Registrierte Render-Nodes und ihren Status inkl. Zeitplan abrufen")
        .Produces<IReadOnlyList<Contracts.Nodes.RenderNodeSummaryDto>>(StatusCodes.Status200OK);

        system.MapPut("/nodes/{nodeId:guid}/scheduling", async (
            Guid nodeId,
            [FromBody] Contracts.Nodes.UpdateNodeSchedulingRequest request,
            INodeRegistryService nodeRegistry,
            CancellationToken ct) =>
        {
            if (!Enum.TryParse<Domain.Enums.NodeSchedulingMode>(request.SchedulingMode?.Trim(), ignoreCase: true, out var mode))
            {
                throw new DomainValidationException($"Ungültiger SchedulingMode '{request.SchedulingMode}' (erlaubt: Enabled, Draining, Disabled).");
            }

            var updated = await nodeRegistry.UpdateSchedulingModeAsync(nodeId, mode, request.Reason, ct);
            return Results.Ok(updated);
        })
        .WithSummary("Scheduling-Modus eines Remote-Nodes ändern (Enabled, Draining, Disabled)")
        .Produces<Contracts.Nodes.RenderNodeSummaryDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        system.MapPut("/nodes/{nodeId:guid}/schedule", async (
            Guid nodeId,
            [FromBody] Contracts.Nodes.UpdateWorkerScheduleRequest request,
            INodeRegistryService nodeRegistry,
            CancellationToken ct) =>
        {
            var updated = await nodeRegistry.UpdateNodeScheduleAsync(nodeId, request, ct);
            return Results.Ok(updated);
        })
        .WithSummary("Render-Zeitfenster und Cutoff-Policy (SoftStop/HardStop) eines Remote-Nodes festlegen")
        .Produces<Contracts.Nodes.RenderNodeSummaryDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        system.MapGet("/local-worker", async (
            INodeRegistryService nodeRegistry,
            CancellationToken ct) =>
        {
            var status = await nodeRegistry.GetLocalWorkerStatusAsync(ct);
            return Results.Ok(status);
        })
        .WithSummary("Status, Modus und Zeitplan des lokalen Controller-Workers abrufen")
        .Produces<Contracts.Nodes.LocalWorkerStatusDto>(StatusCodes.Status200OK);

        system.MapPut("/local-worker/scheduling", async (
            [FromBody] Contracts.Nodes.UpdateNodeSchedulingRequest request,
            INodeRegistryService nodeRegistry,
            CancellationToken ct) =>
        {
            if (!Enum.TryParse<Domain.Enums.NodeSchedulingMode>(request.SchedulingMode?.Trim(), ignoreCase: true, out var mode))
            {
                throw new DomainValidationException($"Ungültiger SchedulingMode '{request.SchedulingMode}' (erlaubt: Enabled, Draining, Disabled).");
            }

            var updated = await nodeRegistry.UpdateLocalWorkerSchedulingModeAsync(mode, request.Reason, ct);
            return Results.Ok(updated);
        })
        .WithSummary("Scheduling-Modus des lokalen Controller-Workers ändern (Enabled, Draining, Disabled)")
        .Produces<Contracts.Nodes.LocalWorkerStatusDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        system.MapPut("/local-worker/schedule", async (
            [FromBody] Contracts.Nodes.UpdateWorkerScheduleRequest request,
            INodeRegistryService nodeRegistry,
            CancellationToken ct) =>
        {
            var updated = await nodeRegistry.UpdateLocalWorkerScheduleAsync(request, ct);
            return Results.Ok(updated);
        })
        .WithSummary("Render-Zeitfenster und Cutoff-Policy (SoftStop/HardStop) des lokalen Controller-Workers festlegen")
        .Produces<Contracts.Nodes.LocalWorkerStatusDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        system.MapGet("/status", async (
            bool? refresh,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var status = await jobService.GetSystemStatusAsync(refresh ?? false, ct);
            return Results.Ok(status);
        })
        .WithSummary("System- und Speicherstatus abrufen")
        .Produces<Contracts.System.SystemStatusDto>(StatusCodes.Status200OK);

        system.MapPost("/cleanup", async (IJobService jobService, CancellationToken ct) =>
        {
            var result = await jobService.RunCleanupAsync(manual: true, ct);
            return Results.Ok(result);
        })
        .WithSummary("Manuelle Retention-Bereinigung ausführen")
        .Produces<Contracts.System.CleanupResultDto>(StatusCodes.Status200OK);

        // Jobs
        var jobs = api.MapGroup("/jobs").WithTags("Jobs");

        jobs.MapPost(string.Empty, async (
            [FromBody] CreateJobRequest request,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var created = await jobService.CreateJobAsync(request, ct);
            return Results.Created($"/api/jobs/{created.Summary.Id}", created);
        })
        .WithSummary("Neuen Render-Auftrag (Draft) anlegen")
        .WithDescription("Erstellt einen neuen Render-Auftrag mit Frame-Bereich (ab 0), Format (PNG/OPEN_EXR), Cycles-Device und optionalen Overrides.")
        .Produces<JobDetailDto>(StatusCodes.Status201Created)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        jobs.MapPut("/{id:guid}/scene", async (
            Guid id,
            string? fileName,
            string? entryBlend,
            HttpContext httpContext,
            IJobService jobService,
            IOptions<StorageOptions> storageOptions,
            CancellationToken ct) =>
        {
            return await HandleSceneUploadAsync(id, fileName, entryBlend, httpContext, jobService, storageOptions.Value, ct);
        })
        .DisableAntiforgery()
        .Accepts<Stream>("application/octet-stream")
        .WithSummary(".blend- oder .zip-Szene per Stream hochladen")
        .WithDescription("Überträgt eine einzelne .blend-Datei oder ein .zip-Archiv (mit Texturen/Libraries) direkt auf Disk. Dateiname über Query `fileName` oder Header `X-File-Name`.")
        .Produces<UploadSceneResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        jobs.MapPost("/{id:guid}/enqueue", async (
            Guid id,
            [FromBody] EnqueueJobRequest? request,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var detail = await jobService.EnqueueJobAsync(id, request, ct);
            return Results.Accepted($"/api/jobs/{id}", detail);
        })
        .WithSummary("Prüflauf starten und Auftrag einreihen")
        .WithDescription("Startet den asynchronen Blender-Prüflauf (`Validating`, 202 Accepted) und reiht die erzeugten Frame-Chunks nach Erfolg ein (`Queued`).")
        .Produces<JobDetailDto>(StatusCodes.Status202Accepted)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        jobs.MapGet(string.Empty, async (
            string? status,
            string? search,
            int? page,
            int? pageSize,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var result = await jobService.GetJobsAsync(status, search, page ?? 1, pageSize ?? 25, ct);
            return Results.Ok(result);
        })
        .WithSummary("Paginierte Liste aller Aufträge abrufen")
        .Produces<PagedResult<JobSummaryDto>>(StatusCodes.Status200OK);

        jobs.MapGet("/{id:guid}", async (Guid id, IJobService jobService, CancellationToken ct) =>
        {
            var detail = await jobService.GetJobDetailAsync(id, ct);
            return Results.Ok(detail);
        })
        .WithSummary("Auftragsdetails inkl. Tasks, Events und Artefakten abrufen")
        .Produces<JobDetailDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status404NotFound);

        jobs.MapGet("/{id:guid}/events", async (
            Guid id,
            IJobService jobService,
            IRenderProgressReporter reporter,
            CancellationToken ct) =>
        {
            _ = await jobService.GetJobDetailAsync(id, ct);
            return TypedResults.ServerSentEvents(StreamJobEventsAsync(id, reporter, ct));
        })
        .WithSummary("Live-Fortschritt und Logs als Server-Sent Events (SSE)")
        .WithDescription("Streamt `status`-, `progress`-, `artifact`- und `log`-Events als `text/event-stream`.");

        jobs.MapGet("/{id:guid}/logs", async (
            Guid id,
            Guid? taskId,
            Guid? attemptId,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var logs = await jobService.GetLogsAsync(id, taskId, attemptId, ct);
            return Results.Text(logs, "text/plain; charset=utf-8");
        })
        .WithSummary("Blender-Konsolenlogs eines Auftrags abrufen")
        .Produces<string>(StatusCodes.Status200OK, "text/plain");

        jobs.MapPost("/{id:guid}/cancel", async (Guid id, IJobService jobService, CancellationToken ct) =>
        {
            var detail = await jobService.CancelJobAsync(id, "Abbruch über REST-API angefordert.", ct);
            return Results.Ok(detail);
        })
        .WithSummary("Wartenden oder laufenden Auftrag abbrechen")
        .Produces<JobDetailDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status409Conflict);

        jobs.MapPut("/{id:guid}/priority", async (
            Guid id,
            [FromBody] UpdateJobPriorityRequest request,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var detail = await jobService.UpdateJobPriorityAsync(id, request.Priority, ct);
            return Results.Ok(detail);
        })
        .WithSummary("Priorität eines Auftrags (-100 bis +100) aktualisieren")
        .WithDescription("Ändert die Priorität eines Auftrags in den Zuständen Draft, Uploading, Validating, Queued, Running oder Failed. Höhere Werte werden in der Warteschlange zuerst verarbeitet.")
        .Produces<JobDetailDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        jobs.MapPost("/{id:guid}/retry", async (
            Guid id,
            [FromBody] RetryJobRequest? request,
            IJobService jobService,
            CancellationToken ct) =>
        {
            var detail = await jobService.RetryJobAsync(id, request, ct);
            return Results.Ok(detail);
        })
        .WithSummary("Fehlgeschlagene Tasks eines Failed-Jobs erneut einreihen")
        .Produces<JobDetailDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status409Conflict);

        jobs.MapDelete("/{id:guid}", async (Guid id, IJobService jobService, CancellationToken ct) =>
        {
            await jobService.DeleteJobAsync(id, ct);
            return Results.NoContent();
        })
        .WithSummary("Entwurf oder beendeten Auftrag inkl. Dateien löschen")
        .Produces(StatusCodes.Status204NoContent)
        .ProducesProblem(StatusCodes.Status409Conflict);

        // Artifacts
        var artifacts = api.MapGroup("/jobs/{id:guid}/artifacts").WithTags("Artifacts");

        artifacts.MapGet(string.Empty, async (Guid id, IJobService jobService, CancellationToken ct) =>
        {
            var list = await jobService.GetArtifactsAsync(id, ct);
            return Results.Ok(list);
        })
        .WithSummary("Alle veröffentlichten Artefakte eines Jobs auflisten")
        .Produces<IReadOnlyList<JobArtifactDto>>(StatusCodes.Status200OK);

        artifacts.MapGet("/{artifactId:guid}", async (
            Guid id,
            Guid artifactId,
            HttpContext httpContext,
            IJobService jobService,
            CancellationToken ct) =>
        {
            return await StreamArtifactAsync(id, artifactId, preview: false, httpContext, jobService, ct);
        })
        .WithSummary("Einzelnes gerendertes Original (PNG/EXR) abrufen")
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        artifacts.MapGet("/{artifactId:guid}/preview", async (
            Guid id,
            Guid artifactId,
            HttpContext httpContext,
            IJobService jobService,
            CancellationToken ct) =>
        {
            return await StreamArtifactAsync(id, artifactId, preview: true, httpContext, jobService, ct);
        })
        .WithSummary("Verkleinerte PNG-Vorschau eines Frames abrufen")
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);

        artifacts.MapGet("/download", async (
            Guid id,
            HttpContext httpContext,
            IJobService jobService,
            CancellationToken ct) =>
        {
            await StreamArtifactsZipAsync(id, httpContext, jobService, ct);
        })
        .WithSummary("Alle gültigen Frames des Jobs als ZIP-Stream herunterladen")
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict);
    }

    internal static async Task<IResult> HandleSceneUploadAsync(
        Guid id,
        string? fileName,
        string? entryBlend,
        HttpContext httpContext,
        IJobService jobService,
        StorageOptions storageOptions,
        CancellationToken ct)
    {
        var maxBodyFeature = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBodyFeature is { IsReadOnly: false })
        {
            maxBodyFeature.MaxRequestBodySize = storageOptions.MaxUploadBytes;
        }

        if (httpContext.Request.ContentLength.HasValue &&
            httpContext.Request.ContentLength.Value > storageOptions.MaxUploadBytes)
        {
            throw new PayloadTooLargeException(
                $"Upload überschreitet das Limit von {storageOptions.MaxUploadBytes / (1024 * 1024)} MB.");
        }

        var resolvedFileName = ResolveUploadFileName(fileName, httpContext.Request);
        var response = await jobService.UploadSceneAsync(
            id,
            resolvedFileName,
            httpContext.Request.Body,
            httpContext.Request.ContentLength,
            entryBlend,
            ct);

        return Results.Ok(response);
    }

    internal static async Task<IResult> StreamArtifactAsync(
        Guid jobId,
        Guid artifactId,
        bool preview,
        HttpContext httpContext,
        IJobService jobService,
        CancellationToken ct)
    {
        var (stream, fileName, contentType, dlLock) = preview
            ? await jobService.OpenPreviewAsync(jobId, artifactId, ct)
            : await jobService.OpenArtifactAsync(jobId, artifactId, ct);

        if (dlLock is not null)
        {
            httpContext.Response.RegisterForDispose(dlLock);
        }

        var inline = contentType.Equals("image/png", StringComparison.OrdinalIgnoreCase);
        return inline
            ? Results.Stream(stream, contentType, enableRangeProcessing: true)
            : Results.Stream(stream, contentType, fileDownloadName: fileName, enableRangeProcessing: true);
    }

    internal static async Task StreamArtifactsZipAsync(
        Guid jobId,
        HttpContext httpContext,
        IJobService jobService,
        CancellationToken ct)
    {
        // Bridge ZipArchive through a bounded Pipe so Kestrel/TestHost only receives async writes
        // with backpressure and zero full-archive RAM buffering.
        // Validation errors (missing job, no artifacts, missing file on disk) are thrown BEFORE the
        // first byte is written to Response.Body so GlobalExceptionHandler returns a proper 404/409 ProblemDetails.
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 256 * 1024, resumeWriterThreshold: 128 * 1024));

        var writerTask = Task.Run(async () =>
        {
            try
            {
                await using var pipeStream = pipe.Writer.AsStream(leaveOpen: true);
                await jobService.WriteArtifactsZipAsync(jobId, pipeStream, ct);
                await pipe.Writer.CompleteAsync();
            }
            catch (Exception ex)
            {
                await pipe.Writer.CompleteAsync(ex);
            }
        }, ct);

        // Read first buffer before sending HTTP 200 ZIP headers so pre-validation exceptions propagate cleanly
        var firstRead = await pipe.Reader.ReadAsync(ct);
        if (firstRead.Buffer.Length == 0 && firstRead.IsCompleted)
        {
            await pipe.Reader.CompleteAsync();
            await writerTask;
            return;
        }

        httpContext.Response.ContentType = "application/zip";
        httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"job_{jobId:N}_frames.zip\"";

        foreach (var segment in firstRead.Buffer)
        {
            await httpContext.Response.Body.WriteAsync(segment, ct);
        }

        pipe.Reader.AdvanceTo(firstRead.Buffer.End);
        if (!firstRead.IsCompleted)
        {
            await pipe.Reader.CopyToAsync(httpContext.Response.Body, ct);
        }

        await pipe.Reader.CompleteAsync();
        await writerTask;
    }

    private static string ResolveUploadFileName(string? queryFileName, HttpRequest request)
    {
        if (!string.IsNullOrWhiteSpace(queryFileName))
        {
            return queryFileName.Trim();
        }

        if (request.Headers.TryGetValue("X-File-Name", out var headerName) && !string.IsNullOrWhiteSpace(headerName))
        {
            return Uri.UnescapeDataString(headerName.ToString().Trim());
        }

        if (request.Headers.TryGetValue("Content-Disposition", out var cdRaw) &&
            ContentDispositionHeaderValue.TryParse(cdRaw.ToString(), out var cd))
        {
            var fn = cd.FileNameStar ?? cd.FileName;
            if (!string.IsNullOrWhiteSpace(fn))
            {
                return fn.Trim('"');
            }
        }

        return request.ContentType?.Contains("zip", StringComparison.OrdinalIgnoreCase) == true
            ? "scene.zip"
            : "scene.blend";
    }

    private static async IAsyncEnumerable<SseItem<JobLiveEventDto>> StreamJobEventsAsync(
        Guid jobId,
        IRenderProgressReporter reporter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var ev in reporter.SubscribeToJobAsync(jobId, ct))
        {
            yield return new SseItem<JobLiveEventDto>(ev, ev.EventType);
        }
    }
}
