using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Options;
using MillWorks.AuditCore.EntityFramework.Sinks;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Identity;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    private sealed class BatchOrigins(Dictionary<Guid, AuditExecutionContext> entries) : IAuditExecutionContextSource
    {
        public AuditExecutionContext? GetCurrent(Guid tenantId) => entries.GetValueOrDefault(tenantId);
    }

    [Test]
    public async Task CompactRawOriginsPreserveMixedBatchAndRejectChangedReplay()
    {
        await using var db = new BareContext(new DbContextOptionsBuilder<BareContext>().UseSqlServer(_connection).Options);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var accessor = new ConsumerDbContextAccessor();
        using var binding = accessor.SetCurrent(db);
        var writer = new AuditOutboxWriter(accessor, Options.Create(new EntityFrameworkOptions()),
            NullLogger<AuditOutboxWriter>.Instance) { CompactOriginIds = true };
        var traced = Event();
        var tenant = traced.GovernanceIdentity!.TenantId;
        var other = Guid.NewGuid();
        var untraced = Event() with { GovernanceIdentity = new(other) };
        var native = Event() with { GovernanceIdentity = new(Guid.NewGuid()) };
        var execution = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        AuditExecutionContext Origin(string? parent) =>
            AuditExecutionContext.TryCreate(execution, attempt, "invoice.status", parent)!;
        const string trace = "000000000000000000000000000000ab";
        const string span = "00000000000000cd";
        var original = Origin($"00-{trace}-{span}-01");
        var entries = new Dictionary<Guid, AuditExecutionContext> { [tenant] = original, [other] = Origin(null) };
        var prior = Event();
        var priorNull = Event() with { GovernanceIdentity = new(other) };
        var textWriter = new AuditOutboxWriter(accessor, Options.Create(new EntityFrameworkOptions()),
            NullLogger<AuditOutboxWriter>.Instance);
        var textSink = new TransactionalOutboxSink(textWriter, NullLogger<TransactionalOutboxSink>.Instance,
            TestAuditWriteAuthorization.Instance, new BatchOrigins(entries));
        await textSink.PublishBatchAsync([prior, priorNull]);
        // Rehearse the representation change on known-valid fixture rows only.
        // DDL and data roll back together. No committed migration is involved.
        await db.Database.ExecuteSqlRawAsync("""
            SELECT LogicalId, TenantId, Channel, TraceId, ServerSpanId, AcceptedAt
            INTO #prior FROM audit.AuditExecutionLinks;
            DROP INDEX IX_AuditExecutionLinks_TenantId_TraceId_ServerSpanId ON audit.AuditExecutionLinks;
            ALTER TABLE audit.AuditExecutionLinks DROP COLUMN TraceId, ServerSpanId;
            ALTER TABLE audit.AuditExecutionLinks ADD TraceId binary(16) NULL, ServerSpanId binary(8) NULL;
            """);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE l SET TraceId=CONVERT(binary(16), CONVERT(varchar(32), p.TraceId), 2),
                         ServerSpanId=CONVERT(binary(8), CONVERT(varchar(16), p.ServerSpanId), 2)
            FROM audit.AuditExecutionLinks l JOIN #prior p
              ON p.LogicalId=l.LogicalId AND p.Channel=l.Channel AND p.TenantId=l.TenantId;
            CREATE INDEX IX_AuditExecutionLinks_TenantId_TraceId_ServerSpanId
            ON audit.AuditExecutionLinks(TenantId, TraceId, ServerSpanId)
            WHERE TraceId IS NOT NULL AND ServerSpanId IS NOT NULL;
            """);

        var sink = new TransactionalOutboxSink(writer, NullLogger<TransactionalOutboxSink>.Instance,
            TestAuditWriteAuthorization.Instance, new BatchOrigins(entries));
        await sink.PublishBatchAsync([traced, priorNull, untraced, native, prior]);
        await sink.PublishBatchAsync([prior, native, untraced, priorNull, traced]);
        foreach (var changed in new[] { Origin(null), Origin($"00-{trace}-{span}-00"),
                     Origin($"00-{trace}-00000000000000ce-01"), Origin($"00-000000000000000000000000000000ac-{span}-01") })
        {
            Assert.That(changed, Is.Not.Null);
            entries[tenant] = changed;
            await Assert.ThrowsAsync<AuditIdentityConflictException>(() => sink.PublishAsync(traced));
        }

        // A conflict after a full 128-row chunk must undo that entire chunk.
        entries[other] = original;
        entries[tenant] = original;
        var batch = Enumerable.Range(0, 128).Select(_ => Event()).Append(untraced).ToArray();
        await Assert.ThrowsAsync<AuditIdentityConflictException>(() => sink.PublishBatchAsync(batch));
        await db.Database.ExecuteSqlAsync($"""
            IF (SELECT COUNT(*) FROM audit.AuditOutbox) <> 5
              OR (SELECT COUNT(*) FROM audit.AuditEnvelopeIdentities) <> 5
              OR (SELECT COUNT(*) FROM audit.AuditExecutionLinks) <> 4
              OR EXISTS (SELECT LogicalId, TenantId, Channel, TraceId, ServerSpanId, AcceptedAt FROM #prior
                         EXCEPT SELECT LogicalId, TenantId, Channel,
                           LOWER(CONVERT(varchar(32), TraceId, 2)), LOWER(CONVERT(varchar(16), ServerSpanId, 2)),
                           AcceptedAt FROM audit.AuditExecutionLinks)
              OR NOT EXISTS (SELECT 1 FROM audit.AuditExecutionLinks
                WHERE TenantId={tenant} AND LogicalId={traced.ExplicitEventId} AND Channel=N'outbox'
                  AND TraceId=0x000000000000000000000000000000AB AND ServerSpanId=0x00000000000000CD AND TraceFlags=1)
              OR NOT EXISTS (SELECT 1 FROM audit.AuditExecutionLinks
                WHERE TenantId={other} AND LogicalId={untraced.ExplicitEventId} AND Channel=N'outbox'
                  AND TraceId IS NULL AND ServerSpanId IS NULL AND TraceFlags IS NULL)
                THROW 51001, 'Unexpected raw compact links or partial publication', 1;
            """);
        await transaction.RollbackAsync();
        await using var check = Context();
        Assert.That(await check.AuditOutbox.CountAsync(), Is.Zero);
    }
}
