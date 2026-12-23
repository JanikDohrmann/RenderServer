using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;
using RenderServer.Application.Services;
using RenderServer.Execution.Blender;
using RenderServer.Infrastructure.Persistence;
using RenderServer.Infrastructure.Security;
using RenderServer.Infrastructure.Services;
using RenderServer.Infrastructure.Storage;
using RenderServer.Infrastructure.Workers;

namespace RenderServer.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddRenderServerInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        bool registerBackgroundWorkers = true,
        bool? enableLocalRenderWorkerOverride = null)
    {
        services.AddOptions<BlenderOptions>()
            .Bind(configuration.GetSection(BlenderOptions.SectionName))
            .ValidateDataAnnotations();

        services.AddOptions<StorageOptions>()
            .Bind(configuration.GetSection(StorageOptions.SectionName));

        services.AddOptions<SecurityOptions>()
            .Bind(configuration.GetSection(SecurityOptions.SectionName));

        var multiNodeSection = configuration.GetSection(MultiNodeOptions.SectionName);
        var enableLocalWorker = enableLocalRenderWorkerOverride
            ?? configuration.GetValue<bool?>("RenderServer:EnableLocalRenderWorker")
            ?? multiNodeSection.GetValue<bool?>("EnableLocalRenderWorker")
            ?? true;

        services.AddOptions<MultiNodeOptions>()
            .Bind(multiNodeSection)
            .PostConfigure(opts =>
            {
                opts.EnableLocalRenderWorker = enableLocalWorker;
            })
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<SqlitePragmaConnectionInterceptor>();

        services.AddDbContextFactory<RenderServerDbContext>((sp, options) =>
        {
            var storageOpts = sp.GetRequiredService<IOptions<StorageOptions>>().Value;
            var dbPath = Path.GetFullPath(storageOpts.DatabasePath);
            var dbDir = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrEmpty(dbDir))
            {
                Directory.CreateDirectory(dbDir);
            }

            // Private cache (default) is required for lock-free concurrent readers in SQLite WAL mode
            options.UseSqlite($"Data Source={dbPath}");
            options.AddInterceptors(sp.GetRequiredService<SqlitePragmaConnectionInterceptor>());
        });

        services.AddSingleton<IRenderProgressReporter, RenderProgressReporter>();
        services.AddSingleton<IJobValidationQueue, JobValidationQueue>();
        services.AddSingleton<IJobLifecycleCoordinator, JobLifecycleCoordinator>();
        services.AddSingleton<IActiveUploadRegistry, ActiveUploadRegistry>();
        services.AddSingleton<IJobStorage, LocalJobStorage>();
        services.AddSingleton<ISecretStore, FileSecretStore>();
        services.AddSingleton<IBlenderProfileResolver, BlenderProfileResolver>();
        services.AddSingleton<IBlenderProfileCatalog, BlenderProfileCatalog>();
        services.AddSingleton<IRenderExecutor, BlenderProcessRunner>();
        services.AddSingleton<INodeRegistryService, NodeRegistryService>();

        services.AddSingleton<SqliteRenderTaskQueue>();
        services.AddSingleton<IRenderTaskQueue>(sp => sp.GetRequiredService<SqliteRenderTaskQueue>());
        services.AddSingleton<INodeTaskCoordinator>(sp => sp.GetRequiredService<SqliteRenderTaskQueue>());

        services.AddScoped<IJobService, JobService>();

        if (registerBackgroundWorkers)
        {
            // Controller core services run ALWAYS (even in Controller-Only mode without local Blender)
            services.AddHostedService<ControllerBootstrapHostedService>();
            services.AddHostedService<LeaseExpirationWorker>();
            services.AddHostedService<JobValidationWorker>();
            services.AddHostedService<RetentionCleanupWorker>();

            // Local execution worker is optional and cleanly decoupled
            if (enableLocalWorker)
            {
                services.AddHostedService<InProcessRenderWorker>();
            }
        }

        return services;
    }
}
