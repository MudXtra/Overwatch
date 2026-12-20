using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CameraSecurityDashboard.Infrastructure.Persistence.Migrations;

[DbContext(typeof(DashboardDbContext))]
[Migration("20260831000200_BrowserContractCorrection")]
public sealed class BrowserContractCorrection : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE Snapshots ADD COLUMN IncidentId TEXT NULL;
            CREATE INDEX IX_Snapshots_IncidentId_CapturedAt ON Snapshots (IncidentId, CapturedAt);
            ALTER TABLE PushSubscriptions ADD COLUMN LastDeliveryResult TEXT NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP INDEX IX_Snapshots_IncidentId_CapturedAt;
            ALTER TABLE PushSubscriptions DROP COLUMN LastDeliveryResult;
            ALTER TABLE Snapshots DROP COLUMN IncidentId;
            """);
    }
}
