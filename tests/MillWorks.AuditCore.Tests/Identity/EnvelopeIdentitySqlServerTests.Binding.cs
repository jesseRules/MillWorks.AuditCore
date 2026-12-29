using Microsoft.Data.SqlClient;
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
            var currentTenant = Guid.NewGuid();
            var currentConnection = _connection;
            var authority = new Mock<IAuditDeliveryAuthorization>(MockBehavior.Strict);
            authority.Setup(x => x.AcquireAsync(FixtureRoute, It.IsAny<IReadOnlyList<AuditDeliveryItem>>(), default))
                .Returns((AuditDeliveryRoute route, IReadOnlyList<AuditDeliveryItem> items, CancellationToken ct) =>
                    items.Single().TenantId != currentTenant
                        ? throw new AuditPublicationAuthorizationException()
                        : new FixtureDeliveryAuthority().AcquireAsync(route, items, ct));

            var registrations = new ServiceCollection().AddLogging()
                .AddDbContext<AuditDbContext>(o => o.UseSqlServer(currentConnection))
                .AddSingleton(TimeProvider.System).AddSingleton<IOutboxStateStore, OutboxStateStore>()
                .AddScoped<IAuditEntityBatchWriter, AuditEntityBatchWriter>()
                .AddSingleton(Mock.Of<IAuditEventBatchWriter>())
                .AddScoped(_ => authority.Object);
            OutboxStorage.BindDelivery(registrations, source._connection, new(server, source._database, "dbo"),
                new(server, _database, "dbo"), FixtureRoute, [tenant]);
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
            currentTenant = tenant;
            currentConnection = other._connection;
            var rejected = (await Dispatch()).Outcomes.Single();
            Assert.That(rejected.Status, Is.EqualTo(RowStatus.RetryLater));
            Assert.That((rejected.Exception?.GetBaseException() as SqlException)?.Number, Is.EqualTo(51071));
            Assert.That(await unintended.AuditLogs.AnyAsync(), Is.False);
            Assert.That(await unintended.Set<AuditEnvelopeIdentity>().AnyAsync(), Is.False);
            Assert.That(await intended.Set<AuditEnvelopeIdentity>().AnyAsync(), Is.False);
            Assert.That((await local.AuditOutbox.AsNoTracking().SingleAsync()).Status, Is.EqualTo(AuditOutboxStatus.InFlight));

            currentConnection = _connection;
            Assert.That((await Dispatch()).Outcomes.Single().Status, Is.EqualTo(RowStatus.Succeeded));
            Assert.That((await Dispatch()).Outcomes.Single().Status, Is.EqualTo(RowStatus.Duplicate));
            Assert.That(await intended.AuditLogs.CountAsync(x => x.EnvelopeId == envelope.EnvelopeId), Is.EqualTo(1));
            Assert.That(await intended.Set<AuditEnvelopeIdentity>().CountAsync(x => x.LogicalId == envelope.EnvelopeId), Is.EqualTo(1));
            var result = await state.ApplyAsync(Guid.NewGuid(), [new OutboxChange(claim.Id, claim.Token, AuditOutboxStatus.Completed)], default);
            Assert.That(result.Applied, Is.EqualTo(new[] { claim.Id }));
            authority.Verify(x => x.AcquireAsync(FixtureRoute, It.IsAny<IReadOnlyList<AuditDeliveryItem>>(), default), Times.Exactly(4));
        }
        finally
        {
            await other.DropDisposableDatabase();
            await source.DropDisposableDatabase();
        }
    }
}
