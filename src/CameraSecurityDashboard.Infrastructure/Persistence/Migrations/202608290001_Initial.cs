using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CameraSecurityDashboard.Infrastructure.Persistence.Migrations;

[DbContext(typeof(DashboardDbContext))]
[Migration("202608290001_Initial")]
public sealed class Initial : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE Configurations (Id INTEGER NOT NULL PRIMARY KEY, Revision INTEGER NOT NULL, Json TEXT NOT NULL);
            CREATE TABLE Snapshots (Id TEXT NOT NULL PRIMARY KEY, CameraId TEXT NOT NULL, CapturedAt TEXT NOT NULL, IsBaseline INTEGER NOT NULL, FileName TEXT NOT NULL);
            CREATE TABLE Incidents (Id TEXT NOT NULL PRIMARY KEY, StartedAt INTEGER NOT NULL, LastEventAt INTEGER NOT NULL, Json TEXT NOT NULL, SearchText TEXT NOT NULL);
            CREATE TABLE AuditEntries (Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, ActorId TEXT NOT NULL, IsAdministrator INTEGER NOT NULL, CloudflareIdentity TEXT NULL, ObservedSourceAddress TEXT NULL, ClientDescription TEXT NULL, InstallationId TEXT NULL, Ingress TEXT NOT NULL, Action TEXT NOT NULL, Target TEXT NOT NULL, Result TEXT NOT NULL, OccurredAt TEXT NOT NULL);
            CREATE TABLE SafetyAuditGaps (AlarmSessionId TEXT NOT NULL PRIMARY KEY, InterruptedAt TEXT NOT NULL, RecoveredAt TEXT NOT NULL, RecoveryActorId TEXT NOT NULL, OriginalActorId TEXT NULL, OriginalIngress TEXT NULL, ClaimsOriginalDelivery INTEGER NOT NULL);
            CREATE TABLE AlarmSessions (Id TEXT NOT NULL PRIMARY KEY, Phase TEXT NOT NULL, SirenIdsJson TEXT NOT NULL, UpdatedAt TEXT NOT NULL);
            CREATE TABLE AlarmCommands (Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, SessionId TEXT NOT NULL, SirenId TEXT NOT NULL, Enabled INTEGER NOT NULL, Attempt INTEGER NOT NULL, Succeeded INTEGER NOT NULL, OccurredAt TEXT NOT NULL);
            CREATE TABLE PushSubscriptions (Id TEXT NOT NULL PRIMARY KEY, OwnerId TEXT NOT NULL, InstallationId TEXT NOT NULL, InstallationName TEXT NOT NULL, EndpointFingerprint TEXT NOT NULL, ProtectedEndpoint TEXT NOT NULL, LastDeliveryAt TEXT NULL, Expired INTEGER NOT NULL);
            CREATE INDEX IX_Snapshots_CameraId_CapturedAt ON Snapshots (CameraId, CapturedAt);
            CREATE INDEX IX_Incidents_LastEventAt ON Incidents (LastEventAt);
            CREATE INDEX IX_AlarmCommands_SessionId ON AlarmCommands (SessionId);
            CREATE INDEX IX_AlarmSessions_UpdatedAt ON AlarmSessions (UpdatedAt);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TABLE PushSubscriptions;
            DROP TABLE AlarmSessions;
            DROP TABLE AlarmCommands;
            DROP TABLE AuditEntries;
            DROP TABLE SafetyAuditGaps;
            DROP TABLE Incidents;
            DROP TABLE Snapshots;
            DROP TABLE Configurations;
            """);
    }
}
