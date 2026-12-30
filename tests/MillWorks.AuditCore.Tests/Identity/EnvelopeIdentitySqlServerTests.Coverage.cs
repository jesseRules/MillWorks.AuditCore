using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    [Test]
    public async Task DedicatedSourceCoverageDetectsOrphansUnscopedAndMisplacedLinks()
    {
        var origin = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            await origin.CreateEmptyAsync();
            await using var local = new AuditSourceDbContext(AuditSourceDbContext.SqlServerOptions(origin._connection));
            await new AuditSourceSchemaRepository(local).EnsureProvisionedAsync(default);
            await using var remote = Context();
            var server = await local.Database.SqlQueryRaw<string>(
                "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS [Value]").SingleAsync();
            var left = new AuditInspectionTarget(server, origin._database, "dbo");
            var right = new AuditInspectionTarget(server, _database, "dbo");
            var repo = new SplitStoreInspectionRepository(local, remote);
            var item = Event();
            var tenant = item.GovernanceIdentity!.TenantId;
            var producer = new Producer(tenant, AuditExecutionContext.TryCreate(
                Guid.NewGuid(), Guid.NewGuid(), "invoice.status")!);
            var entity = Event() with { Kind = AuditEnvelopeKind.EntityChange, ExplicitEventId = null,
                EventType = null, EntityId = Guid.NewGuid(), EnvelopeId = item.ExplicitEventId!.Value };
            await origin.Outbox(false, [item, Event() with { GovernanceIdentity = null }], source: producer, dedicated: true);
            await Immediate(item, producer);
            await Immediate(entity, producer);
            Task<CoveragePage> Read(CoverageSet set, int limit = 128, CoverageCursor? cursor = null) =>
                repo.InspectCoverageAsync(set, set is CoverageSet.SourceQueue or CoverageSet.SourceLinks or
                    CoverageSet.SourceReceipts ? left : right, limit, cursor, default);
            await local.Database.OpenConnectionAsync();
            var sql = (SqlConnection)local.Database.GetDbConnection();
            sql.StatisticsEnabled = true;
            for (var i = 0; i < 3; i++)
            {
                sql.ResetStatistics();
                var start = Stopwatch.GetTimestamp();
                var page = await Read(CoverageSet.SourceQueue);
                var elapsed = Stopwatch.GetElapsedTime(start);
                var stats = sql.RetrieveStatistics();
                TestContext.Progress.WriteLine($"COVERAGE rcsi={rcsi} pass={i} ms={elapsed.TotalMilliseconds:F3} " +
                    $"trips={stats["ServerRoundtrips"]} bytes={stats["BytesReceived"]}");
                Assert.That(stats["ServerRoundtrips"], Is.EqualTo(1L));
                Assert.That(page, Is.EqualTo(new CoveragePage(2, 0, 1, 0, 0, null)));
            }
            Assert.That(await Read(CoverageSet.SourceReceipts), Is.EqualTo(new CoveragePage(2, 0, 1, 0, 0, null)));
            Assert.That(await Read(CoverageSet.SourceLinks), Is.EqualTo(new CoveragePage(1, 0, 0, 0, 0, null)));
            Assert.That(await Read(CoverageSet.DestinationQueue), Is.EqualTo(new CoveragePage(0, 0, 0, 0, 0, null)));
            foreach (var set in new[] { CoverageSet.DestinationLogs, CoverageSet.DestinationEvents })
                Assert.That(await Read(set), Is.EqualTo(new CoveragePage(1, 0, 0, 0, 0, null)));
            foreach (var set in new[] { CoverageSet.DestinationReceipts, CoverageSet.DestinationLinks })
            {
                var first = await Read(set, 1);
                Assert.That(first.Next, Is.Not.Null);
                Assert.That(first with { Next = null }, Is.EqualTo(new CoveragePage(1, 0, 0, 0, 0, null)));
                Assert.That(await Read(set, 1, first.Next), Is.EqualTo(new CoveragePage(1, 0, 0, 0, 0, null)));
                await Assert.ThrowsAsync<ArgumentException>(() => Read(CoverageSet.SourceQueue, 1, first.Next));
            }
            await Assert.ThrowsAsync<ArgumentException>(() => Read(CoverageSet.SourceQueue, 129));
            var denied = await Assert.ThrowsAsync<SqlException>(() => repo.InspectCoverageAsync(
                CoverageSet.SourceQueue, right, 1, null, default));
            Assert.That(denied!.Number, Is.EqualTo(51071));
            await local.Database.ExecuteSqlRawAsync("""
                CREATE USER coverage_reader WITHOUT LOGIN;
                GRANT SELECT ON SCHEMA::audit TO coverage_reader;
                DENY VIEW DEFINITION TO coverage_reader;
                """);
            await using (var session = sql.CreateCommand())
            {
                session.CommandText = "EXECUTE AS USER = 'coverage_reader'";
                await session.ExecuteNonQueryAsync();
                try
                {
                    var hidden = await Assert.ThrowsAsync<SqlException>(() => repo.InspectCoverageAsync(
                        CoverageSet.SourceQueue, left with { Principal = "coverage_reader" }, 1, null, default));
                    Assert.That(hidden!.Number, Is.EqualTo(51072));
                }
                finally
                {
                    session.CommandText = "REVERT";
                    await session.ExecuteNonQueryAsync();
                }
            }
            await using (var fault = await local.Database.BeginTransactionAsync())
            {
                await local.Set<AuditEnvelopeIdentity>().Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
                Assert.That((await Read(CoverageSet.SourceQueue)).MissingReceipt, Is.EqualTo(1));
                Assert.That((await Read(CoverageSet.SourceLinks)).MissingReceipt, Is.EqualTo(1));
                await fault.RollbackAsync();
            }
            await using (var fault = await remote.Database.BeginTransactionAsync())
            {
                await remote.Database.ExecuteSqlRawAsync("UPDATE audit.AuditExecutionLinks SET TenantId = NEWID() WHERE Channel = N'event'");
                Assert.That((await Read(CoverageSet.DestinationLinks)).Inconsistent, Is.EqualTo(1));
                await remote.Database.ExecuteSqlRawAsync("UPDATE audit.AuditExecutionLinks SET Channel = N'ENTITY' WHERE Channel = N'entity'");
                Assert.That((await Read(CoverageSet.DestinationLinks)).Misplaced, Is.EqualTo(1));
                await remote.Set<AuditEnvelopeIdentity>().ExecuteDeleteAsync();
                Assert.That((await Read(CoverageSet.DestinationEvents)).MissingReceipt, Is.EqualTo(1));
                Assert.That((await Read(CoverageSet.DestinationLogs)).MissingReceipt, Is.EqualTo(1));
                Assert.That((await Read(CoverageSet.DestinationLinks)).MissingReceipt, Is.EqualTo(2));
                await fault.RollbackAsync();
            }
            await Outbox(false, [Event()], source: producer);
            Assert.That((await Read(CoverageSet.DestinationQueue)).Misplaced, Is.EqualTo(1));
            Assert.That((await Read(CoverageSet.DestinationReceipts)).Misplaced, Is.EqualTo(1));
            Assert.That((await Read(CoverageSet.DestinationLinks)).Misplaced, Is.EqualTo(1));
            Assert.That((await Read(CoverageSet.SourceQueue)).MissingReceipt, Is.Zero);
        }
        finally { await origin.DropDisposableDatabase(); }
    }
}
