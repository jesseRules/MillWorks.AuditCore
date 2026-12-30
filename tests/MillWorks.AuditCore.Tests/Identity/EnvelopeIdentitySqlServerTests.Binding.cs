using Microsoft.Data.SqlClient;
using MillWorks.AuditCore.Abstractions.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Processing;
using MillWorks.AuditCore.Services.Sinks.Recovery;
using MillWorks.AuditCore.Services.Sinks.Writers;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    private sealed class AfterWrite(AuditEntityBatchWriter writer, Action completed) : IAuditEntityBatchWriter
    {
        public async Task<IReadOnlyList<WriteOutcome>> WriteBatchAsync(
            IReadOnlyList<AuditEnvelope> envelopes, CancellationToken cancellationToken)
        {
            var result = await writer.WriteBatchAsync(envelopes, cancellationToken);
            completed();
            return result;
        }
    }

    [Test]
    public async Task DedicatedSourceRejectsWrongWriterAndRevokedGrantBeforeRetry()
    {
        var source = new EnvelopeIdentitySqlServerTests(rcsi);
        var other = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            await source.CreateEmptyAsync();
            await other.CreateDisposableDatabase();
            await other.Reset();
            await using var local = new AuditSourceDbContext(AuditSourceDbContext.SqlServerOptions(source._connection));
            await new AuditSourceSchemaRepository(local).EnsureProvisionedAsync(default);
            await using var intended = Context();
            await using var unintended = other.Context();
            var server = await local.Database.SqlQueryRaw<string>(
                "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS [Value]").SingleAsync();
            var envelope = Event() with
            {
                Kind = AuditEnvelopeKind.EntityChange, EntityId = Guid.NewGuid(), EventType = null, ExplicitEventId = null
            };
            var tenant = envelope.GovernanceIdentity!.TenantId;
            await source.Outbox(false, [envelope], dedicated: true);
            var currentConnection = _connection;
            var writes = 0;
            var revokeAfterWrite = false;
            var origin = new AuditDeliveryEndpoint(FixtureRoute.SourceId, server, source._database, "dbo");
            var target = new AuditDeliveryEndpoint(FixtureRoute.DestinationId, server, _database, "dbo");
            using var revocation = new CancellationTokenSource();
            AuditDeliveryGrant Grant(Guid id, CancellationToken token) => new(origin, target,
                [(id, envelope.Kind)], DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5), token);
            var grant = Grant(Guid.NewGuid(), revocation.Token);
            var registrations = new ServiceCollection().AddLogging()
                .AddDbContext<AuditDbContext>(o => o.UseSqlServer(currentConnection))
                .AddSingleton(TimeProvider.System).AddSingleton<IOutboxStateStore, OutboxStateStore>()
                .AddScoped<AuditEntityBatchWriter>()
                .AddScoped<IAuditEntityBatchWriter>(sp => new AfterWrite(sp.GetRequiredService<AuditEntityBatchWriter>(), () =>
                {
                    writes++;
                    if (revokeAfterWrite) revocation.Cancel();
                }))
                .AddSingleton(Mock.Of<IAuditEventBatchWriter>())
                .AddSplitAuditDelivery(source._connection, origin, target, [tenant], _ => grant);
            await using var provider = registrations.BuildServiceProvider();
            var state = provider.GetRequiredService<IOutboxStateStore>();
            var claim = (await state.ClaimAsync(Guid.NewGuid(), 1, TimeSpan.FromMinutes(2), default)).Claims.Single();
            var row = new ClaimedOutboxRow
            {
                RowId = claim.Id, LeaseToken = claim.Token, CreatedAt = claim.CreatedAt, AttemptCount = claim.AttemptCount,
                Envelope = QueuedEnvelopeValidator.Read(claim.EnvelopeJson, claim.EnvelopeVersion)
            };
            await using var scope = provider.CreateAsyncScope();
            var processor = OutboxStorage.SelectSplitProcessor(scope.ServiceProvider)!;
            Task<BatchProcessingResult> Dispatch() => processor.ProcessBatchAsync([row], default);
            await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => Dispatch());
            Assert.That(await intended.AuditLogs.AnyAsync(), Is.False);

            // The writer creates fresh scopes after the processor and source have already resolved.
            grant = Grant(tenant, revocation.Token);
            currentConnection = other._connection;
            var rejected = (await Dispatch()).Outcomes.Single();
            Assert.That(rejected.Status, Is.EqualTo(RowStatus.RetryLater));
            Assert.That((rejected.Exception?.GetBaseException() as SqlException)?.Number, Is.EqualTo(51071));
            Assert.That(await unintended.AuditLogs.AnyAsync(), Is.False);
            Assert.That(await unintended.Set<AuditEnvelopeIdentity>().AnyAsync(), Is.False);
            Assert.That(await intended.Set<AuditEnvelopeIdentity>().AnyAsync(), Is.False);
            Assert.That((await local.AuditOutbox.AsNoTracking().SingleAsync()).Status, Is.EqualTo(AuditOutboxStatus.InFlight));

            currentConnection = _connection;
            revokeAfterWrite = true;
            await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => Dispatch());
            Assert.That(await intended.AuditLogs.CountAsync(), Is.EqualTo(1));
            var callsBeforeDenial = writes;
            revokeAfterWrite = false;
            await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => Dispatch());
            Assert.That((await local.AuditOutbox.AsNoTracking().SingleAsync()).Status, Is.EqualTo(AuditOutboxStatus.InFlight));
            Assert.That(writes, Is.EqualTo(callsBeforeDenial));
            using var renewed = new CancellationTokenSource();
            grant = Grant(tenant, renewed.Token);
            Assert.That((await Dispatch()).Outcomes.Single().Status, Is.EqualTo(RowStatus.Duplicate));
            Assert.That(await intended.AuditLogs.CountAsync(x => x.EnvelopeId == envelope.EnvelopeId), Is.EqualTo(1));
            Assert.That(await intended.Set<AuditEnvelopeIdentity>().CountAsync(x => x.LogicalId == envelope.EnvelopeId), Is.EqualTo(1));
            var result = await state.ApplyAsync(Guid.NewGuid(), [new OutboxChange(claim.Id, claim.Token, AuditOutboxStatus.Completed)], default);
            Assert.That(result.Applied, Is.EqualTo(new[] { claim.Id }));
            Assert.That(writes, Is.EqualTo(callsBeforeDenial + 1));
        }
        finally
        {
            await other.DropDisposableDatabase();
            await source.DropDisposableDatabase();
        }
    }
}
