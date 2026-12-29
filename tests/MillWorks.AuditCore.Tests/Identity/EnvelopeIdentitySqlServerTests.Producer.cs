using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Exceptions;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Options;
using MillWorks.AuditCore.EntityFramework.Sinks;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Recovery;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task DedicatedSourceProducerChecksTheBusinessTransaction(bool raw)
    {
        var source = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            await source.CreateEmptyAsync();
            var options = AuditSourceDbContext.SqlServerOptions(source._connection);
            await using var local = new AuditSourceDbContext(options);
            await new AuditSourceSchemaRepository(local).EnsureProvisionedAsync(default);
            await local.Database.ExecuteSqlRawAsync("CREATE TABLE dbo.BusinessChange (Id int NOT NULL PRIMARY KEY)");
            var server = await local.Database.SqlQueryRaw<string>(
                "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS [Value]").SingleAsync();
            var expected = new AuditInspectionTarget(server, source._database, "delivery_only");
            var placement = new OutboxStorage(expected, "dbo");
            var envelope = Event();
            var origin = new Producer(envelope.GovernanceIdentity!.TenantId,
                AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status")!);
            var accessor = new ConsumerDbContextAccessor();
            async Task Stage(DbContext db, OutboxStorage? storage)
            {
                var writer = new AuditOutboxWriter(accessor, Options.Create(new EntityFrameworkOptions()),
                    NullLogger<AuditOutboxWriter>.Instance, storage);
                var sink = new TransactionalOutboxSink(writer, NullLogger<TransactionalOutboxSink>.Instance,
                    TestAuditWriteAuthorization.Instance, origin);
                using (accessor.SetCurrent(db)) await sink.PublishBatchAsync([envelope]);
            }

            DbContext Consumer(bool guarded = true) => raw
                ? new BareContext(new DbContextOptionsBuilder<BareContext>().UseSqlServer(source._connection).Options)
                : !guarded ? new AuditSourceDbContext(options)
                : new AuditSourceDbContext(new DbContextOptionsBuilder<AuditSourceDbContext>(options)
                    .AddInterceptors(placement.Producer).Options);

            await using var remote = Context();
            await using (var db = Consumer())
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() =>
                    Stage(db, new OutboxStorage(expected, null)));
                await tx.RollbackAsync();
            }
            await using (var db = Consumer())
            {
                await db.Database.OpenConnectionAsync();
                await db.Database.GetDbConnection().ChangeDatabaseAsync(_database);
                await using var tx = await db.Database.BeginTransactionAsync();
                var error = await Assert.ThrowsAsync<SqlException>(() => Stage(db, placement));
                Assert.That(error!.Number, Is.EqualTo(51071));
                await tx.RollbackAsync();
            }
            if (!raw)
            {
                await Assert.ThrowsAsync<AuditOutboxAtomicityException>(() => Stage(local, placement));
                await using var db = Consumer();
                await db.Database.OpenConnectionAsync();
                await Stage(db, placement);
                // Simulate a different target between change tracking and implicit SaveChanges.
                await db.Database.GetDbConnection().ChangeDatabaseAsync(_database);
                var error = await Assert.CatchAsync<Exception>(() => db.SaveChangesAsync());
                Assert.That((error!.GetBaseException() as SqlException)?.Number, Is.EqualTo(51071));
            }
            Assert.That(await remote.AuditOutbox.AnyAsync(), Is.False);
            Assert.That(await remote.Set<AuditEnvelopeIdentity>().AnyAsync(), Is.False);
            Assert.That(await remote.Set<AuditExecutionLinkEntity>().AnyAsync(), Is.False);

            // Fixture-only control uses the same dedicated schema without a placement.
            // Warm both paths with rollback, then alternate which path commits first.
            var count = 0;
            foreach (var (rollback, guarded) in new[] { (true, false), (true, true),
                         (false, false), (false, true), (false, true), (false, false) })
            {
                envelope = Event();
                var id = count + 1;
                await using var db = Consumer(guarded);
                await db.Database.OpenConnectionAsync();
                var session = (SqlConnection)db.Database.GetDbConnection();
                session.StatisticsEnabled = true;
                session.ResetStatistics();
                var start = Stopwatch.GetTimestamp();
                await using var tx = await db.Database.BeginTransactionAsync();
                await db.Database.ExecuteSqlAsync($"INSERT dbo.BusinessChange VALUES ({id})");
                await Stage(db, guarded ? placement : null);
                if (!raw) await db.SaveChangesAsync();
                if (rollback) await tx.RollbackAsync();
                else await tx.CommitAsync();
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var stats = session.RetrieveStatistics();
                session.StatisticsEnabled = false;
                if (!rollback) count++;
                Assert.That(await local.Database.SqlQueryRaw<int>("SELECT Id AS [Value] FROM dbo.BusinessChange").CountAsync(), Is.EqualTo(count));
                Assert.That(await local.AuditOutbox.CountAsync(), Is.EqualTo(count));
                Assert.That(await local.Set<AuditEnvelopeIdentity>().CountAsync(), Is.EqualTo(count));
                Assert.That(await local.Set<AuditExecutionLinkEntity>().CountAsync(), Is.EqualTo(count));
                if (!rollback) TestContext.Progress.WriteLine(
                    $"PRODUCER rcsi={rcsi} raw={raw} guarded={guarded} ordinal={count} commitMs={elapsed:F3} trips={stats["ServerRoundtrips"]} received={stats["BytesReceived"]}");
            }
        }
        finally { await source.DropDisposableDatabase(); }
    }
}
