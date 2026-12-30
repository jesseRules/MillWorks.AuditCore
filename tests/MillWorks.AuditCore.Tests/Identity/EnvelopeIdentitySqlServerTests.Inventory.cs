using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    [Test]
    public async Task DedicatedSourceInventoryPagesBothDirectionsWithoutInferringDelivery()
    {
        var origin = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            await origin.CreateEmptyAsync();
            await using var local = new AuditSourceDbContext(AuditSourceDbContext.SqlServerOptions(origin._connection));
            await new AuditSourceSchemaRepository(local).EnsureProvisionedAsync(default);
            await using var destination = Context();
            var service = new CustodyReconciliation(new CustodyEvidenceRepository(local, destination));
            var pending = Event();
            var tenant = pending.GovernanceIdentity!.TenantId;
            var retained = Event();
            var conflict = Event();
            var foreign = Event() with { GovernanceIdentity = new(Guid.NewGuid()) };
            var entity = Event() with { Kind = AuditEnvelopeKind.EntityChange, ExplicitEventId = null,
                EventType = null, EntityId = Guid.NewGuid() };
            var direct = Event() with { ExplicitEventId = entity.EnvelopeId };
            await origin.Outbox(false, [pending, retained, conflict, foreign, entity], dedicated: true);
            await Immediate(retained);
            await Immediate(direct);
            await Immediate(conflict with { AdditionalData = "{\"value\":2}" });
            await Immediate(foreign);
            Assert.That((await Entity(entity)).Single().Succeeded, Is.True);
            var pendingKey = pending.ExplicitEventId!.Value;
            var retainedKey = retained.ExplicitEventId!.Value;
            var conflictKey = conflict.ExplicitEventId!.Value;
            await using var fault = await local.Database.BeginTransactionAsync();
            await local.AuditOutbox.Where(x => x.IdempotencyKey == retainedKey).ExecuteDeleteAsync();
            await local.AuditOutbox.Where(x => x.IdempotencyKey == pendingKey).ExecuteUpdateAsync(x => x
                .SetProperty(r => r.Status, AuditOutboxStatus.InFlight).SetProperty(r => r.LeaseOwner, "fixture")
                .SetProperty(r => r.LeaseExpiresAt, DateTimeOffset.UtcNow.AddMinutes(5)));
            await local.AuditOutbox.Where(x => x.IdempotencyKey == conflictKey).ExecuteUpdateAsync(x => x
                .SetProperty(r => r.Status, AuditOutboxStatus.Failed).SetProperty(r => r.FailureCycleId, Guid.NewGuid()));

            Task<ReceiptPage> Read(ReceiptLedger ledger, int size = 128, ReceiptCursor? cursor = null) =>
                service.InventoryAsync(tenant, ledger, size, cursor, default);
            await destination.Database.OpenConnectionAsync();
            var left = (SqlConnection)local.Database.GetDbConnection();
            var right = (SqlConnection)destination.Database.GetDbConnection();
            left.StatisticsEnabled = right.StatisticsEnabled = true;
            for (var pass = 0; pass < 3; pass++)
            {
                left.ResetStatistics();
                right.ResetStatistics();
                var start = Stopwatch.GetTimestamp();
                var all = await Read(ReceiptLedger.Outbox);
                var elapsed = Stopwatch.GetElapsedTime(start);
                var l = left.RetrieveStatistics();
                var r = right.RetrieveStatistics();
                TestContext.Progress.WriteLine($"INVENTORY rcsi={rcsi} pass={pass} ms={elapsed.TotalMilliseconds:F3} " +
                    $"trips={l["ServerRoundtrips"]}+{r["ServerRoundtrips"]} bytes={l["BytesReceived"]}+{r["BytesReceived"]}");
                Assert.That(l["ServerRoundtrips"], Is.EqualTo(1L));
                Assert.That(r["ServerRoundtrips"], Is.EqualTo(2L));
                Assert.That(all.Next, Is.Null);
                var items = all.Items.ToDictionary(i => i.Key);
                Assert.That(items.Count, Is.EqualTo(4));
                Assert.That(items[pendingKey].Comparison, Is.EqualTo(ReceiptComparison.SourceOnly));
                Assert.That(items[pendingKey].HasLiveLease, Is.True);
                Assert.That(items[retainedKey].Comparison, Is.EqualTo(ReceiptComparison.EqualReceipts));
                Assert.That(items[retainedKey].QueueStatus, Is.Null);
                Assert.That(items[entity.EnvelopeId].QueueStatus, Is.EqualTo(AuditOutboxStatus.Pending));
                Assert.That(items[conflictKey].Comparison, Is.EqualTo(ReceiptComparison.Conflict));
                Assert.That(items[conflictKey].HasFailureCycle, Is.True);
            }
            var first = await Read(ReceiptLedger.Outbox, 2);
            Assert.That(first.Next, Is.Not.Null);
            var second = await Read(ReceiptLedger.Outbox, 2, first.Next);
            Assert.That(second.Next, Is.Null);
            Assert.That(first.Items.Concat(second.Items).Select(i => i.Key),
                Is.EquivalentTo(new[] { pendingKey, retainedKey, conflictKey, entity.EnvelopeId }));
            var reverse = (await Read(ReceiptLedger.Event)).Items.ToDictionary(i => i.Key);
            Assert.That(reverse.Count, Is.EqualTo(3));
            Assert.That(reverse[direct.ExplicitEventId!.Value].Comparison, Is.EqualTo(ReceiptComparison.DestinationOnly));
            Assert.That(reverse[entity.EnvelopeId].QueueStatus, Is.Null);
            Assert.That(reverse[retainedKey].Comparison, Is.EqualTo(ReceiptComparison.EqualReceipts));
            Assert.That(reverse[conflictKey].Comparison, Is.EqualTo(ReceiptComparison.Conflict));
            Assert.That((await Read(ReceiptLedger.Entity)).Items.Single().Key, Is.EqualTo(entity.EnvelopeId));
            await Assert.ThrowsAsync<ArgumentException>(() => Read(ReceiptLedger.Event, 2, first.Next));
            await Assert.ThrowsAsync<ArgumentException>(() => service.InventoryAsync(Guid.NewGuid(), ReceiptLedger.Outbox, 2, first.Next, default));
            await Assert.ThrowsAsync<ArgumentException>(() => Read(ReceiptLedger.Outbox, 129));
            await Assert.ThrowsAsync<ArgumentException>(() => Read(ReceiptLedger.Outbox, 0));
            Assert.That((await service.CompareAsync(tenant, [retainedKey], default))[retainedKey], Is.EqualTo(CustodyFinding.Unverified));
            await local.AuditOutbox.Where(x => x.IdempotencyKey == pendingKey).ExecuteUpdateAsync(x => x
                .SetProperty(r => r.LeaseExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
            Assert.That((await Read(ReceiptLedger.Outbox)).Items.Single(x => x.Key == pendingKey).HasLiveLease, Is.False);
            Assert.That((await service.InventoryAsync(Guid.NewGuid(), ReceiptLedger.Outbox, 1, null, default)).Items, Is.Empty);
            await Assert.ThrowsAsync<ArgumentException>(() => service.InventoryAsync(Guid.Empty, ReceiptLedger.Outbox, 1, null, default));
            await Assert.ThrowsAsync<OperationCanceledException>(() => service.InventoryAsync(
                tenant, ReceiptLedger.Outbox, 1, null, new CancellationToken(true)));
            await fault.RollbackAsync();
            Assert.That(await local.AuditOutbox.CountAsync(), Is.EqualTo(5));
        }
        finally { await origin.DropDisposableDatabase(); }
    }
}
