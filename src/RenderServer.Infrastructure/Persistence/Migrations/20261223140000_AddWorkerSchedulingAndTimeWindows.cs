using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RenderServer.Infrastructure.Persistence;

#nullable disable

namespace RenderServer.Infrastructure.Persistence.Migrations;

[DbContext(typeof(RenderServerDbContext))]
[Migration("20261223140000_AddWorkerSchedulingAndTimeWindows")]
public partial class AddWorkerSchedulingAndTimeWindows : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ScheduleJson",
            table: "RenderNodes",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "LocalWorkerSettings",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false),
                SchedulingMode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                DrainReason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                ScheduleJson = table.Column<string>(type: "TEXT", nullable: true),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_LocalWorkerSettings", x => x.Id);
            });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "LocalWorkerSettings");

        migrationBuilder.DropColumn(
            name: "ScheduleJson",
            table: "RenderNodes");
    }
}
