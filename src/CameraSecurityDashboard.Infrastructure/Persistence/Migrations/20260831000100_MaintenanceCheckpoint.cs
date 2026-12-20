using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CameraSecurityDashboard.Infrastructure.Persistence.Migrations;

[DbContext(typeof(DashboardDbContext))]
[Migration("20260831000100_MaintenanceCheckpoint")]
public sealed class MaintenanceCheckpoint : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE MaintenanceCheckpoints (Id TEXT NOT NULL PRIMARY KEY, SnapshotCursor TEXT NULL);
            INSERT INTO MaintenanceCheckpoints (Id, SnapshotCursor) VALUES ('snapshot-reconciliation', NULL);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE MaintenanceCheckpoints;");
    }
}
