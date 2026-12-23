using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Infrastructure.Persistence;

namespace RenderServer.Web.Endpoints;

public static class HealthEndpoints
{
    public static void MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        // Public minimal status only — no internal paths, profiles, or DB details leaked
        var health = app.MapGroup("/health").WithTags("Health").AllowAnonymous();

        health.MapGet("/live", () => Results.Ok(new { status = "Healthy" }))
            .WithSummary("Liveness-Prüfung (ohne Authentifizierung)");

        health.MapGet("/ready", async (
            IDbContextFactory<RenderServerDbContext> dbFactory,
            IBlenderProfileCatalog profileCatalog,
            IOptions<MultiNodeOptions> multiNodeOptions,
            CancellationToken ct) =>
        {
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var canConnect = await db.Database.CanConnectAsync(ct);
                if (!canConnect)
                {
                    return Results.Json(new { status = "Unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                var (hasCapacity, localCount, remoteNodeCount) = await profileCatalog.GetExecutionCapacityAsync(ct);
                if (hasCapacity || !multiNodeOptions.Value.RequireExecutionCapacityForReadiness)
                {
                    return Results.Ok(new
                    {
                        status = hasCapacity ? "Healthy" : "Degraded",
                        localProfiles = localCount,
                        onlineRemoteNodes = remoteNodeCount
                    });
                }

                return Results.Json(
                    new
                    {
                        status = "Degraded",
                        localProfiles = localCount,
                        onlineRemoteNodes = remoteNodeCount
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch
            {
                return Results.Json(new { status = "Unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).WithSummary("Readiness-Prüfung (Datenbank & lokale oder Remote-Ausführungskapazität)");
    }
}
