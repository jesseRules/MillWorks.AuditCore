using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MillWorks.AuditCore.Abstractions.Exceptions;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.Services.Sinks.Identity;

namespace MillWorks.AuditCore.Services.Sinks;

internal sealed partial class AuditOutboxWriter
{
    private async Task<int> WriteViaRawSqlAsync(DbContext db,
        IReadOnlyList<(string envelopeJson, int envelopeVersion, Guid idempotencyKey)> rows, CancellationToken ct)
    {
        if (!db.Database.IsSqlServer())
            throw new AuditOutboxAtomicityException("The unmapped outbox path requires SQL Server; map the outbox and identity entities for other providers.");
        var transaction = db.Database.CurrentTransaction!;
        if (!transaction.SupportsSavepoints)
            throw new AuditOutboxAtomicityException("The unmapped outbox identity protocol requires transaction savepoints; disable MARS or map the outbox and identity entities.");
        // SQL Server limits transaction/savepoint identifiers to 32 characters.
        var savepoint = "AI" + Guid.NewGuid().ToString("N")[..30];
        await transaction.CreateSavepointAsync(savepoint, ct);
        try
        {
            var count = 0;
            // Preserve the first original envelope for each logical identity.
            var unique = rows.DistinctBy(r => r.idempotencyKey).ToArray();
            foreach (var chunk in unique.Chunk(128))
                count += await WriteIdentityChunkAsync(db, chunk, ct);
            return count;
        }
        catch (Exception original)
        {
            try { await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None); }
            catch (Exception cleanup) { original.Data["AuditIdentityRollbackFailure"] = cleanup; }
            throw;
        }
    }

    private async Task<int> WriteIdentityChunkAsync(DbContext db,
        IReadOnlyList<(string envelopeJson, int envelopeVersion, Guid idempotencyKey)> rows, CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandTimeout = db.Database.GetCommandTimeout() ?? 30;
        var values = new List<string>();
        List<EntityFramework.Entities.AuditExecutionLinkEntity>? origins = null;
        foreach (var (json, version, id) in rows.OrderBy(r => r.idempotencyKey))
        {
            var envelope = Recovery.QueuedEnvelopeValidator.Read(json, version);
            if (envelope.Execution != null)
                (origins ??= []).Add(ExecutionLinkStaging.Create("outbox", envelope, default));
            object?[] fields = [Guid.NewGuid(), json, version, id, (int)envelope.Kind,
                envelope.GovernanceIdentity?.TenantId, AuditEnvelopeContent.Version, AuditEnvelopeContent.Fingerprint(envelope)];
            var names = new List<string>();
            foreach (var value in fields)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = "@p" + command.Parameters.Count;
                parameter.Value = value ?? DBNull.Value;
                if (value is null) parameter.DbType = System.Data.DbType.Guid;
                command.Parameters.Add(parameter);
                names.Add(parameter.ParameterName);
            }
            values.Add("(" + string.Join(",", names) + ")");
        }
        // Pass only validated typed metadata. No extra round trip or reference to the
        // optional table on the unbound path. OUTPUT restricts staging to new receipts.
        if (origins != null)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@origins";
            parameter.DbType = System.Data.DbType.String;
            parameter.Size = -1;
            parameter.Value = System.Text.Json.JsonSerializer.Serialize(origins);
            command.Parameters.Add(parameter);
        }

        // Empty-store plans can scan the outbox once per incoming key. Limit
        // the measured workaround to small chunks. Larger sets can benefit
        // from scans and hash joins, especially on replay.
        var smallBatch = rows.Count <= 8;
        var seek = smallBatch ? ",FORCESEEK" : "";
        var order = smallBatch ? "OPTION (FORCE ORDER)" : "";
        command.CommandText = $"""
            SET NOCOUNT ON;
            DECLARE @input TABLE (RowId uniqueidentifier, Json nvarchar(max), Version int,
                LogicalId uniqueidentifier PRIMARY KEY, Kind int, TenantId uniqueidentifier NULL,
                ContentVersion int, Fingerprint nvarchar(64));
            INSERT INTO @input VALUES {string.Join(",", values)};
            DECLARE @bad TABLE (Status int, LogicalId uniqueidentifier);
            INSERT INTO @bad
            SELECT CASE WHEN r.ContentVersion <> i.ContentVersion OR o.Id IS NULL THEN 2 ELSE 1 END, i.LogicalId
            FROM @input i
            JOIN [{_schema}].[AuditEnvelopeIdentities] r WITH (UPDLOCK,HOLDLOCK)
                ON r.Channel = N'outbox' AND r.LogicalId = i.LogicalId
            LEFT JOIN [{_schema}].[AuditOutbox] o WITH (UPDLOCK,HOLDLOCK{seek}) ON o.IdempotencyKey = i.LogicalId
            WHERE r.ContentVersion <> i.ContentVersion OR o.Id IS NULL OR r.Kind <> i.Kind
                OR (r.TenantId <> i.TenantId OR (r.TenantId IS NULL AND i.TenantId IS NOT NULL)
                    OR (r.TenantId IS NOT NULL AND i.TenantId IS NULL))
                OR r.Fingerprint COLLATE Latin1_General_100_BIN2 <> i.Fingerprint COLLATE Latin1_General_100_BIN2
            {order};
            INSERT INTO @bad
            SELECT 2, i.LogicalId FROM @input i
            JOIN [{_schema}].[AuditOutbox] o WITH (UPDLOCK,HOLDLOCK{seek}) ON o.IdempotencyKey = i.LogicalId
            WHERE NOT EXISTS (SELECT 1 FROM [{_schema}].[AuditEnvelopeIdentities] r WITH (UPDLOCK,HOLDLOCK)
                WHERE r.Channel = N'outbox' AND r.LogicalId = i.LogicalId);
            {(origins == null ? "" : ValidateOriginsSql(smallBatch))}
            IF EXISTS (SELECT 1 FROM @bad)
                SELECT Status, LogicalId, 0 AS Inserted FROM @bad;
            ELSE
            BEGIN
                INSERT INTO [{_schema}].[AuditEnvelopeIdentities]
                    (Channel, LogicalId, Kind, TenantId, ContentVersion, Fingerprint, AcceptedAt)
                {(origins == null ? "" : "OUTPUT inserted.LogicalId, inserted.AcceptedAt INTO @fresh")}
                SELECT N'outbox', i.LogicalId, i.Kind, i.TenantId, i.ContentVersion, i.Fingerprint, SYSDATETIMEOFFSET()
                FROM @input i WHERE NOT EXISTS (
                    SELECT 1 FROM [{_schema}].[AuditEnvelopeIdentities] r WITH (UPDLOCK,HOLDLOCK)
                    WHERE r.Channel = N'outbox' AND r.LogicalId = i.LogicalId);
                {(origins == null ? "" : InsertOriginsSql())}
                INSERT INTO [{_schema}].[AuditOutbox]
                    (Id, EnvelopeJson, EnvelopeVersion, Status, CreatedAt, AttemptCount, IdempotencyKey)
                SELECT RowId, Json, Version, 0, SYSDATETIMEOFFSET(), 0, LogicalId FROM @input i
                WHERE NOT EXISTS (SELECT 1 FROM [{_schema}].[AuditOutbox] o WITH (UPDLOCK,HOLDLOCK{seek})
                    WHERE o.IdempotencyKey = i.LogicalId);
                SELECT 0 AS Status, CAST(NULL AS uniqueidentifier) AS LogicalId, @@ROWCOUNT AS Inserted;
            END
            """;
        placement?.Producer.GuardRaw(command);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var conflicts = new List<Guid>();
        var unverified = new List<Guid>();
        var inserted = 0;
        while (await reader.ReadAsync(ct))
        {
            var status = reader.GetInt32(0);
            if (status == 0) inserted = reader.GetInt32(2);
            else if (status == 1) conflicts.Add(reader.GetGuid(1));
            else unverified.Add(reader.GetGuid(1));
        }
        if (conflicts.Count > 0) throw new AuditIdentityConflictException(conflicts);
        if (unverified.Count > 0) throw new AuditIdentityConflictException(unverified, unverified: true);
        return inserted;
    }

    // Only the disposable storage experiment opts in. No runtime configuration
    // or schema probing. The deployed EF model and migrations still use text.
    internal bool CompactOriginIds { get; init; }

    // ExecutionLinkStaging supplies canonical W3C hex or null. Decode once at
    // the JSON boundary so both replay and insertion use identical typed values.
    private const string CompactStage = """
        DECLARE @links TABLE (LogicalId uniqueidentifier PRIMARY KEY, EnvelopeId uniqueidentifier,
            EventId uniqueidentifier, ExecutionId uniqueidentifier, AttemptId uniqueidentifier,
            OperationKey nvarchar(128), TraceId binary(16), ServerSpanId binary(8), TraceFlags tinyint);
        INSERT @links
        SELECT LogicalId, EnvelopeId, EventId, ExecutionId, AttemptId, OperationKey,
               CONVERT(binary(16), TraceId, 2), CONVERT(binary(8), ServerSpanId, 2), TraceFlags
        FROM OPENJSON(@origins) WITH (
            LogicalId uniqueidentifier, EnvelopeId uniqueidentifier, EventId uniqueidentifier,
            ExecutionId uniqueidentifier, AttemptId uniqueidentifier, OperationKey nvarchar(128),
            TraceId varchar(32), ServerSpanId varchar(16), TraceFlags tinyint);
        """;

    private const string TextStage = """
        DECLARE @links TABLE (LogicalId uniqueidentifier PRIMARY KEY, EnvelopeId uniqueidentifier,
            EventId uniqueidentifier, ExecutionId uniqueidentifier, AttemptId uniqueidentifier,
            OperationKey nvarchar(128), TraceId nvarchar(32), ServerSpanId nvarchar(16), TraceFlags tinyint);
        INSERT @links SELECT * FROM OPENJSON(@origins) WITH (
            LogicalId uniqueidentifier, EnvelopeId uniqueidentifier, EventId uniqueidentifier,
            ExecutionId uniqueidentifier, AttemptId uniqueidentifier, OperationKey nvarchar(128),
            TraceId nvarchar(32), ServerSpanId nvarchar(16), TraceFlags tinyint);
        """;

    private const string CompactMismatch = """
        OR EXISTS (SELECT s.TraceId, s.ServerSpanId, s.TraceFlags
                   EXCEPT SELECT l.TraceId, l.ServerSpanId, l.TraceFlags)
        """;

    private const string TextMismatch = """
        OR ISNULL(s.TraceId,N'') <> ISNULL(l.TraceId,N'')
           OR ISNULL(s.ServerSpanId,N'') <> ISNULL(l.ServerSpanId,N'')
           OR ISNULL(s.TraceFlags,255) <> ISNULL(l.TraceFlags,255)
        """;

    private string ValidateOriginsSql(bool smallBatch) => $"""
        DECLARE @fresh TABLE (LogicalId uniqueidentifier PRIMARY KEY, AcceptedAt datetimeoffset);
        {(CompactOriginIds ? CompactStage : TextStage)}
        INSERT @bad SELECT 1, l.LogicalId FROM @links l
        JOIN @input i ON i.LogicalId = l.LogicalId
        JOIN [{_schema}].[AuditExecutionLinks] s ON s.Channel = N'outbox' AND s.LogicalId = l.LogicalId
        WHERE s.TenantId <> i.TenantId OR s.ExecutionId <> l.ExecutionId OR s.AttemptId <> l.AttemptId
           OR s.OperationKey COLLATE Latin1_General_100_BIN2 <> l.OperationKey COLLATE Latin1_General_100_BIN2
           {(CompactOriginIds ? CompactMismatch : TextMismatch)}
        {(smallBatch ? "OPTION (FORCE ORDER)" : "")};
        """;

    private string InsertOriginsSql() => $"""
        INSERT [{_schema}].[AuditExecutionLinks]
            (Channel, LogicalId, TenantId, EnvelopeId, EventId, ExecutionId, AttemptId,
             OperationKey, TraceId, ServerSpanId, TraceFlags, AcceptedAt)
        SELECT N'outbox', f.LogicalId, i.TenantId, l.EnvelopeId, l.EventId, l.ExecutionId,
               l.AttemptId, l.OperationKey, l.TraceId, l.ServerSpanId, l.TraceFlags, f.AcceptedAt
        FROM @fresh f JOIN @links l ON l.LogicalId = f.LogicalId
        JOIN @input i ON i.LogicalId = f.LogicalId;
        """;
}
