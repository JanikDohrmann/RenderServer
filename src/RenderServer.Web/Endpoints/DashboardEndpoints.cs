using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Web.Security;

namespace RenderServer.Web.Endpoints;

public static class DashboardEndpoints
{
    public static void MapDashboardEndpoints(this IEndpointRouteBuilder app)
    {
        var dashboard = app.MapGroup("/dashboard").ExcludeFromDescription();

        // Login / Logout (Cookie + Antiforgery + Rate Limiting)
        dashboard.MapPost("/auth/login", async (
            HttpContext httpContext,
            ISecretStore secretStore,
            LoginRateLimiter rateLimiter,
            IAntiforgery antiforgery,
            IOptions<SecurityOptions> securityOptions) =>
        {
            try
            {
                await antiforgery.ValidateRequestAsync(httpContext);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.Redirect("/login?error=antiforgery");
            }

            if (!secretStore.HasDashboardPassword())
            {
                return Results.Redirect("/login?error=not_configured");
            }

            var clientIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var (locked, _) = rateLimiter.CheckLockout(clientIp);
            if (locked)
            {
                return Results.Redirect("/login?error=locked");
            }

            var form = await httpContext.Request.ReadFormAsync();
            var password = form["password"].ToString();

            if (!secretStore.VerifyDashboardPassword(password))
            {
                rateLimiter.RecordFailure(clientIp);
                return Results.Redirect("/login?error=invalid");
            }

            rateLimiter.RecordSuccess(clientIp);

            var claims = new[]
            {
                new Claim(ClaimTypes.Name, "DashboardTeam"),
                new Claim("auth_scheme", AuthSchemes.DashboardCookie)
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, AuthSchemes.DashboardCookie));

            await httpContext.SignInAsync(
                AuthSchemes.DashboardCookie,
                principal,
                new AuthenticationProperties
                {
                    IsPersistent = true,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(Math.Max(15, securityOptions.Value.SessionTimeoutMinutes))
                });

            return Results.Redirect("/");
        });

        dashboard.MapPost("/auth/logout", async (HttpContext httpContext, IAntiforgery antiforgery) =>
        {
            try
            {
                await antiforgery.ValidateRequestAsync(httpContext);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.BadRequest();
            }

            await httpContext.SignOutAsync(AuthSchemes.DashboardCookie);
            return Results.Redirect("/login");
        }).RequireAuthorization(AuthPolicies.DashboardOnly);

        // Cookie-protected file transfer endpoints for the browser (bypasses Blazor SignalR circuit!)
        var files = dashboard.MapGroup("/jobs")
            .RequireAuthorization(AuthPolicies.DashboardOnly);

        files.MapPut("/{id:guid}/scene", async (
            Guid id,
            string? fileName,
            string? entryBlend,
            HttpContext httpContext,
            IAntiforgery antiforgery,
            IJobService jobService,
            IOptions<StorageOptions> storageOptions,
            CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(httpContext);
            return await ApiEndpoints.HandleSceneUploadAsync(id, fileName, entryBlend, httpContext, jobService, storageOptions.Value, ct);
        });

        files.MapGet("/{id:guid}/artifacts/{artifactId:guid}", async (
            Guid id,
            Guid artifactId,
            HttpContext httpContext,
            IJobService jobService,
            CancellationToken ct) =>
        {
            return await ApiEndpoints.StreamArtifactAsync(id, artifactId, preview: false, httpContext, jobService, ct);
        });

        files.MapGet("/{id:guid}/artifacts/{artifactId:guid}/preview", async (
            Guid id,
            Guid artifactId,
            HttpContext httpContext,
            IJobService jobService,
            CancellationToken ct) =>
        {
            return await ApiEndpoints.StreamArtifactAsync(id, artifactId, preview: true, httpContext, jobService, ct);
        });

        files.MapGet("/{id:guid}/artifacts/download", async (
            Guid id,
            HttpContext httpContext,
            IJobService jobService,
            CancellationToken ct) =>
        {
            await ApiEndpoints.StreamArtifactsZipAsync(id, httpContext, jobService, ct);
        });
    }
}
