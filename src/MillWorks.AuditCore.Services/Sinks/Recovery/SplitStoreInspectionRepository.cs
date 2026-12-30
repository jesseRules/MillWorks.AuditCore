using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using MillWorks.AuditCore.EntityFramework.Data;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

internal sealed record AuditInspectionTarget(string Server, string Catalog, string Principal)
{
    public override string ToString() => nameof(AuditInspectionTarget);
}

/// <summary>
/// Read-only preflight for a quiescent, newly provisioned pair. Never use an empty
/// observation as a lease, tenant grant, or permission to move existing history.
/// </summary>
internal sealed partial class SplitStoreInspectionRepository(AuditSourceDbContext source, AuditDbContext destination)
{
    internal async Task VerifyFreshPairAsync(AuditInspectionTarget sourceCatalog, AuditInspectionTarget destinationCatalog, CancellationToken ct)
    {
        if (!destination.Database.IsSqlServer())
            throw new InvalidOperationException("Separate audit custody requires SQL Server.");

        await CheckCatalogAsync(source, sourceCatalog, ct);
        await new AuditSourceSchemaRepository(source).VerifyAsync(ct);
        await RequireEmptyAsync(source, ct);

        await CheckCatalogAsync(destination, destinationCatalog, ct);
        var history = RelationalOptionsExtension.Extract(destination.GetService<IDbContextOptions>());
        if (history.MigrationsHistoryTableSchema != "audit" || history.MigrationsHistoryTableName != "__EFMigrationsHistory" ||
            !(await destination.Database.GetAppliedMigrationsAsync(ct)).SequenceEqual(destination.Database.GetMigrations()))
            throw new InvalidOperationException("Unexpected destination migration history.");
        var inventory = await destination.Database.SqlQueryRaw<string>("""
            SELECT name AS [Value] FROM sys.tables WHERE schema_id = SCHEMA_ID(N'audit')
            """).ToListAsync(ct);
        var expected = destination.Model.GetRelationalModel().Tables.Select(t => t.Name)
            .ToHashSet(StringComparer.Ordinal);
        expected.Add("__EFMigrationsHistory");
        if (!expected.SetEquals(inventory))
            throw new InvalidOperationException("Unexpected destination audit inventory.");
        await RequireEmptyAsync(destination, ct);
    }

    private const string FullVisibility = """
            HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION') = 1
              AND NOT EXISTS (
                SELECT 1 FROM sys.security_predicates p
                JOIN sys.security_policies s ON s.object_id = p.object_id
                JOIN sys.tables t ON t.object_id = p.target_object_id
                WHERE s.is_enabled = 1 AND t.schema_id = SCHEMA_ID(N'audit'))
            """;

    private static async Task CheckCatalogAsync(DbContext db, AuditInspectionTarget expected, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expected.Server);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected.Catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected.Principal);
        var actual = await db.Database.SqlQueryRaw<AuditInspectionTarget>($"""
            SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS [Server],
                   DB_NAME() AS [Catalog], USER_NAME() AS [Principal]
            WHERE {FullVisibility}
            """).SingleOrDefaultAsync(ct);
        if (actual != expected)
            throw new InvalidOperationException("Audit inspection target mismatch or incomplete visibility.");
    }

    private static async Task RequireEmptyAsync(DbContext db, CancellationToken ct)
    {
        // Only identifiers from EF metadata enter the SQL. Probe existence once per
        // mapped table in one round trip, including receipts and recovery evidence.
        var sql = db.GetService<ISqlGenerationHelper>();
        var tables = db.Model.GetRelationalModel().Tables.ToArray();
        if (tables.Length == 0 || tables.Any(t => t.Schema != "audit"))
            throw new InvalidOperationException("Unexpected audit schema.");
        var probes = tables.Select(t => $"EXISTS (SELECT 1 FROM {sql.DelimitIdentifier(t.Name, t.Schema)})");
        var query = "SELECT CASE WHEN " + string.Join(" OR ", probes) + " THEN 1 ELSE 0 END AS [Value]";
        if (await db.Database.SqlQueryRaw<int>(query).SingleAsync(ct) != 0)
            throw new InvalidOperationException("Populated audit stores require explicit reconciliation.");
    }
}
