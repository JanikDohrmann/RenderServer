using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RenderServer.Infrastructure.Persistence;

#nullable disable

namespace RenderServer.Infrastructure.Persistence.Migrations;

[DbContext(typeof(RenderServerDbContext))]
[Migration("20261218122000_AddArtifactIntegrityStatus")]
public partial class AddArtifactIntegrityStatus : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "IntegrityStatus",
            table: "JobArtifacts",
            type: "TEXT",
            maxLength: 32,
            nullable: false,
            defaultValue: "Unverified");

        migrationBuilder.AddColumn<string>(
            name: "IntegrityError",
            table: "JobArtifacts",
            type: "TEXT",
            maxLength: 1000,
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "IntegrityStatus",
            table: "JobArtifacts");

        migrationBuilder.DropColumn(
            name: "IntegrityError",
            table: "JobArtifacts");
    }
}
