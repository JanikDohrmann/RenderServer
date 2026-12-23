using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using RenderServer.Infrastructure.Persistence;

#nullable enable

namespace RenderServer.Infrastructure.Persistence.Migrations;

[DbContext(typeof(RenderServerDbContext))]
internal sealed class RenderServerDbContextModelSnapshot : ModelSnapshot
{
    protected override void BuildModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.16");

        modelBuilder.Entity("RenderServer.Domain.Entities.JobArtifact", b =>
        {
            b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
            b.Property<Guid>("AttemptId").HasColumnType("TEXT");
            b.Property<string>("ContentType").IsRequired().HasMaxLength(100).HasColumnType("TEXT");
            b.Property<DateTime>("CreatedAtUtc").HasColumnType("TEXT");
            b.Property<string>("FileName").IsRequired().HasMaxLength(260).HasColumnType("TEXT");
            b.Property<int>("FrameNumber").HasColumnType("INTEGER");
            b.Property<int>("Height").HasColumnType("INTEGER");
            b.Property<string>("IntegrityError").HasMaxLength(1000).HasColumnType("TEXT");
            b.Property<string>("IntegrityStatus").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<Guid>("JobId").HasColumnType("TEXT");
            b.Property<string>("PreviewError").HasColumnType("TEXT");
            b.Property<string>("PreviewRelativePath").HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("PreviewStatus").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("RelativePath").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("Sha256").IsRequired().HasMaxLength(64).HasColumnType("TEXT");
            b.Property<long>("SizeBytes").HasColumnType("INTEGER");
            b.Property<int>("Width").HasColumnType("INTEGER");
            b.HasKey("Id");
            b.HasIndex("AttemptId");
            b.HasIndex("JobId", "FrameNumber").IsUnique();
            b.ToTable("JobArtifacts", (string?)null);
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.JobEvent", b =>
        {
            b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
            b.Property<DateTime>("CreatedAtUtc").HasColumnType("TEXT");
            b.Property<Guid>("JobId").HasColumnType("TEXT");
            b.Property<string>("Reason").HasColumnType("TEXT");
            b.Property<string>("Status").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("JobId", "CreatedAtUtc");
            b.ToTable("JobEvents", (string?)null);
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.LocalWorkerSettings", b =>
        {
            b.Property<int>("Id").HasColumnType("INTEGER");
            b.Property<string>("DrainReason").HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("ScheduleJson").HasColumnType("TEXT");
            b.Property<string>("SchedulingMode").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<DateTime>("UpdatedAtUtc").HasColumnType("TEXT");
            b.HasKey("Id");
            b.ToTable("LocalWorkerSettings", (string?)null);
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.RenderAttempt", b =>
        {
            b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
            b.Property<string>("BlenderVersion").IsRequired().HasMaxLength(100).HasColumnType("TEXT");
            b.Property<string>("DeviceInfoJson").HasColumnType("TEXT");
            b.Property<string>("EffectiveSettingsJson").HasColumnType("TEXT");
            b.Property<DateTime?>("EndedAtUtc").HasColumnType("TEXT");
            b.Property<string>("ErrorMessage").HasColumnType("TEXT");
            b.Property<int?>("ExitCode").HasColumnType("INTEGER");
            b.Property<DateTime?>("LastHeartbeatAtUtc").HasColumnType("TEXT");
            b.Property<DateTime?>("LastProgressAtUtc").HasColumnType("TEXT");
            b.Property<DateTime?>("LeaseExpiresAtUtc").HasColumnType("TEXT");
            b.Property<Guid>("LeaseToken").HasColumnType("TEXT");
            b.Property<string>("LogFilePath").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
            b.Property<Guid?>("NodeId").HasColumnType("TEXT");
            b.Property<string>("NodeNameSnapshot").HasMaxLength(200).HasColumnType("TEXT");
            b.Property<DateTime>("StartedAtUtc").HasColumnType("TEXT");
            b.Property<string>("Status").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<Guid>("TaskId").HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("NodeId", "Status");
            b.HasIndex("Status", "LeaseExpiresAtUtc");
            b.HasIndex("TaskId", "StartedAtUtc");
            b.ToTable("RenderAttempts", (string?)null);
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.RenderJob", b =>
        {
            b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
            b.Property<Guid?>("ActiveValidationAttemptId").HasColumnType("TEXT");
            b.Property<string>("BackendConsistencyPolicy").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("BlenderProfileKey").IsRequired().HasMaxLength(100).HasColumnType("TEXT");
            b.Property<string>("BlenderVersion").HasMaxLength(100).HasColumnType("TEXT");
            b.Property<string>("BlenderVersionMatchPolicy").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<int>("ChunkSize").HasColumnType("INTEGER");
            b.Property<int>("ColorDepth").HasColumnType("INTEGER");
            b.Property<DateTime?>("CompletedAtUtc").HasColumnType("TEXT");
            b.Property<string>("ComputeDevice").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<DateTime>("CreatedAtUtc").HasColumnType("TEXT");
            b.Property<string>("DeviceFallbackReason").HasColumnType("TEXT");
            b.Property<string>("EffectiveSettingsJson").HasColumnType("TEXT");
            b.Property<string>("ErrorMessage").HasColumnType("TEXT");
            b.Property<int?>("ExpectedHeight").HasColumnType("INTEGER");
            b.Property<int?>("ExpectedWidth").HasColumnType("INTEGER");
            b.Property<int>("FrameEnd").HasColumnType("INTEGER");
            b.Property<int>("FrameStart").HasColumnType("INTEGER");
            b.Property<int>("FrameStep").HasColumnType("INTEGER");
            b.Property<string>("MissingAssetsJson").HasColumnType("TEXT");
            b.Property<string>("Name").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("OutputFormat").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<int>("Priority").HasColumnType("INTEGER");
            b.Property<DateTime?>("QueuedAtUtc").HasColumnType("TEXT");
            b.Property<string>("RequestedOverridesJson").HasColumnType("TEXT");
            b.Property<string>("ResolvedBackend").HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("SceneCandidatesJson").HasColumnType("TEXT");
            b.Property<string>("SceneEntryRelativePath").HasColumnType("TEXT");
            b.Property<string>("ScenePackageRelativePath").HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("ScenePackageSha256").HasMaxLength(64).HasColumnType("TEXT");
            b.Property<long>("ScenePackageSizeBytes").HasColumnType("INTEGER");
            b.Property<string>("ScenePackageType").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<int>("SceneRevision").HasColumnType("INTEGER");
            b.Property<DateTime?>("StartedAtUtc").HasColumnType("TEXT");
            b.Property<string>("Status").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("StorageDirectory").IsRequired().HasMaxLength(260).HasColumnType("TEXT");
            b.Property<long>("UploadedBytes").HasColumnType("INTEGER");
            b.Property<int>("ValidationLeaseRecoveryCount").HasColumnType("INTEGER");
            b.Property<DateTime?>("ValidationQueuedAtUtc").HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("ActiveValidationAttemptId");
            b.HasIndex("Status", "Priority", "QueuedAtUtc");
            b.ToTable("RenderJobs", (string?)null);
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.RenderNode", b =>
        {
            b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
            b.Property<string>("AgentVersion").IsRequired().HasMaxLength(64).HasColumnType("TEXT");
            b.Property<string>("CapabilitiesJson").IsRequired().HasColumnType("TEXT");
            b.Property<string>("Connectivity").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("DrainReason").HasMaxLength(500).HasColumnType("TEXT");
            b.Property<string>("HostName").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<DateTime>("LastHeartbeatAtUtc").HasColumnType("TEXT");
            b.Property<int>("MaxConcurrentTasks").HasColumnType("INTEGER");
            b.Property<string>("Name").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("OperatingSystem").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
            b.Property<DateTime>("RegisteredAtUtc").HasColumnType("TEXT");
            b.Property<string>("ScheduleJson").HasColumnType("TEXT");
            b.Property<string>("SchedulingMode").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.Property<string>("TagsJson").IsRequired().HasColumnType("TEXT");
            b.Property<string>("TokenId").IsRequired().HasMaxLength(64).HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("Name").IsUnique();
            b.HasIndex("TokenId").IsUnique();
            b.HasIndex("Connectivity", "SchedulingMode");
            b.ToTable("RenderNodes", (string?)null);
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.RenderTask", b =>
        {
            b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
            b.Property<Guid?>("ActiveAttemptId").HasColumnType("TEXT");
            b.Property<DateTime?>("CompletedAtUtc").HasColumnType("TEXT");
            b.Property<int?>("CurrentFrame").HasColumnType("INTEGER");
            b.Property<string>("ErrorMessage").HasColumnType("TEXT");
            b.Property<string>("FrameNumbersJson").IsRequired().HasColumnType("TEXT");
            b.Property<Guid>("JobId").HasColumnType("TEXT");
            b.Property<int>("LeaseRecoveryCount").HasColumnType("INTEGER");
            b.Property<double>("ProgressPercent").HasColumnType("REAL");
            b.Property<int>("RetryCount").HasColumnType("INTEGER");
            b.Property<int>("SequenceNumber").HasColumnType("INTEGER");
            b.Property<DateTime?>("StartedAtUtc").HasColumnType("TEXT");
            b.Property<string>("Status").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("ActiveAttemptId");
            b.HasIndex("Status");
            b.HasIndex("JobId", "SequenceNumber").IsUnique();
            b.ToTable("RenderTasks", (string?)null);
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.RenderValidationAttempt", b =>
        {
            b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
            b.Property<string>("DetectedBlenderVersion").HasMaxLength(100).HasColumnType("TEXT");
            b.Property<string>("EffectiveSettingsJson").HasColumnType("TEXT");
            b.Property<DateTime?>("EndedAtUtc").HasColumnType("TEXT");
            b.Property<string>("ErrorMessage").HasColumnType("TEXT");
            b.Property<string>("FallbackReason").HasColumnType("TEXT");
            b.Property<Guid>("JobId").HasColumnType("TEXT");
            b.Property<DateTime?>("LastHeartbeatAtUtc").HasColumnType("TEXT");
            b.Property<DateTime?>("LeaseExpiresAtUtc").HasColumnType("TEXT");
            b.Property<Guid>("LeaseToken").HasColumnType("TEXT");
            b.Property<string>("MissingAssetsJson").HasColumnType("TEXT");
            b.Property<Guid?>("NodeId").HasColumnType("TEXT");
            b.Property<string>("NodeNameSnapshot").HasMaxLength(200).HasColumnType("TEXT");
            b.Property<string>("ResolvedBackend").HasMaxLength(32).HasColumnType("TEXT");
            b.Property<int?>("SceneHeight").HasColumnType("INTEGER");
            b.Property<string>("ScenePackageSha256").IsRequired().HasMaxLength(64).HasColumnType("TEXT");
            b.Property<int>("SceneRevision").HasColumnType("INTEGER");
            b.Property<int?>("SceneWidth").HasColumnType("INTEGER");
            b.Property<DateTime>("StartedAtUtc").HasColumnType("TEXT");
            b.Property<string>("Status").IsRequired().HasMaxLength(32).HasColumnType("TEXT");
            b.HasKey("Id");
            b.HasIndex("JobId", "StartedAtUtc");
            b.HasIndex("NodeId", "Status");
            b.HasIndex("Status", "LeaseExpiresAtUtc");
            b.ToTable("RenderValidationAttempts", (string?)null);
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.JobArtifact", b =>
        {
            b.HasOne("RenderServer.Domain.Entities.RenderAttempt", "Attempt")
                .WithMany("Artifacts")
                .HasForeignKey("AttemptId")
                .OnDelete(DeleteBehavior.Restrict)
                .IsRequired();

            b.HasOne("RenderServer.Domain.Entities.RenderJob", "Job")
                .WithMany("Artifacts")
                .HasForeignKey("JobId")
                .OnDelete(DeleteBehavior.Cascade)
                .IsRequired();
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.JobEvent", b =>
        {
            b.HasOne("RenderServer.Domain.Entities.RenderJob", "Job")
                .WithMany("Events")
                .HasForeignKey("JobId")
                .OnDelete(DeleteBehavior.Cascade)
                .IsRequired();
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.RenderAttempt", b =>
        {
            b.HasOne("RenderServer.Domain.Entities.RenderNode", "Node")
                .WithMany("RenderAttempts")
                .HasForeignKey("NodeId")
                .OnDelete(DeleteBehavior.SetNull);

            b.HasOne("RenderServer.Domain.Entities.RenderTask", "Task")
                .WithMany("Attempts")
                .HasForeignKey("TaskId")
                .OnDelete(DeleteBehavior.Cascade)
                .IsRequired();
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.RenderTask", b =>
        {
            b.HasOne("RenderServer.Domain.Entities.RenderJob", "Job")
                .WithMany("Tasks")
                .HasForeignKey("JobId")
                .OnDelete(DeleteBehavior.Cascade)
                .IsRequired();
        });

        modelBuilder.Entity("RenderServer.Domain.Entities.RenderValidationAttempt", b =>
        {
            b.HasOne("RenderServer.Domain.Entities.RenderJob", "Job")
                .WithMany("ValidationAttempts")
                .HasForeignKey("JobId")
                .OnDelete(DeleteBehavior.Cascade)
                .IsRequired();

            b.HasOne("RenderServer.Domain.Entities.RenderNode", "Node")
                .WithMany("ValidationAttempts")
                .HasForeignKey("NodeId")
                .OnDelete(DeleteBehavior.SetNull);
        });
    }
}
