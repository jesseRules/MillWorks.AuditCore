using MillWorks.AuditCore.Tests.Helpers;
using MillWorks.AuditCore.Services.Sinks.Identity;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Database.Options;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Processing;
using MillWorks.AuditCore.Services.Sinks.Recovery;
using MillWorks.AuditCore.Services.Sinks.Writers;
using MillWorks.AuditCore.Services.Telemetry;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    private sealed class ObservedProcessor(IAuditBatchProcessor processor) : IAuditBatchProcessor
    {
        public BatchProcessingResult? Last { get; private set; }
        public async Task<BatchProcessingResult> ProcessBatchAsync(IReadOnlyList<ClaimedOutboxRow> rows,
            CancellationToken cancellationToken)
        {
            Last = await processor.ProcessBatchAsync(rows, cancellationToken);
            return Last;
        }
    }

    [Test]
    public async Task SplitDestinationRecovery()
    {
        // Two complete test schemas. Exercise one batch at a time without starting a hosted service.
        var destination = new EnvelopeIdentitySqlServerTests(rcsi);
        var target = new SqlConnectionStringBuilder(_master) { InitialCatalog = destination._database, Pooling = false };
        var batch = Enumerable.Range(0, 8).Select(_ => Event() with
        {
            Kind = AuditEnvelopeKind.EntityChange, ExplicitEventId = null, EventType = null, EntityId = Guid.NewGuid()
        }).ToArray();
        var tenant = batch[0].GovernanceIdentity!.TenantId;
        var origin = AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status")!;
        var producer = new Producer(tenant, origin);
        await Outbox(false, batch[..4], source: producer);
        await using var local = Context();
        await using var remote = new ServiceCollection().AddDbContext<AuditDbContext>(
            o => o.UseSqlServer(target.ConnectionString, sql => sql.CommandTimeout(1))).BuildServiceProvider();
        var writer = new AuditEntityBatchWriter(remote.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AuditEntityBatchWriter>.Instance);
        var processor = new ObservedProcessor(new SplitDeliveryProcessor(new DeliveryEvidenceRepository(local),
            new AuditBatchProcessor(writer, Mock.Of<IAuditEventBatchWriter>(),
                TimeProvider.System, NullLogger<AuditBatchProcessor>.Instance), [tenant], FixtureRoute, new FixtureDeliveryAuthority()));
        await using var services = new ServiceCollection().AddDbContext<AuditDbContext>(o => o.UseSqlServer(_connection))
            .AddSingleton(TimeProvider.System).AddSingleton<IOutboxStateStore, OutboxStateStore>()
            .AddSingleton<IAuditBatchProcessor>(processor).BuildServiceProvider();
        using var observer = new AuditOutboxQueueObserver();
        using var drainer = new AuditOutboxDrainer(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AuditOutboxDrainer>.Instance, Options.Create(new SecurityOptions
            {
                OutboxDrainerBatchSize = 4, OutboxDrainerRetryBackoff = [TimeSpan.FromMilliseconds(100)],
                OutboxDrainerBackoffJitterRatio = 0
            }), observer);

        async Task<double> Drain(int? error = null)
        {
            var start = Stopwatch.GetTimestamp();
            var applied = await drainer.DrainBatchAsync(services, default);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.That(applied, Is.EqualTo(4));
            Assert.That(processor.Last!.Outcomes, Has.Count.EqualTo(4));
            if (error != null)
                foreach (var outcome in processor.Last.Outcomes)
                {
                    Assert.That(outcome.Status, Is.EqualTo(RowStatus.RetryLater));
                    var cause = outcome.Exception;
                    while (cause is not null and not SqlException) cause = cause.InnerException;
                    Assert.That((cause as SqlException)?.Number, Is.EqualTo(error), outcome.Exception?.GetType().Name);
                }
            return elapsed;
        }

        var unavailable = await Drain(4060);
        Assert.That(await local.AuditOutbox.CountAsync(x => x.Status == AuditOutboxStatus.Pending &&
            x.NextRetryAt != null && x.AttemptCount == 1 && x.CompletedAt == null), Is.EqualTo(4));
        await Outbox(false, batch[4..], source: producer);
        Assert.That(await local.AuditLogs.AnyAsync(), Is.False);
        try
        {
            await destination.CreateDisposableDatabase();
            await destination.Reset();
            await using var db = destination.Context();
            double timeout;
            await using (var tx = await db.Database.BeginTransactionAsync())
            {
                await db.Database.ExecuteSqlRawAsync("SELECT COUNT_BIG(*) FROM [audit].[AuditEnvelopeIdentities] WITH (TABLOCKX, HOLDLOCK)");
                timeout = await Drain(-2);
                await tx.RollbackAsync();
            }
            Assert.That(await db.AuditLogs.AnyAsync(), Is.False);
            Assert.That(await db.Set<AuditEnvelopeIdentity>().AnyAsync(), Is.False);
            Assert.That(await local.AuditOutbox.CountAsync(x => x.Status == AuditOutboxStatus.Pending), Is.EqualTo(8));

            // Deliver one claim, then deliberately omit its local acknowledgement.
            var state = services.GetRequiredService<IOutboxStateStore>();
            var claim = await state.ClaimAsync(Guid.NewGuid(), 4, TimeSpan.FromSeconds(2), default);
            Assert.That(claim.Claims, Has.Length.EqualTo(4));
            var rows = claim.Claims.Select(x => new ClaimedOutboxRow
            {
                RowId = x.Id, LeaseToken = x.Token, AttemptCount = x.AttemptCount, CreatedAt = x.CreatedAt,
                Envelope = QueuedEnvelopeValidator.Read(x.EnvelopeJson, x.EnvelopeVersion)
            }).ToArray();
            var first = await processor.ProcessBatchAsync(rows, default);
            Assert.That(first.Outcomes.Select(x => x.Status), Is.All.EqualTo(RowStatus.Succeeded));
            Assert.That(await db.AuditLogs.CountAsync(), Is.EqualTo(4));
            Assert.That(await local.AuditOutbox.CountAsync(x => x.Status == AuditOutboxStatus.InFlight), Is.EqualTo(4));
            await Task.Delay(2100);
            var expired = await processor.ProcessBatchAsync(rows, default);
            Assert.That(expired.Outcomes.Select(x => x.Status), Is.All.EqualTo(RowStatus.Failed));
            var recovery = Stopwatch.GetTimestamp();
            var recovered = await state.RecoverAsync(Guid.NewGuid(), 4, default);
            Assert.That(recovered.Applied, Is.EquivalentTo(claim.Claims.Select(x => x.Id)));
            var stale = await state.ApplyAsync(Guid.NewGuid(), claim.Claims.Select(x =>
                new OutboxChange(x.Id, x.Token, AuditOutboxStatus.Completed)).ToArray(), default);
            Assert.That(stale.Rejected, Is.EquivalentTo(recovered.Applied));
            // The earlier retry can become eligible before or after the first delivery.
            // Check outcomes by source key, independent of the order of the two batches.
            var batch1 = await Drain();
            var outcomes1 = processor.Last!.Outcomes.ToArray();
            var batch2 = await Drain();
            var outcomes = outcomes1.Concat(processor.Last!.Outcomes).ToArray();
            Assert.That(outcomes.Select(x => x.RowId).Distinct().Count(), Is.EqualTo(8));
            Assert.That(outcomes.Where(x => x.Status == RowStatus.Duplicate).Select(x => x.RowId),
                Is.EquivalentTo(recovered.Applied));
            Assert.That(outcomes.Count(x => x.Status == RowStatus.Succeeded), Is.EqualTo(4));
            var duration = Stopwatch.GetElapsedTime(recovery).TotalMilliseconds;
            Assert.That(await drainer.DrainBatchAsync(services, default), Is.Zero);
            var original = batch.Single(x => x.EnvelopeId == rows[0].Envelope.EnvelopeId);
            var conflicting = original with { EntityId = Guid.NewGuid() };
            var conflict = (await writer.WriteBatchAsync([conflicting], default)).Single();
            Assert.That(conflict.Exception, Is.TypeOf<AuditIdentityConflictException>());
            var keys = batch.Select(x => x.EnvelopeId).ToArray();
            Assert.That(await local.AuditOutbox.Where(x => x.Status == AuditOutboxStatus.Completed &&
                x.CompletedAt != null && x.LeaseOwner == null).Select(x => x.IdempotencyKey).ToArrayAsync(), Is.EquivalentTo(keys));
            Assert.That(await local.AuditLogs.AnyAsync(), Is.False);
            Assert.That(await local.Set<AuditEnvelopeIdentity>().Where(x => x.TenantId == tenant && x.Channel == "outbox")
                .Select(x => x.LogicalId).ToArrayAsync(), Is.EquivalentTo(keys));
            Assert.That(await local.Set<AuditExecutionLinkEntity>().Where(x => x.TenantId == tenant &&
                x.ExecutionId == origin.ExecutionId && x.Channel == "outbox").Select(x => x.LogicalId).ToArrayAsync(), Is.EquivalentTo(keys));
            Assert.That(await db.AuditLogs.Select(x => x.EnvelopeId).ToArrayAsync(), Is.EquivalentTo(keys));
            Assert.That(await db.Set<AuditEnvelopeIdentity>().Where(x => x.TenantId == tenant && x.Channel == "entity")
                .Select(x => x.LogicalId).ToArrayAsync(), Is.EquivalentTo(keys));
            Assert.That(await db.Set<AuditExecutionLinkEntity>().AnyAsync(), Is.False);
            Assert.That(await db.AuditOutbox.AnyAsync(), Is.False);
            TestContext.Progress.WriteLine($"SPLIT rcsi={rcsi} unavailableMs={unavailable:F3} timeoutMs={timeout:F3} batch1Ms={batch1:F3} batch2Ms={batch2:F3} recoveryMs={duration:F3}");
        }
        finally { await destination.DropDisposableDatabase(); }
    }
}
