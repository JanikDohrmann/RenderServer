using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using RenderServer.Application.Abstractions;
using RenderServer.Infrastructure;
using RenderServer.Infrastructure.Persistence;
using RenderServer.Web.Components;
using RenderServer.Web.Endpoints;
using RenderServer.Web.Security;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseWindowsService(options => options.ServiceName = "BlenderRenderServer");

var registerWorkers = !builder.Configuration.GetValue("RenderServer:DisableBackgroundWorkers", false);
builder.Services.AddRenderServerInfrastructure(builder.Configuration, registerWorkers);

// Persist Data Protection keys outside the job storage directory
var dpKeysPath = Path.GetFullPath(
    builder.Configuration.GetValue<string>("Security:DataProtectionKeysPath") ?? "secrets\\dp-keys");
Directory.CreateDirectory(dpKeysPath);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(dpKeysPath))
    .SetApplicationName("RenderServer");

builder.Services.AddSingleton<LoginRateLimiter>();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info = new OpenApiInfo
        {
            Title = "Blender RenderServer API",
            Version = "v1",
            Description = """
                Frei zugängliche OpenAPI-Dokumentation für den .NET 10 Blender RenderServer (Cycles).

                **Authentifizierung:** Alle Endpunkte unter `/api/**` erwarten einen gültigen API-Key im Header `X-Api-Key`.
                **Typischer Ablauf:**
                1. `POST /api/jobs` – Auftrag als Entwurf (`Draft`) anlegen
                2. `PUT /api/jobs/{id}/scene` – `.blend`- oder `.zip`-Szene per HTTP-Stream hochladen
                3. `POST /api/jobs/{id}/enqueue` – Asynchronen Prüflauf starten (`202 Accepted`) und in die Queue einreihen
                4. `GET /api/jobs/{id}/events` – Live-Fortschritt & Logs per Server-Sent Events (SSE) verfolgen
                5. `GET /api/jobs/{id}/artifacts/download` – Alle fertigen Frames als ZIP herunterladen
                """
        };

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["ApiKey"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Header,
            Name = ApiKeyAuthenticationHandler.HeaderName,
            Description = "Client-API-Key im Header `X-Api-Key` übergeben (erstellbar über Dashboard oder `--create-api-key`)."
        };
        document.Components.SecuritySchemes["NodeToken"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Header,
            Name = NodeTokenAuthenticationHandler.HeaderName,
            Description = "Node-Token im Header `X-Node-Token` für `/api/nodes/**` (erstellbar über `/nodes` oder `--create-node-token`)."
        };

        return Task.CompletedTask;
    });

    options.AddOperationTransformer((operation, context, _) =>
    {
        var relPath = context.Description.RelativePath;
        if (relPath?.StartsWith("api/nodes", StringComparison.OrdinalIgnoreCase) == true)
        {
            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference("NodeToken")] = []
            });
        }
        else if (relPath?.StartsWith("api/", StringComparison.OrdinalIgnoreCase) == true)
        {
            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference("ApiKey")] = []
            });
        }

        return Task.CompletedTask;
    });
});

var requireHttps = builder.Configuration.GetValue("Security:RequireHttps", true);
var httpsPort = builder.Configuration.GetValue<int?>("Security:HttpsPort");
var cookieSecurePolicy = requireHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;

