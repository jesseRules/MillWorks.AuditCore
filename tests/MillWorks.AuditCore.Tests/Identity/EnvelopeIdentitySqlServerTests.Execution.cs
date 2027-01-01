using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.Services.Sinks.Processing;
using MillWorks.AuditCore.Services.Sinks.Writers;
using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.EntityFramework.Repositories;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Sinks.Identity;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    private sealed class Producer(Guid tenant, AuditExecutionContext origin) : IAuditExecutionContextSource
    {
        public AuditExecutionContext? GetCurrent(Guid tenantId) => tenantId == tenant ? origin : null;
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExecutionOriginRollsBackAndIsStableOnReplay(bool raw)
    {
        var first = Event();
        var change = Event() with
        {
            Kind = AuditEnvelopeKind.EntityChange, ExplicitEventId = null, EventType = null
        };
        var tenant = first.GovernanceIdentity!.TenantId;
        var origin = AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status",
            "00-112233445566778899aabbccddeeff00-1122334455667788-00")!;
        var source = new Producer(tenant, origin);
        await Outbox(raw, [first, change], rollback: true, source: source);
        await using var db = Context();
        Assert.That(await db.AuditOutbox.CountAsync(), Is.Zero);
        Assert.That(await db.Set<AuditEnvelopeIdentity>().CountAsync(), Is.Zero);

        var links = db.Set<AuditExecutionLinkEntity>();
        Assert.That(await links.CountAsync(), Is.Zero);
        await Outbox(raw, [first, change], source: source);
        await Outbox(raw, [first with { EnvelopeId = Guid.NewGuid() }, change], source: source);
        var conflict = new Producer(tenant, AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status")!);
        await Assert.ThrowsAsync<AuditIdentityConflictException>(() => Outbox(raw, [first], source: conflict));
        var repo = new AuditExecutionLinkRepository(db, db);
        Assert.That(await links.CountAsync(), Is.EqualTo(2));
        Assert.That(await repo.FindAsync(Guid.NewGuid(), "outbox", first.ExplicitEventId!.Value, default), Is.Null);
        var rows = await db.AuditOutbox.AsNoTracking().ToDictionaryAsync(row => row.IdempotencyKey);
        Assert.That(rows.Count, Is.EqualTo(2));
        var receipts = await db.Set<AuditEnvelopeIdentity>().AsNoTracking().ToDictionaryAsync(row => row.LogicalId);
        Assert.That(receipts.Count, Is.EqualTo(2));
        foreach (var original in new[] { first, change })
        {
            var key = original.ExplicitEventId ?? original.EnvelopeId;
            var link = await repo.FindAsync(tenant, "outbox", key, default);
            Assert.That(link, Is.Not.Null);
            Assert.That(link!.ExecutionId, Is.EqualTo(origin.ExecutionId));
            Assert.That(link.AttemptId, Is.EqualTo(origin.AttemptId));
            Assert.That(link.EnvelopeId, Is.EqualTo(original.EnvelopeId));
            Assert.That(link.EventId, Is.EqualTo(original.ExplicitEventId));
            Assert.That(link.TraceId, Is.EqualTo("112233445566778899aabbccddeeff00"));
            Assert.That(link.ServerSpanId, Is.EqualTo("1122334455667788"));
            Assert.That(link.TraceFlags, Is.Zero);
            var row = rows[key];
            var persisted = QueuedEnvelopeValidator.Read(row.EnvelopeJson, row.EnvelopeVersion);
            Assert.That(persisted.Execution, Is.EqualTo(origin));
            Assert.That(persisted.EnvelopeId, Is.EqualTo(original.EnvelopeId));
            Assert.That(receipts[key].Fingerprint, Is.EqualTo(AuditEnvelopeContent.Fingerprint(original)));
        }
        var comparison = new CustodyReconciliation(new CustodyEvidenceRepository(db, db));
        Guid[] keys = [first.ExplicitEventId.Value, change.EnvelopeId];
        Assert.That((await comparison.CompareAsync(tenant, keys, default)).Values,
            Is.All.EqualTo(CustodyFinding.PendingWithoutReceipt));
        Assert.That((await comparison.CompareAsync(Guid.NewGuid(), keys, default)).Values,
            Is.All.EqualTo(CustodyFinding.Unverified));
        await using (var fault = await db.Database.BeginTransactionAsync())
        {
            // Synthetic faults on the disposable fixture only. Neither changes the semantic fingerprint.
            await links.Where(x => x.LogicalId == keys[0])
                .ExecuteUpdateAsync(x => x.SetProperty(l => l.OperationKey, "invoice.other"));
            await links.Where(x => x.LogicalId == keys[1])
                .ExecuteUpdateAsync(x => x.SetProperty(l => l.ServerSpanId, "1122334455667799"));
            Assert.That((await comparison.CompareAsync(tenant, keys, default)).Values,
                Is.All.EqualTo(CustodyFinding.Conflict));
            await fault.RollbackAsync();
        }
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(1);
        Assert.That(await repo.ExpireAsync(Guid.NewGuid(), "outbox", cutoff, 1, default), Is.Zero);
        Assert.That(await repo.ExpireAsync(tenant, "outbox", cutoff, 1, default), Is.EqualTo(1));
        await Outbox(raw, [first, change], source: source);
        Assert.That(await links.CountAsync(), Is.EqualTo(1));
        Assert.That((await comparison.CompareAsync(tenant, keys, default)).Values,
            Is.All.EqualTo(CustodyFinding.PendingWithoutReceipt));
        Assert.That(await db.Set<AuditEnvelopeIdentity>().CountAsync(), Is.EqualTo(2));
    }

    [Test]
    public async Task DirectPublicationWithNoSpanUsesSeparateChannel()
    {
        var first = Event();
        var tenant = first.GovernanceIdentity!.TenantId;
        var origin = AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status")!;
        var source = new Producer(tenant, origin);
        await Immediate(first, source);
        await Immediate(first, source);
        await Outbox(false, [first], source: source);
        await using var db = Context();
        var links = await db.Set<AuditExecutionLinkEntity>().AsNoTracking().ToListAsync();
        Assert.That(links.Select(x => x.Channel), Is.EquivalentTo(new[] { "event", "outbox" }));
        Assert.That(links.All(x => x.TraceId == null && x.ServerSpanId == null && x.TraceFlags == null), Is.True);
        Assert.That(await db.AuditEvents.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task RepeatedDrainAfterLostAcknowledgementCreatesNoDirectAssociation()
    {
        var change = Event() with
        {
            Kind = AuditEnvelopeKind.EntityChange, ExplicitEventId = null, EventType = null,
            EntityId = Guid.NewGuid()
        };
        var tenant = change.GovernanceIdentity!.TenantId;
        var source = new Producer(tenant, AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status")!);
        await Outbox(false, [change], source: source);
        await using var db = Context();
        var row = await db.AuditOutbox.AsNoTracking().SingleAsync();
        var claim = new ClaimedOutboxRow
        {
            RowId = row.Id, Envelope = QueuedEnvelopeValidator.Read(row.EnvelopeJson, row.EnvelopeVersion),
            CreatedAt = row.CreatedAt, AttemptCount = 0
        };
        await using var provider = new ServiceCollection().AddDbContext<AuditDbContext>(
            o => o.UseSqlServer(_connection)).BuildServiceProvider();
        var writer = new AuditEntityBatchWriter(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AuditEntityBatchWriter>.Instance);
        var processor = new AuditBatchProcessor(writer, Mock.Of<IAuditEventBatchWriter>(),
            TimeProvider.System, NullLogger<AuditBatchProcessor>.Instance);
        Assert.That((await processor.ProcessBatchAsync([claim], default)).Outcomes.Single().Status,
            Is.EqualTo(RowStatus.Succeeded));
        Assert.That((await processor.ProcessBatchAsync([claim], default)).Outcomes.Single().Status,
            Is.EqualTo(RowStatus.Duplicate));
        Assert.That(await db.AuditLogs.CountAsync(x => x.EnvelopeId == change.EnvelopeId), Is.EqualTo(1));
        Assert.That((await db.Set<AuditExecutionLinkEntity>().SingleAsync()).Channel, Is.EqualTo("outbox"));
        Assert.That(await db.Set<AuditEnvelopeIdentity>().CountAsync(), Is.EqualTo(2));

        var comparison = new CustodyReconciliation(new CustodyEvidenceRepository(db, db));
        async Task<CustodyFinding> InspectAsync() =>
            (await comparison.CompareAsync(tenant, [change.EnvelopeId], default))[change.EnvelopeId];
        Assert.That(await InspectAsync(), Is.EqualTo(CustodyFinding.AwaitingAcknowledgement));

        // The destination has the effect, but the retained link no longer agrees
        // with the source if only operational metadata is removed.
        var payload = System.Text.Json.Nodes.JsonNode.Parse(row.EnvelopeJson)!.AsObject();
        Assert.That(payload.Remove("execution"), Is.True);
        var stripped = payload.ToJsonString();
        var parsed = QueuedEnvelopeValidator.Read(stripped, row.EnvelopeVersion, out var fingerprint);
        Assert.That(parsed.Execution, Is.Null);
        Assert.That(fingerprint, Is.EqualTo(AuditEnvelopeContent.Fingerprint(change)));
        await using (var fault = await db.Database.BeginTransactionAsync())
        {
            Assert.That(await db.AuditOutbox.Where(x => x.Id == row.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.EnvelopeJson, stripped)), Is.EqualTo(1));
            Assert.That(await InspectAsync(), Is.EqualTo(CustodyFinding.Conflict));
            await fault.RollbackAsync();
        }
        Assert.That(await InspectAsync(), Is.EqualTo(CustodyFinding.AwaitingAcknowledgement));
    }

    [Test]
    public async Task ExecutionIndexesAreDeployedAndEnabled()
    {
        await using var db = Context();
        var keys = await db.Database.SqlQueryRaw<string>("""
            SELECT CONCAT(i.name, ':', STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY k.key_ordinal)) AS [Value]
            FROM sys.indexes i
            JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = i.object_id AND c.column_id = k.column_id
            WHERE i.object_id = OBJECT_ID(N'audit.AuditExecutionLinks') AND i.is_disabled = 0
            GROUP BY i.name
            """).ToListAsync();
        Assert.That(keys, Is.EquivalentTo(new[]
        {
            "PK_AuditExecutionLinks:Channel,LogicalId",
            "IX_AuditExecutionLinks_TenantId_ExecutionId:TenantId,ExecutionId",
            "IX_AuditExecutionLinks_TenantId_TraceId_ServerSpanId:TenantId,TraceId,ServerSpanId"
        }));
    }
}
