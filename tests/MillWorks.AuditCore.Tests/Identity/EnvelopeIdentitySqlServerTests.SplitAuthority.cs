using MillWorks.AuditCore.Services.Sinks;
using Microsoft.Data.SqlClient;
using MillWorks.AuditCore.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Sinks.Processing;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    private static readonly AuditDeliveryRoute FixtureRoute = new(Guid.NewGuid(), Guid.NewGuid());

    private sealed class FixtureDeliveryAuthority : IAuditDeliveryAuthorization
    {
        public ValueTask<IAuditEnvelopeWritePermit> AcquireAsync(AuditDeliveryRoute route,
            IReadOnlyList<AuditDeliveryItem> items, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (route != FixtureRoute || items.Count == 0 || items.Any(i => i.TenantId == Guid.Empty ||
                i.RowId == Guid.Empty || i.LogicalId == Guid.Empty || string.IsNullOrEmpty(i.Fingerprint)))
                throw new AuditPublicationAuthorizationException();
            return ValueTask.FromResult<IAuditEnvelopeWritePermit>(new Permit());
        }

        private sealed class Permit : IAuditEnvelopeWritePermit
        {
            public ValueTask CheckCurrentAsync(CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task SplitAuthorityRejectsUntrustedFirstDeliveryAndStaleReplay()
    {
        var allowed = Event();
        var tenant = allowed.GovernanceIdentity!.TenantId;
        var foreign = Event() with { GovernanceIdentity = new AuditGovernanceIdentity(Guid.NewGuid()) };
        await Outbox(false, [allowed, foreign]);
        await using var db = Context();
        await using var services = new ServiceCollection().AddDbContext<AuditDbContext>(o => o.UseSqlServer(_connection))
            .BuildServiceProvider();
        var state = new OutboxStateStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var claims = (await state.ClaimAsync(Guid.NewGuid(), 2, TimeSpan.FromMinutes(1), default)).Claims;
        Assert.That(claims, Has.Length.EqualTo(2));
        var rows = claims.Select(c => new ClaimedOutboxRow
        {
            RowId = c.Id, LeaseToken = c.Token, AttemptCount = c.AttemptCount, CreatedAt = c.CreatedAt,
            Envelope = QueuedEnvelopeValidator.Read(c.EnvelopeJson, c.EnvelopeVersion)
        }).ToArray();
        var valid = rows.Single(x => x.Envelope.EnvelopeId == allowed.EnvelopeId);
        var other = rows.Single(x => x != valid);
        var writer = new Mock<IAuditBatchProcessor>(MockBehavior.Strict);
        var evidence = new DeliveryEvidenceRepository(db);
        var delivery = new SplitDeliveryProcessor(evidence, writer.Object, [tenant], FixtureRoute, new FixtureDeliveryAuthority());
        ClaimedOutboxRow Change(AuditEnvelope envelope, string? token) => new()
        {
            RowId = valid.RowId, LeaseToken = token, AttemptCount = 0, CreatedAt = valid.CreatedAt, Envelope = envelope
        };

        async Task Denied(IAuditBatchProcessor processor, ClaimedOutboxRow row)
        {
            var result = await processor.ProcessBatchAsync([row], default);
            var outcome = result.Outcomes.Single();
            Assert.That(outcome.RowId, Is.EqualTo(row.RowId));
            Assert.That(outcome.Status, Is.EqualTo(RowStatus.Failed));
            Assert.That(outcome.ErrorMessage, Is.EqualTo("delivery_not_authorized"));
        }

        Assert.Throws<AuditPublicationAuthorizationException>(() => new AuditDeliveryRoute(Guid.Empty, Guid.NewGuid()));
        Assert.Throws<AuditPublicationAuthorizationException>(() => new AuditDeliveryRoute(tenant, tenant));
        var reversed = new AuditDeliveryRoute(FixtureRoute.DestinationId, FixtureRoute.SourceId);
        var misdirected = new SplitDeliveryProcessor(evidence, writer.Object, [tenant], reversed, new FixtureDeliveryAuthority());
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => misdirected.ProcessBatchAsync([valid], default));
        await Denied(delivery, other);
        await Denied(new SplitDeliveryProcessor(evidence, writer.Object, [], FixtureRoute, new FixtureDeliveryAuthority()), valid);
        await Denied(delivery, Change(valid.Envelope, null));
        await Denied(delivery, Change(valid.Envelope, Guid.NewGuid().ToString("N")));
        await Denied(delivery, Change(valid.Envelope with { ExplicitEventId = Guid.NewGuid() }, valid.LeaseToken));
        await Denied(delivery, Change(valid.Envelope with { EnvelopeId = Guid.NewGuid() }, valid.LeaseToken));
        await Denied(delivery, Change(valid.Envelope with { AdditionalData = "{}" }, valid.LeaseToken));
        await Denied(delivery, Change(valid.Envelope with { GovernanceIdentity = foreign.GovernanceIdentity }, valid.LeaseToken));
        await Denied(delivery, Change(valid.Envelope with { GovernanceIdentity = null }, valid.LeaseToken));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => delivery.ProcessBatchAsync(rows, cancelled.Token));
        var revoked = new Mock<IAuditEnvelopeWritePermit>();
        revoked.Setup(x => x.CheckCurrentAsync(default)).ThrowsAsync(new AuditPublicationAuthorizationException());
        var authority = new Mock<IAuditDeliveryAuthorization>();
        authority.Setup(x => x.AcquireAsync(FixtureRoute, It.Is<IReadOnlyList<AuditDeliveryItem>>(items => items.Count == 1 &&
            items[0].RowId == valid.RowId && items[0].LogicalId == allowed.ExplicitEventId && items[0].TenantId == tenant), default)).ReturnsAsync(revoked.Object);
        var withdrawn = new SplitDeliveryProcessor(evidence, writer.Object, [tenant], FixtureRoute, authority.Object);
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => withdrawn.ProcessBatchAsync([valid], default));
        revoked.Verify(x => x.DisposeAsync(), Times.Once);
        writer.VerifyNoOtherCalls();

        writer.Setup(x => x.ProcessBatchAsync(It.Is<IReadOnlyList<ClaimedOutboxRow>>(r =>
            r.Count == 1 && r[0].RowId == valid.RowId && r[0].LeaseToken == null &&
            r[0].Envelope.ExplicitEventId == allowed.ExplicitEventId), default))
            .ReturnsAsync(new BatchProcessingResult { Outcomes = [RowOutcome.Success(valid.RowId)] });
        await db.Database.OpenConnectionAsync();
        var connection = (SqlConnection)db.Database.GetDbConnection();
        connection.StatisticsEnabled = true;
        connection.ResetStatistics();
        var mixed = await delivery.ProcessBatchAsync(rows, default);
        var stats = connection.RetrieveStatistics();
        connection.StatisticsEnabled = false;
        Assert.That(stats["ServerRoundtrips"], Is.EqualTo(1L));
        TestContext.Progress.WriteLine($"AUTHORITY rcsi={rcsi} trips={stats["ServerRoundtrips"]} received={stats["BytesReceived"]}");
        Assert.That(mixed.Outcomes.Single(x => x.RowId == valid.RowId).Status, Is.EqualTo(RowStatus.Succeeded));
        Assert.That(mixed.Outcomes.Single(x => x.RowId == other.RowId).Status, Is.EqualTo(RowStatus.Failed));
        // A permit lost after a destination effect must not return an acknowledgement.
        revoked.SetupSequence(x => x.CheckCurrentAsync(default))
            .Returns(ValueTask.CompletedTask).Returns(ValueTask.FromException(new AuditPublicationAuthorizationException()));
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => withdrawn.ProcessBatchAsync([valid], default));
        revoked.Verify(x => x.DisposeAsync(), Times.Exactly(2));
        Assert.That(await db.AuditOutbox.CountAsync(x => x.Status == AuditOutboxStatus.InFlight), Is.EqualTo(2));
        await state.ApplyAsync(Guid.NewGuid(), [new OutboxChange(valid.RowId, valid.LeaseToken!, AuditOutboxStatus.Completed)], default);
        await Denied(delivery, valid);
        writer.Verify(x => x.ProcessBatchAsync(It.IsAny<IReadOnlyList<ClaimedOutboxRow>>(), default), Times.Exactly(2));
    }
}