if (requireHttps)
{
    builder.Services.AddHttpsRedirection(options =>
    {
        options.RedirectStatusCode = StatusCodes.Status307TemporaryRedirect;
        if (httpsPort.HasValue)
        {
            options.HttpsPort = httpsPort.Value;
        }
    });
}

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = AuthSchemes.DashboardCookie;
        options.DefaultChallengeScheme = AuthSchemes.DashboardCookie;
    })
    .AddCookie(AuthSchemes.DashboardCookie, options =>
    {
        options.Cookie.Name = "RenderServer.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = cookieSecurePolicy;
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/login";
        options.SlidingExpiration = true;
    })
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(AuthSchemes.ApiKey, _ => { })
    .AddScheme<AuthenticationSchemeOptions, NodeTokenAuthenticationHandler>(AuthSchemes.NodeToken, _ => { });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AuthPolicies.ApiKeyOnly, policy =>
    {
        policy.AuthenticationSchemes.Add(AuthSchemes.ApiKey);
        policy.RequireAuthenticatedUser();
    });

    options.AddPolicy(AuthPolicies.DashboardOnly, policy =>
    {
        policy.AuthenticationSchemes.Add(AuthSchemes.DashboardCookie);
        policy.RequireAuthenticatedUser();
    });

    options.AddPolicy(AuthPolicies.NodeOnly, policy =>
    {
        policy.AuthenticationSchemes.Add(AuthSchemes.NodeToken);
        policy.RequireAuthenticatedUser();
    });
});

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = cookieSecurePolicy;
});

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

// Handle administrative CLI commands (--setup-password, --create-api-key, --revoke-api-key) without starting the HTTP server
if (await TryRunAdminCliAsync(args, app.Services))
{
    return;
}

// Apply EF Core migrations safely (including verified WAL-consistent backup before any pending migration)
var backupRetention = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<RenderServer.Application.Options.MultiNodeOptions>>().Value.MigrationBackupRetentionCount;
await using (var db = await app.Services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>().CreateDbContextAsync())
{
    await DatabaseMigrationHelper.MigrateSafelyAsync(db, app.Logger, backupRetention, CancellationToken.None);
}

app.UseExceptionHandler();

if (requireHttps)
{
    app.UseHsts();
    app.Use(async (context, next) =>
    {
        if (!context.Request.IsHttps && context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
            await context.Response.WriteAsJsonAsync(new Microsoft.AspNetCore.Mvc.ProblemDetails
            {
                Status = StatusCodes.Status426UpgradeRequired,
                Title = "HTTPS erforderlich",
                Detail = "Die REST-API akzeptiert im produktiven Betrieb ausschließlich HTTPS-Anfragen."
            });
            return;
        }

        await next();
    });
    app.UseHttpsRedirection();
}

app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

// Freely accessible OpenAPI JSON & interactive Scalar API documentation (no login required)
app.MapOpenApi("/openapi/{documentName}.json").AllowAnonymous();
app.MapScalarApiReference("/docs", options =>
{
    options.WithTitle("Blender RenderServer – API-Dokumentation")
        .WithTheme(ScalarTheme.DeepSpace)
        .WithDefaultHttpClient(ScalarTarget.Shell, ScalarClient.Curl);
}).AllowAnonymous();
app.MapGet("/swagger", () => Results.Redirect("/docs"))
    .AllowAnonymous()
    .ExcludeFromDescription();

app.MapHealthEndpoints();
app.MapDashboardEndpoints();
app.MapRenderServerApi();
app.MapNodeEndpoints();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

