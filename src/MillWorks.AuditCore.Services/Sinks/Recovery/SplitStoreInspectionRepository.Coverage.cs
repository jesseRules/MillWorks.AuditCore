using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

internal enum CoverageSet { SourceQueue, SourceReceipts, SourceLinks, DestinationEvents, DestinationLogs,
    DestinationReceipts, DestinationLinks, DestinationQueue }

internal sealed record CoverageCursor(CoverageSet Set, AuditInspectionTarget Target, string Channel, Guid Key)
{
    public override string ToString() => nameof(CoverageCursor);
}

internal sealed record CoveragePage(int Checked, int MissingReceipt, int Unscoped, int Inconsistent,
    int Misplaced, CoverageCursor? Next);

internal sealed partial class SplitStoreInspectionRepository
{
    /// <summary>Privileged, offline inspection only. Missing receipts cannot safely be assigned to
    /// a tenant. Return aggregate counts and an internal continuation, never evidence or inferred owners.
    /// Categories overlap. A missing optional link is not an error.</summary>
    internal async Task<CoveragePage> InspectCoverageAsync(CoverageSet set, AuditInspectionTarget target,
        int limit, CoverageCursor? cursor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (limit is < 1 or > OutboxStateStore.MaxBatchSize ||
            cursor != null && (cursor.Set != set || cursor.Target != target))
            throw new ArgumentException("Use a bounded continuation from the same store and evidence set.");

        var (table, key) = set switch
        {
            CoverageSet.SourceQueue or CoverageSet.DestinationQueue => ("AuditOutbox", "Id"),
            CoverageSet.DestinationEvents => ("AuditEvents", "EventId"),
            CoverageSet.DestinationLogs => ("AuditLogs", "Id"),
            CoverageSet.SourceLinks or CoverageSet.DestinationLinks => ("AuditExecutionLinks", "LogicalId"),
            CoverageSet.SourceReceipts or CoverageSet.DestinationReceipts => ("AuditEnvelopeIdentities", "LogicalId"),
            _ => throw new ArgumentOutOfRangeException(nameof(set))
        };
        var local = set is CoverageSet.SourceQueue or CoverageSet.SourceReceipts or CoverageSet.SourceLinks;
        var links = set is CoverageSet.SourceLinks or CoverageSet.DestinationLinks;
        var receipts = set is CoverageSet.SourceReceipts or CoverageSet.DestinationReceipts;
        var composite = receipts || links;
        var channel = set switch
        {
            CoverageSet.DestinationEvents => "N'event'",
            CoverageSet.DestinationLogs => "N'entity'",
            CoverageSet.SourceQueue or CoverageSet.DestinationQueue => "N'outbox'",
            _ => "p.Channel"
        };
        var identity = set switch
        {
            CoverageSet.DestinationEvents => "p.EventId",
            CoverageSet.DestinationLogs => "p.EnvelopeId",
            CoverageSet.SourceQueue or CoverageSet.DestinationQueue => "p.IdempotencyKey",
            _ => "p.LogicalId"
        };
        var after = cursor == null ? "" : composite
            ? "WHERE Channel > @channel OR (Channel = @channel AND LogicalId > @key)"
            : $"WHERE {key} > @key";
        var order = composite ? "Channel, LogicalId" : key;
        var fields = set switch
        {
            CoverageSet.SourceQueue or CoverageSet.DestinationQueue => "Id, IdempotencyKey",
            CoverageSet.DestinationEvents => "EventId, TenantId",
            CoverageSet.DestinationLogs => "Id, EnvelopeId",
            _ when links => "Channel, LogicalId, TenantId, EventId, EnvelopeId, ExecutionId, AttemptId",
            _ => "Channel, LogicalId, TenantId, Kind"
        };
        var receipt = receipts ? "p" : "r";
        var join = receipts ? "" :
            $"LEFT JOIN audit.AuditEnvelopeIdentities r ON r.Channel = {channel} AND r.LogicalId = {identity}";
        // SQL collation can equate case variants and trailing spaces. Only canonical channels count.
        var misplaced = local
            ? $"CONVERT(varbinary(32), {channel}) <> CONVERT(varbinary(32), N'outbox')"
            : $"CONVERT(varbinary(32), {channel}) NOT IN (CONVERT(varbinary(32), N'event'), CONVERT(varbinary(32), N'entity'))";
        var invalid = $"""
            {receipt}.LogicalId = @empty OR {receipt}.Kind NOT IN (0, 1)
            OR ({channel} = N'event' AND {receipt}.Kind <> 1)
            OR ({channel} = N'entity' AND {receipt}.Kind <> 0)
            """;
        if (!receipts)
            invalid += $" OR CONVERT(varbinary(32), r.Channel) <> CONVERT(varbinary(32), {channel})";
        if (links || set == CoverageSet.DestinationEvents)
            invalid += " OR p.TenantId IS NULL OR p.TenantId = @empty OR p.TenantId <> r.TenantId";
        if (links)
            invalid += """
                 OR p.ExecutionId = @empty OR p.AttemptId = @empty OR p.EnvelopeId = @empty
                 OR (r.Kind = 0 AND (p.EventId IS NOT NULL OR p.EnvelopeId <> p.LogicalId))
                 OR (r.Kind = 1 AND (p.EventId IS NULL OR p.EventId <> p.LogicalId))
                """;

        // Only closed enum selections enter the query text. Keep the visibility check and
        // principal/catalog guard in the same command as the page, including an open session.
        var db = local ? source.Database : destination.Database;
        var guard = new DeliveryTargetInterceptor(target);
        await db.OpenConnectionAsync(ct);
        try
        {
            await using var command = (SqlCommand)db.GetDbConnection().CreateCommand();
            command.Transaction = (SqlTransaction?)db.CurrentTransaction?.GetDbTransaction();
            command.CommandTimeout = db.GetCommandTimeout() ?? 30;
            command.CommandText = $"""
                IF NOT EXISTS (SELECT 1 WHERE {FullVisibility})
                    THROW 51072, 'Incomplete audit inspection visibility.', 1;
                WITH page AS (
                    SELECT TOP (@take) {fields} FROM audit.{table} {after} ORDER BY {order}
                )
                SELECT {channel}, p.{key},
                    CASE WHEN {receipt}.LogicalId IS NULL THEN 1 ELSE 0 END,
                    CASE WHEN {receipt}.LogicalId IS NOT NULL AND
                        ({receipt}.TenantId IS NULL OR {receipt}.TenantId = @empty) THEN 1 ELSE 0 END,
                    CASE WHEN {invalid} THEN 1 ELSE 0 END,
                    CASE WHEN {misplaced} THEN 1 ELSE 0 END
                FROM page p {join}
                ORDER BY {(composite ? "p.Channel, " : "")}p.{key}
                """;
            command.Parameters.Add("@take", SqlDbType.Int).Value = limit + 1;
            command.Parameters.Add("@empty", SqlDbType.UniqueIdentifier).Value = Guid.Empty;
            if (cursor != null)
            {
                command.Parameters.Add("@key", SqlDbType.UniqueIdentifier).Value = cursor.Key;
                if (composite) command.Parameters.Add("@channel", SqlDbType.NVarChar, 16).Value = cursor.Channel;
            }
            guard.Guard(command);
            await using var reader = await command.ExecuteReaderAsync(ct);
            int count = 0, missing = 0, unknown = 0, inconsistent = 0, wrong = 0;
            string lastChannel = "";
            Guid lastKey = default;
            while (await reader.ReadAsync(ct))
            {
                if (count == limit)
                    return new(count, missing, unknown, inconsistent, wrong, new(set, target, lastChannel, lastKey));
                count++;
                lastChannel = reader.GetString(0);
                lastKey = reader.GetGuid(1);
                missing += reader.GetInt32(2);
                unknown += reader.GetInt32(3);
                inconsistent += reader.GetInt32(4);
                wrong += reader.GetInt32(5);
            }
            return new(count, missing, unknown, inconsistent, wrong, null);
        }
        finally { await db.CloseConnectionAsync(); }
    }
}
