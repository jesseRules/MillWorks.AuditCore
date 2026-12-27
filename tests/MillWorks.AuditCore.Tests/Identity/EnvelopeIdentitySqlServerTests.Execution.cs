using Microsoft.EntityFrameworkCore;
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

        await Outbox(raw, [first, change], source: source);
        await Outbox(raw, [first with { EnvelopeId = Guid.NewGuid() }, change], source: source);
        var rows = await db.AuditOutbox.AsNoTracking().ToDictionaryAsync(row => row.IdempotencyKey);
        Assert.That(rows.Count, Is.EqualTo(2));
        var receipts = await db.Set<AuditEnvelopeIdentity>().AsNoTracking().ToDictionaryAsync(row => row.LogicalId);
        Assert.That(receipts.Count, Is.EqualTo(2));
        foreach (var original in new[] { first, change })
        {
            var key = original.ExplicitEventId ?? original.EnvelopeId;
            var row = rows[key];
            var persisted = QueuedEnvelopeValidator.Read(row.EnvelopeJson, row.EnvelopeVersion);
            Assert.That(persisted.Execution, Is.EqualTo(origin));
            Assert.That(persisted.EnvelopeId, Is.EqualTo(original.EnvelopeId));
            Assert.That(receipts[key].Fingerprint, Is.EqualTo(AuditEnvelopeContent.Fingerprint(original)));
        }
    }
}