static async Task<bool> TryRunAdminCliAsync(string[] cliArgs, IServiceProvider services)
{
    if (cliArgs.Length == 0)
    {
        return false;
    }

    var secretStore = services.GetRequiredService<ISecretStore>();

    if (cliArgs[0].Equals("--setup-password", StringComparison.OrdinalIgnoreCase))
    {
        var pw = cliArgs.Length >= 2 ? cliArgs[1] : null;
        if (string.IsNullOrWhiteSpace(pw))
        {
            Console.Error.WriteLine("Verwendung: --setup-password <Mindestens8Zeichen>");
            Environment.ExitCode = 1;
            return true;
        }

        await secretStore.SetDashboardPasswordAsync(pw);
        Console.WriteLine("Dashboard-Passwort erfolgreich als PBKDF2-Hash gespeichert.");
        return true;
    }

    if (cliArgs[0].Equals("--create-api-key", StringComparison.OrdinalIgnoreCase))
    {
        var clientName = cliArgs.Length >= 2 ? cliArgs[1] : "Client";
        var (keyId, plaintext) = await secretStore.CreateApiKeyAsync(clientName);
        Console.WriteLine($"API-Key erstellt (Client: {clientName}, KeyId: {keyId}):");
        Console.WriteLine(plaintext);
        Console.WriteLine("Hinweis: Dieser Schlüssel wird nur einmal angezeigt.");
        return true;
    }

    if (cliArgs[0].Equals("--revoke-api-key", StringComparison.OrdinalIgnoreCase))
    {
        if (cliArgs.Length < 2)
        {
            Console.Error.WriteLine("Verwendung: --revoke-api-key <KeyId>");
            Environment.ExitCode = 1;
            return true;
        }

        var ok = await secretStore.RevokeApiKeyAsync(cliArgs[1]);
        Console.WriteLine(ok ? $"API-Key '{cliArgs[1]}' widerrufen." : $"API-Key '{cliArgs[1]}' nicht gefunden.");
        return true;
    }

    if (cliArgs[0].Equals("--setup-blender-account-password", StringComparison.OrdinalIgnoreCase))
    {
        if (cliArgs.Length < 2 || string.IsNullOrEmpty(cliArgs[1]))
        {
            Console.Error.WriteLine("Verwendung: --setup-blender-account-password <Passwort> [--machine-scope]");
            Environment.ExitCode = 1;
            return true;
        }

        var useMachineScope = cliArgs.Skip(2).Any(a => a.Equals("--machine-scope", StringComparison.OrdinalIgnoreCase));
        await secretStore.SetBlenderExecutionPasswordAsync(cliArgs[1], useMachineScope);
        Console.WriteLine(useMachineScope
            ? "Passwort für das dedizierte Blender-Ausführungskonto mit DPAPI (LocalMachine-Scope) gespeichert. Bitte NTFS-ACLs auf secrets\\auth.json streng auf Dienstkonto & Administratoren beschränken."
            : "Passwort für das dedizierte Blender-Ausführungskonto mit DPAPI (CurrentUser-Scope) gespeichert.");
        return true;
    }

    if (cliArgs[0].Equals("--clear-blender-account-password", StringComparison.OrdinalIgnoreCase))
    {
        await secretStore.ClearBlenderExecutionPasswordAsync();
        Console.WriteLine("Gespeichertes Passwort für das Blender-Ausführungskonto entfernt.");
        return true;
    }

    if (cliArgs[0].Equals("--create-node-token", StringComparison.OrdinalIgnoreCase))
    {
        if (cliArgs.Length < 2 || string.IsNullOrWhiteSpace(cliArgs[1]))
        {
            Console.Error.WriteLine("Verwendung: --create-node-token <NodeName> [MaxSlots]");
            Environment.ExitCode = 1;
            return true;
        }

        var slots = cliArgs.Length >= 3 && int.TryParse(cliArgs[2], out var parsedSlots) ? parsedSlots : 1;
        await using (var db = await services.GetRequiredService<IDbContextFactory<RenderServerDbContext>>().CreateDbContextAsync())
        {
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("AdminCli");
            await DatabaseMigrationHelper.MigrateSafelyAsync(db, logger);
        }

        var registry = services.GetRequiredService<INodeRegistryService>();
        var created = await registry.CreateNodeTokenAsync(cliArgs[1], slots);
        Console.WriteLine($"Node-Token erstellt (Node: {created.NodeName}, NodeId: {created.NodeId}, TokenId: {created.TokenId}):");
        Console.WriteLine(created.PlaintextToken);
        Console.WriteLine("Hinweis: Dieses Token wird nur einmal angezeigt.");
        return true;
    }

    if (cliArgs[0].Equals("--revoke-node-token", StringComparison.OrdinalIgnoreCase))
    {
        if (cliArgs.Length < 2)
        {
            Console.Error.WriteLine("Verwendung: --revoke-node-token <TokenId>");
            Environment.ExitCode = 1;
            return true;
        }

        var ok = await secretStore.RevokeNodeTokenAsync(cliArgs[1]);
        Console.WriteLine(ok ? $"Node-Token '{cliArgs[1]}' widerrufen." : $"Node-Token '{cliArgs[1]}' nicht gefunden.");
        return true;
    }

    return false;
}

public partial class Program;
