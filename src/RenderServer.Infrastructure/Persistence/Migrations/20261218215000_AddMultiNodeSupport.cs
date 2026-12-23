using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RenderServer.Infrastructure.Persistence;

#nullable disable

namespace RenderServer.Infrastructure.Persistence.Migrations;

[DbContext(typeof(RenderServerDbContext))]
[Migration("20261218215000_AddMultiNodeSupport")]
public partial class AddMultiNodeSupport : Migration
{
    private static readonly string[] ConnectivitySchedulingCols = ["Connectivity", "SchedulingMode"];
    private static readonly string[] NodeStatusCols = ["NodeId", "Status"];
    private static readonly string[] StatusLeaseCols = ["Status", "LeaseExpiresAtUtc"];
    private static readonly string[] JobStartedCols = ["JobId", "StartedAtUtc"];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "RenderNodes",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                HostName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                OperatingSystem = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                AgentVersion = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Connectivity = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                SchedulingMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                MaxConcurrentTasks = table.Column<int>(type: "INTEGER", nullable: false),
                CapabilitiesJson = table.Column<string>(type: "TEXT", nullable: false),
                TagsJson = table.Column<string>(type: "TEXT", nullable: false),
                TokenId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                RegisteredAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastHeartbeatAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                DrainReason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RenderNodes", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "RenderValidationAttempts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                SceneRevision = table.Column<int>(type: "INTEGER", nullable: false),
                ScenePackageSha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                NodeId = table.Column<Guid>(type: "TEXT", nullable: true),
                NodeNameSnapshot = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                LeaseToken = table.Column<Guid>(type: "TEXT", nullable: false),
                LeaseExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastHeartbeatAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                DetectedBlenderVersion = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                ResolvedBackend = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                FallbackReason = table.Column<string>(type: "TEXT", nullable: true),
                SceneWidth = table.Column<int>(type: "INTEGER", nullable: true),
                SceneHeight = table.Column<int>(type: "INTEGER", nullable: true),
                EffectiveSettingsJson = table.Column<string>(type: "TEXT", nullable: true),
                MissingAssetsJson = table.Column<string>(type: "TEXT", nullable: true),
                ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                EndedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RenderValidationAttempts", x => x.Id);
                table.ForeignKey(
                    name: "FK_RenderValidationAttempts_RenderJobs_JobId",
                    column: x => x.JobId,
                    principalTable: "RenderJobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_RenderValidationAttempts_RenderNodes_NodeId",
                    column: x => x.NodeId,
                    principalTable: "RenderNodes",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        // RenderJobs extensions
        migrationBuilder.AddColumn<int>(
            name: "SceneRevision",
            table: "RenderJobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "ScenePackageRelativePath",
            table: "RenderJobs",
            type: "TEXT",
            maxLength: 500,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ScenePackageSha256",
            table: "RenderJobs",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "ScenePackageSizeBytes",
            table: "RenderJobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);

        migrationBuilder.AddColumn<Guid>(
            name: "ActiveValidationAttemptId",
            table: "RenderJobs",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "ValidationQueuedAtUtc",
            table: "RenderJobs",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ValidationLeaseRecoveryCount",
            table: "RenderJobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "BlenderVersionMatchPolicy",
            table: "RenderJobs",
            type: "TEXT",
            maxLength: 32,
            nullable: false,
            defaultValue: "Exact");

        migrationBuilder.AddColumn<string>(
            name: "BackendConsistencyPolicy",
            table: "RenderJobs",
            type: "TEXT",
            maxLength: 32,
            nullable: false,
            defaultValue: "StrictSameBackend");

        // RenderTasks extensions
        migrationBuilder.AddColumn<int>(
            name: "LeaseRecoveryCount",
            table: "RenderTasks",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        // RenderAttempts extensions
        migrationBuilder.AddColumn<Guid>(
            name: "NodeId",
            table: "RenderAttempts",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "NodeNameSnapshot",
            table: "RenderAttempts",
            type: "TEXT",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "LeaseToken",
            table: "RenderAttempts",
            type: "TEXT",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

        migrationBuilder.AddColumn<DateTime>(
            name: "LeaseExpiresAtUtc",
            table: "RenderAttempts",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastHeartbeatAtUtc",
            table: "RenderAttempts",
            type: "TEXT",
            nullable: true);

        // Indices
        migrationBuilder.CreateIndex(
            name: "IX_RenderNodes_Name",
            table: "RenderNodes",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RenderNodes_TokenId",
            table: "RenderNodes",
            column: "TokenId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RenderNodes_Connectivity_SchedulingMode",
            table: "RenderNodes",
            columns: ConnectivitySchedulingCols);

        migrationBuilder.CreateIndex(
            name: "IX_RenderJobs_ActiveValidationAttemptId",
            table: "RenderJobs",
            column: "ActiveValidationAttemptId");

        migrationBuilder.CreateIndex(
            name: "IX_RenderAttempts_NodeId_Status",
            table: "RenderAttempts",
            columns: NodeStatusCols);

        migrationBuilder.CreateIndex(
            name: "IX_RenderAttempts_Status_LeaseExpiresAtUtc",
            table: "RenderAttempts",
            columns: StatusLeaseCols);

        migrationBuilder.CreateIndex(
            name: "IX_RenderValidationAttempts_JobId_StartedAtUtc",
            table: "RenderValidationAttempts",
            columns: JobStartedCols);

        migrationBuilder.CreateIndex(
            name: "IX_RenderValidationAttempts_NodeId_Status",
            table: "RenderValidationAttempts",
            columns: NodeStatusCols);

        migrationBuilder.CreateIndex(
            name: "IX_RenderValidationAttempts_Status_LeaseExpiresAtUtc",
            table: "RenderValidationAttempts",
            columns: StatusLeaseCols);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "RenderValidationAttempts");
        migrationBuilder.DropTable(name: "RenderNodes");

        migrationBuilder.DropIndex(name: "IX_RenderJobs_ActiveValidationAttemptId", table: "RenderJobs");
        migrationBuilder.DropIndex(name: "IX_RenderAttempts_NodeId_Status", table: "RenderAttempts");
        migrationBuilder.DropIndex(name: "IX_RenderAttempts_Status_LeaseExpiresAtUtc", table: "RenderAttempts");

        migrationBuilder.DropColumn(name: "SceneRevision", table: "RenderJobs");
        migrationBuilder.DropColumn(name: "ScenePackageRelativePath", table: "RenderJobs");
        migrationBuilder.DropColumn(name: "ScenePackageSha256", table: "RenderJobs");
        migrationBuilder.DropColumn(name: "ScenePackageSizeBytes", table: "RenderJobs");
        migrationBuilder.DropColumn(name: "ActiveValidationAttemptId", table: "RenderJobs");
        migrationBuilder.DropColumn(name: "ValidationQueuedAtUtc", table: "RenderJobs");
        migrationBuilder.DropColumn(name: "ValidationLeaseRecoveryCount", table: "RenderJobs");
        migrationBuilder.DropColumn(name: "BlenderVersionMatchPolicy", table: "RenderJobs");
        migrationBuilder.DropColumn(name: "BackendConsistencyPolicy", table: "RenderJobs");

        migrationBuilder.DropColumn(name: "LeaseRecoveryCount", table: "RenderTasks");

        migrationBuilder.DropColumn(name: "NodeId", table: "RenderAttempts");
        migrationBuilder.DropColumn(name: "NodeNameSnapshot", table: "RenderAttempts");
        migrationBuilder.DropColumn(name: "LeaseToken", table: "RenderAttempts");
        migrationBuilder.DropColumn(name: "LeaseExpiresAtUtc", table: "RenderAttempts");
        migrationBuilder.DropColumn(name: "LastHeartbeatAtUtc", table: "RenderAttempts");
    }
}
