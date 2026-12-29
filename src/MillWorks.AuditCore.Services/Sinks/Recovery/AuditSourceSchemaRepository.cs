using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.EntityFramework.Data;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

/// <summary>Provision a fresh, explicitly selected business database. Never stamp or adopt existing tables.</summary>
internal sealed class AuditSourceSchemaRepository(AuditSourceDbContext source)
{
    public async Task EnsureProvisionedAsync(CancellationToken ct)
    {
        var inventory = await source.Database.SqlQueryRaw<string>("""
            SELECT t.name AS [Value] FROM sys.tables t WHERE t.schema_id = SCHEMA_ID(N'audit')
            UNION ALL SELECT N'#incomplete' WHERE ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION'), 0) <> 1
            """).ToListAsync(ct);
        if (inventory.Count > 0)
        {
            var expected = source.Model.GetEntityTypes().Select(x => x.GetTableName()!)
                .Append(AuditSourceDbContext.HistoryTable).ToHashSet(StringComparer.Ordinal);
            if (!expected.SetEquals(inventory) ||
                !(await source.Database.GetAppliedMigrationsAsync(ct)).SequenceEqual(source.Database.GetMigrations()))
                throw new InvalidOperationException("Existing audit custody requires explicit reconciliation.");
        }
        else
        {
            await source.Database.MigrateAsync(ct);
        }

        var guards = await source.Database.SqlQueryRaw<int>("""
            SELECT COUNT(*) AS [Value] FROM sys.check_constraints c
            WHERE c.is_disabled = 0 AND c.is_not_trusted = 0 AND (
                (c.parent_object_id = OBJECT_ID(N'audit.AuditEnvelopeIdentities') AND c.name = N'CK_AuditEnvelopeIdentities_SourceChannel') OR
                (c.parent_object_id = OBJECT_ID(N'audit.AuditExecutionLinks') AND c.name = N'CK_AuditExecutionLinks_SourceChannel'))
            UNION ALL
            SELECT COUNT(*) FROM sys.indexes i
            WHERE i.object_id = OBJECT_ID(N'audit.AuditOutbox') AND i.name = N'UX_AuditOutbox_IdempotencyKey'
                AND i.is_unique = 1 AND i.is_disabled = 0 AND i.has_filter = 0
                AND INDEX_COL(N'audit.AuditOutbox', i.index_id, 1) = N'IdempotencyKey'
                AND INDEX_COL(N'audit.AuditOutbox', i.index_id, 2) IS NULL
            """).ToListAsync(ct);
        if (guards.Count != 2 || !guards.Contains(2) || !guards.Contains(1))
            throw new InvalidOperationException("Source channel or idempotency enforcement is missing.");
    }
}
