using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.Abstractions.Exceptions;
using MillWorks.AuditCore.Abstractions.Interfaces;
using MillWorks.AuditCore.AspNetCore.Extensions;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Sinks;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Recovery;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    [Test]
    public async Task DedicatedSourceHostRegistrationKeepsProducerAndDeliveryAuthoritySeparate()
    {
        var origin = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            await origin.CreateEmptyAsync();
            var options = AuditSourceDbContext.SqlServerOptions(origin._connection);
            await using var local = new AuditSourceDbContext(options);
            await new AuditSourceSchemaRepository(local).EnsureProvisionedAsync(default);
            await local.Database.ExecuteSqlRawAsync("CREATE TABLE dbo.BusinessChange (Id int NOT NULL PRIMARY KEY)");
            var server = await local.Database.SqlQueryRaw<string>(
                "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS [Value]").SingleAsync();
            var envelope = Event();
            var tenant = envelope.GovernanceIdentity!.TenantId;
            var registrations = new ServiceCollection().AddLogging();
            registrations.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            registrations.AddSingleton<IAuditEnvelopeWriteAuthorization>(TestAuditWriteAuthorization.Instance);
            registrations.AddMillWorksAudit(builder =>
            {
                builder.Options.Environment = "Development";
                builder.UseEntityFramework(ef => ef.ConnectionString = _connection);
                builder.UseSecurity(o => o.AuditSinkMode = AuditSinkMode.TransactionalOutbox);
            });
            // The drainer has neither a usable principal nor a grant. Producer authorization is independent.
            registrations.AddSplitAuditDelivery(origin._connection,
                new(FixtureRoute.SourceId, server, origin._database, "delivery_only"),
                new(FixtureRoute.DestinationId, server, _database, "dbo"), [tenant], _ => null, "dbo");
            await using var provider = registrations.BuildServiceProvider();
            foreach (var (guard, commit) in new[] { (false, false), (true, false), (true, true) })
            {
                await using var scope = provider.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var builder = new DbContextOptionsBuilder<AuditSourceDbContext>(options);
                if (guard) builder.UseSplitAuditProducer(services);
                await using var consumer = new AuditSourceDbContext(builder.Options);
                await using var transaction = await consumer.Database.BeginTransactionAsync();
                await consumer.Database.ExecuteSqlRawAsync("INSERT dbo.BusinessChange VALUES (1)");
                var sink = services.GetRequiredService<IAuditSink>();
                Assert.That(sink, Is.TypeOf<TransactionalOutboxSink>());
                using (services.GetRequiredService<IConsumerDbContextAccessor>().SetCurrent(consumer))
                {
                    if (guard)
                    {
                        await sink.PublishAsync(envelope);
                        await consumer.SaveChangesAsync();
                    }
                    else
                        await Assert.ThrowsAsync<AuditOutboxAtomicityException>(async () => await sink.PublishAsync(envelope));
                }
                if (commit) await transaction.CommitAsync();
                else await transaction.RollbackAsync();
                var expected = commit ? 1 : 0;
                Assert.That(await local.Database.SqlQueryRaw<int>(
                    "SELECT COUNT(*) AS [Value] FROM dbo.BusinessChange").SingleAsync(), Is.EqualTo(expected));
                Assert.That(await local.AuditOutbox.CountAsync(), Is.EqualTo(expected));
                Assert.That(await local.Set<AuditEnvelopeIdentity>().CountAsync(), Is.EqualTo(expected));
            }
            await using var destination = Context();
            Assert.That(await destination.AuditOutbox.AnyAsync(), Is.False);
            Assert.That(await destination.Set<AuditEnvelopeIdentity>().AnyAsync(), Is.False);
            Assert.That(await destination.AuditEvents.AnyAsync(), Is.False);
        }
        finally { await origin.DropDisposableDatabase(); }
    }
}
