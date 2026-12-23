using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RenderServer.Domain.Entities;

namespace RenderServer.Infrastructure.Persistence;

public sealed class SqlitePragmaConnectionInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ApplyPragmas(connection);
        base.ConnectionOpened(connection, eventData);
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await ApplyPragmasAsync(connection, cancellationToken);
        await base.ConnectionOpenedAsync(connection, eventData, cancellationToken);
    }

    private static string GetPragmaSql(DbConnection connection)
    {
        // EF Core's SqliteDatabaseCreator.Exists() opens a Mode=ReadOnly connection;
        // PRAGMA journal_mode=WAL requires write access and would fail with SQLite Error 8 on ReadOnly connections.
        var isReadOnly = connection.ConnectionString.Contains("Mode=ReadOnly", StringComparison.OrdinalIgnoreCase);
        return isReadOnly
            ? "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;"
            : "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
    }

    private static void ApplyPragmas(DbConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = GetPragmaSql(connection);
        cmd.ExecuteNonQuery();
    }

    private static async Task ApplyPragmasAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = GetPragmaSql(connection);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}

public sealed class RenderServerDbContext(DbContextOptions<RenderServerDbContext> options) : DbContext(options)
{
    public DbSet<RenderJob> Jobs => Set<RenderJob>();
    public DbSet<RenderTask> Tasks => Set<RenderTask>();
    public DbSet<RenderAttempt> Attempts => Set<RenderAttempt>();
    public DbSet<RenderNode> Nodes => Set<RenderNode>();
    public DbSet<LocalWorkerSettings> LocalWorkerSettings => Set<LocalWorkerSettings>();
    public DbSet<RenderValidationAttempt> ValidationAttempts => Set<RenderValidationAttempt>();
    public DbSet<JobArtifact> Artifacts => Set<JobArtifact>();
    public DbSet<JobEvent> Events => Set<JobEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<RenderJob>(entity =>
        {
            entity.ToTable("RenderJobs");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.BlenderProfileKey).HasMaxLength(100).IsRequired();
            entity.Property(e => e.BlenderVersion).HasMaxLength(100);
            entity.Property(e => e.ComputeDevice).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.ResolvedBackend).HasMaxLength(32);
            entity.Property(e => e.OutputFormat).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.ScenePackageType).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.ScenePackageRelativePath).HasMaxLength(500);
            entity.Property(e => e.ScenePackageSha256).HasMaxLength(64);
            entity.Property(e => e.BlenderVersionMatchPolicy).HasConversion<string>().HasMaxLength(32).ValueGeneratedNever();
            entity.Property(e => e.BackendConsistencyPolicy).HasConversion<string>().HasMaxLength(32).ValueGeneratedNever();
            entity.Property(e => e.StorageDirectory).HasMaxLength(260).IsRequired();
            entity.HasIndex(e => new { e.Status, e.Priority, e.QueuedAtUtc });
            entity.HasIndex(e => e.ActiveValidationAttemptId);
        });

        modelBuilder.Entity<RenderTask>(entity =>
        {
            entity.ToTable("RenderTasks");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.FrameNumbersJson).IsRequired();
            entity.HasIndex(e => new { e.JobId, e.SequenceNumber }).IsUnique();
            entity.HasIndex(e => e.Status);
            entity.HasIndex(e => e.ActiveAttemptId);

            entity.HasOne(e => e.Job)
                .WithMany(j => j.Tasks)
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RenderAttempt>(entity =>
        {
            entity.ToTable("RenderAttempts");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.BlenderVersion).HasMaxLength(100);
            entity.Property(e => e.NodeNameSnapshot).HasMaxLength(200);
            entity.Property(e => e.LogFilePath).HasMaxLength(500);
            entity.HasIndex(e => new { e.TaskId, e.StartedAtUtc });
            entity.HasIndex(e => new { e.NodeId, e.Status });
            entity.HasIndex(e => new { e.Status, e.LeaseExpiresAtUtc });

            entity.HasOne(e => e.Task)
                .WithMany(t => t.Attempts)
                .HasForeignKey(e => e.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Node)
                .WithMany(n => n.RenderAttempts)
                .HasForeignKey(e => e.NodeId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<RenderNode>(entity =>
        {
            entity.ToTable("RenderNodes");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).HasMaxLength(200).IsRequired();
            entity.Property(e => e.HostName).HasMaxLength(200).IsRequired();
            entity.Property(e => e.OperatingSystem).HasMaxLength(200).IsRequired();
            entity.Property(e => e.AgentVersion).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Connectivity).HasConversion<string>().HasMaxLength(32).ValueGeneratedNever();
            entity.Property(e => e.SchedulingMode).HasConversion<string>().HasMaxLength(32).ValueGeneratedNever();
            entity.Property(e => e.CapabilitiesJson).IsRequired();
            entity.Property(e => e.TagsJson).IsRequired();
            entity.Property(e => e.TokenId).HasMaxLength(64).IsRequired();
            entity.Property(e => e.DrainReason).HasMaxLength(500);
            entity.Property(e => e.ScheduleJson);
            entity.HasIndex(e => e.Name).IsUnique();
            entity.HasIndex(e => e.TokenId).IsUnique();
            entity.HasIndex(e => new { e.Connectivity, e.SchedulingMode });
        });

        modelBuilder.Entity<LocalWorkerSettings>(entity =>
        {
            entity.ToTable("LocalWorkerSettings");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.SchedulingMode).HasConversion<string>().HasMaxLength(32).ValueGeneratedNever();
            entity.Property(e => e.DrainReason).HasMaxLength(500);
            entity.Property(e => e.ScheduleJson);
        });

        modelBuilder.Entity<RenderValidationAttempt>(entity =>
        {
            entity.ToTable("RenderValidationAttempts");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.ScenePackageSha256).HasMaxLength(64).IsRequired();
            entity.Property(e => e.NodeNameSnapshot).HasMaxLength(200);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32).ValueGeneratedNever();
            entity.Property(e => e.DetectedBlenderVersion).HasMaxLength(100);
            entity.Property(e => e.ResolvedBackend).HasMaxLength(32);
            entity.HasIndex(e => new { e.JobId, e.StartedAtUtc });
            entity.HasIndex(e => new { e.NodeId, e.Status });
            entity.HasIndex(e => new { e.Status, e.LeaseExpiresAtUtc });

            entity.HasOne(e => e.Job)
                .WithMany(j => j.ValidationAttempts)
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Node)
                .WithMany(n => n.ValidationAttempts)
                .HasForeignKey(e => e.NodeId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<JobArtifact>(entity =>
        {
            entity.ToTable("JobArtifacts");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.FileName).HasMaxLength(260).IsRequired();
            entity.Property(e => e.RelativePath).HasMaxLength(500).IsRequired();
            entity.Property(e => e.ContentType).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Sha256).HasMaxLength(64).IsRequired();
            entity.Property(e => e.PreviewStatus).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.PreviewRelativePath).HasMaxLength(500);
            entity.Property(e => e.IntegrityStatus).HasConversion<string>().HasMaxLength(32).ValueGeneratedNever();
            entity.Property(e => e.IntegrityError).HasMaxLength(1000);
            entity.HasIndex(e => new { e.JobId, e.FrameNumber }).IsUnique();

            entity.HasOne(e => e.Job)
                .WithMany(j => j.Artifacts)
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Attempt)
                .WithMany(a => a.Artifacts)
                .HasForeignKey(e => e.AttemptId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<JobEvent>(entity =>
        {
            entity.ToTable("JobEvents");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);
            entity.HasIndex(e => new { e.JobId, e.CreatedAtUtc });

            entity.HasOne(e => e.Job)
                .WithMany(j => j.Events)
                .HasForeignKey(e => e.JobId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
