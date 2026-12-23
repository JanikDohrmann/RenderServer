using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RenderServer.Infrastructure.Persistence;

#nullable disable

namespace RenderServer.Infrastructure.Persistence.Migrations;

[DbContext(typeof(RenderServerDbContext))]
[Migration("20261218114500_InitialCreate")]
public partial class InitialCreate : Migration
{
    private static readonly string[] ArtifactJobFrameCols = ["JobId", "FrameNumber"];
    private static readonly string[] EventJobCreatedCols = ["JobId", "CreatedAtUtc"];
    private static readonly string[] AttemptTaskStartedCols = ["TaskId", "StartedAtUtc"];
    private static readonly string[] JobQueueOrderCols = ["Status", "Priority", "QueuedAtUtc"];
    private static readonly string[] TaskJobSeqCols = ["JobId", "SequenceNumber"];
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "RenderJobs",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                Priority = table.Column<int>(type: "INTEGER", nullable: false),
                BlenderProfileKey = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                BlenderVersion = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                ComputeDevice = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                ResolvedBackend = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                DeviceFallbackReason = table.Column<string>(type: "TEXT", nullable: true),
                FrameStart = table.Column<int>(type: "INTEGER", nullable: false),
                FrameEnd = table.Column<int>(type: "INTEGER", nullable: false),
                FrameStep = table.Column<int>(type: "INTEGER", nullable: false),
                ChunkSize = table.Column<int>(type: "INTEGER", nullable: false),
                OutputFormat = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                ColorDepth = table.Column<int>(type: "INTEGER", nullable: false),
                RequestedOverridesJson = table.Column<string>(type: "TEXT", nullable: true),
                EffectiveSettingsJson = table.Column<string>(type: "TEXT", nullable: true),
                ExpectedWidth = table.Column<int>(type: "INTEGER", nullable: true),
                ExpectedHeight = table.Column<int>(type: "INTEGER", nullable: true),
                ScenePackageType = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                SceneEntryRelativePath = table.Column<string>(type: "TEXT", nullable: true),
                SceneCandidatesJson = table.Column<string>(type: "TEXT", nullable: true),
                StorageDirectory = table.Column<string>(type: "TEXT", maxLength: 260, nullable: false),
                UploadedBytes = table.Column<long>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                QueuedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                MissingAssetsJson = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RenderJobs", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "JobEvents",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                Reason = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_JobEvents", x => x.Id);
                table.ForeignKey(
                    name: "FK_JobEvents_RenderJobs_JobId",
                    column: x => x.JobId,
                    principalTable: "RenderJobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "RenderTasks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                SequenceNumber = table.Column<int>(type: "INTEGER", nullable: false),
                FrameNumbersJson = table.Column<string>(type: "TEXT", nullable: false),
                Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                ActiveAttemptId = table.Column<Guid>(type: "TEXT", nullable: true),
                RetryCount = table.Column<int>(type: "INTEGER", nullable: false),
                CurrentFrame = table.Column<int>(type: "INTEGER", nullable: true),
                ProgressPercent = table.Column<double>(type: "REAL", nullable: false),
                StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                ErrorMessage = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RenderTasks", x => x.Id);
                table.ForeignKey(
                    name: "FK_RenderTasks_RenderJobs_JobId",
                    column: x => x.JobId,
                    principalTable: "RenderJobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "RenderAttempts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                TaskId = table.Column<Guid>(type: "TEXT", nullable: false),
                Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                BlenderVersion = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                DeviceInfoJson = table.Column<string>(type: "TEXT", nullable: true),
                EffectiveSettingsJson = table.Column<string>(type: "TEXT", nullable: true),
                LogFilePath = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastProgressAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                EndedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                ExitCode = table.Column<int>(type: "INTEGER", nullable: true),
                ErrorMessage = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RenderAttempts", x => x.Id);
                table.ForeignKey(
                    name: "FK_RenderAttempts_RenderTasks_TaskId",
                    column: x => x.TaskId,
                    principalTable: "RenderTasks",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "JobArtifacts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                AttemptId = table.Column<Guid>(type: "TEXT", nullable: false),
                FrameNumber = table.Column<int>(type: "INTEGER", nullable: false),
                FileName = table.Column<string>(type: "TEXT", maxLength: 260, nullable: false),
                RelativePath = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                ContentType = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                SizeBytes = table.Column<long>(type: "INTEGER", nullable: false),
                Sha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Width = table.Column<int>(type: "INTEGER", nullable: false),
                Height = table.Column<int>(type: "INTEGER", nullable: false),
                PreviewStatus = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                PreviewRelativePath = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                PreviewError = table.Column<string>(type: "TEXT", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_JobArtifacts", x => x.Id);
                table.ForeignKey(
                    name: "FK_JobArtifacts_RenderAttempts_AttemptId",
                    column: x => x.AttemptId,
                    principalTable: "RenderAttempts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_JobArtifacts_RenderJobs_JobId",
                    column: x => x.JobId,
                    principalTable: "RenderJobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_JobArtifacts_AttemptId",
            table: "JobArtifacts",
            column: "AttemptId");

        migrationBuilder.CreateIndex(
            name: "IX_JobArtifacts_JobId_FrameNumber",
            table: "JobArtifacts",
            columns: ArtifactJobFrameCols,
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_JobEvents_JobId_CreatedAtUtc",
            table: "JobEvents",
            columns: EventJobCreatedCols);

        migrationBuilder.CreateIndex(
            name: "IX_RenderAttempts_TaskId_StartedAtUtc",
            table: "RenderAttempts",
            columns: AttemptTaskStartedCols);

        migrationBuilder.CreateIndex(
            name: "IX_RenderJobs_Status_Priority_QueuedAtUtc",
            table: "RenderJobs",
            columns: JobQueueOrderCols);

        migrationBuilder.CreateIndex(
            name: "IX_RenderTasks_ActiveAttemptId",
            table: "RenderTasks",
            column: "ActiveAttemptId");

        migrationBuilder.CreateIndex(
            name: "IX_RenderTasks_JobId_SequenceNumber",
            table: "RenderTasks",
            columns: TaskJobSeqCols,
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RenderTasks_Status",
            table: "RenderTasks",
            column: "Status");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "JobArtifacts");
        migrationBuilder.DropTable(name: "JobEvents");
        migrationBuilder.DropTable(name: "RenderAttempts");
        migrationBuilder.DropTable(name: "RenderTasks");
        migrationBuilder.DropTable(name: "RenderJobs");
    }
}
