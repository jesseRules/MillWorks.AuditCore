using Microsoft.EntityFrameworkCore.Design;

namespace MillWorks.AuditCore.EntityFramework.Data;

/// <summary>Separate design-time entry point. Never inherits the shared audit connection.</summary>
public sealed class AuditSourceDesignTimeFactory : IDesignTimeDbContextFactory<AuditSourceDbContext>
{
    public AuditSourceDbContext CreateDbContext(string[] args) =>
        new(AuditSourceDbContext.SqlServerOptions(Environment.GetEnvironmentVariable("AUDIT_SOURCE_MIGRATION_CONNECTION_STRING")
            ?? "Server=(localdb)\\mssqllocaldb;Database=AuditSource_Migrations;Trusted_Connection=True"));
}
