using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    private sealed class DeliverySession(bool source) : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            // Fresh non-pooled connections only, confined to the disposable catalog.
            await using var command = connection.CreateCommand();
            command.CommandText = source ? "EXECUTE AS USER = 'source_claim'" : "EXECUTE AS USER = 'entity_delivery'";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    [Test]
    public async Task DedicatedSourceRestrictedClaimRollsBackWhenReceiptInsertIsDenied()
    {
        var source = new EnvelopeIdentitySqlServerTests(rcsi);
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = budget.Token;
        try
        {
            await source.CreateEmptyAsync();
            await using var local = new AuditSourceDbContext(AuditSourceDbContext.SqlServerOptions(source._connection));
            await new AuditSourceSchemaRepository(local).EnsureProvisionedAsync(ct);
            var item = Event();
            await source.Outbox(false, [item], dedicated: true);
            await local.Database.ExecuteSqlRawAsync("""
                CREATE USER source_claim WITHOUT LOGIN;
                GRANT SELECT ON audit.AuditOutbox TO source_claim;
                GRANT UPDATE ON OBJECT::audit.AuditOutbox (Status, LeaseOwner, LeaseExpiresAt) TO source_claim;
                GRANT SELECT ON audit.AuditOutboxOperations TO source_claim;
                """, ct);
            var server = await local.Database.SqlQueryRaw<string>(
                "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS [Value]").SingleAsync(ct);
            var target = new AuditInspectionTarget(server, source._database, "source_claim");
            var connection = new SqlConnectionStringBuilder(source._connection) { Pooling = false };
            var options = new DbContextOptionsBuilder<AuditSourceDbContext>(
                    AuditSourceDbContext.SqlServerOptions(connection.ConnectionString))
                .AddInterceptors(new DeliverySession(source: true), new DeliveryTargetInterceptor(target)).Options;
            await using var services = new ServiceCollection().AddSingleton(new OutboxStorage(target, null))
                .AddScoped(_ => new AuditSourceDbContext(options))
                .AddSingleton(TimeProvider.System).AddSingleton<IOutboxStateStore, OutboxStateStore>()
                .BuildServiceProvider();
            var state = services.GetRequiredService<IOutboxStateStore>();
            var operation = Guid.NewGuid();
            Task<OutboxOperationResult> Claim() => state.ClaimAsync(operation, 1, TimeSpan.FromMinutes(2), ct);
            var denied = await Assert.ThrowsAsync<DbUpdateException>(() => Claim());
            Assert.That((denied!.GetBaseException() as SqlException)?.Number, Is.EqualTo(229));
            Assert.That(await local.AuditOutbox.AnyAsync(x => x.Status == AuditOutboxStatus.Pending &&
                x.LeaseOwner == null && x.LeaseExpiresAt == null && x.AttemptCount == 0, ct), Is.True);
            Assert.That(await local.AuditOutboxOperations.AnyAsync(ct), Is.False);

            await local.Database.ExecuteSqlRawAsync("GRANT INSERT ON audit.AuditOutboxOperations TO source_claim", ct);
            var claimed = (await Claim()).Claims.Single();
            Assert.That((await Claim()).Claims.Single(), Is.EqualTo(claimed));
            Assert.That(await local.AuditOutboxOperations.CountAsync(ct), Is.EqualTo(1));
            await using var restricted = new AuditSourceDbContext(options);
            var permissions = await restricted.Database.SqlQueryRaw<int>("""
                SELECT HAS_PERMS_BY_NAME('audit.AuditOutbox','OBJECT','UPDATE','EnvelopeJson','COLUMN') AS [Value]
                UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditOutbox','OBJECT','DELETE')
                UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditOutboxOperations','OBJECT','DELETE')
                """).ToListAsync(ct);
            Assert.That(permissions, Is.All.Zero);
            Assert.That(await local.AuditOutbox.AnyAsync(x => x.Id == claimed.Id && x.Status == AuditOutboxStatus.InFlight &&
                x.LeaseOwner == claimed.Token && x.EnvelopeJson == claimed.EnvelopeJson, ct), Is.True);
        }
        finally { await source.DropDisposableDatabase(); }
    }

    [Test]
    public async Task DedicatedSourceBoundedBacklogIsolatesPoisonAndRecoversAfterDeniedRead()
    {
        var source = new EnvelopeIdentitySqlServerTests(rcsi);
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = budget.Token;
        try
        {
            await source.CreateEmptyAsync();
            await using var local = new AuditSourceDbContext(AuditSourceDbContext.SqlServerOptions(source._connection));
            await new AuditSourceSchemaRepository(local).EnsureProvisionedAsync(ct);
            // Grant the state store exactly the queue transitions used by Claim and Apply.
            // The delivery identity must not stage payloads or repair receipts.
            await local.Database.ExecuteSqlRawAsync("""
                CREATE USER source_claim WITHOUT LOGIN;
                GRANT SELECT ON audit.AuditOutbox TO source_claim;
                GRANT UPDATE ON OBJECT::audit.AuditOutbox
                    (Status, LeaseOwner, LeaseExpiresAt, CompletedAt, NextRetryAt, AttemptCount,
                     LastError, FailureCycleId, ResolutionId, FailureTenantId) TO source_claim;
                GRANT SELECT ON audit.AuditEnvelopeIdentities TO source_claim;
                GRANT SELECT, INSERT ON audit.AuditOutboxOperations TO source_claim;
                GRANT INSERT ON audit.AuditOutboxFailureHandoffs TO source_claim;
                """, ct);
            await using var destination = Context();
            await destination.Database.ExecuteSqlRawAsync("""
                CREATE USER entity_delivery WITHOUT LOGIN;
                GRANT SELECT, INSERT ON audit.AuditEnvelopeIdentities TO entity_delivery;
                GRANT INSERT ON audit.AuditLogs TO entity_delivery;
                """, ct);
            var server = await local.Database.SqlQueryRaw<string>(
                "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS [Value]").SingleAsync(ct);
            var origin = new AuditDeliveryEndpoint(FixtureRoute.SourceId, server, source._database, "source_claim");
            var target = new AuditDeliveryEndpoint(FixtureRoute.DestinationId, server, _database, "entity_delivery");
            var connection = new SqlConnectionStringBuilder(_connection) { Pooling = false };
            var rows = Enumerable.Range(0, 261).Select(_ => Event() with
            {
                Kind = AuditEnvelopeKind.EntityChange, ExplicitEventId = null, EventType = null, EntityId = Guid.NewGuid()
            }).ToArray();
            var tenant = rows[0].GovernanceIdentity!.TenantId;
            rows[6] = rows[6] with { GovernanceIdentity = new(Guid.NewGuid()) };
            var grant = new AuditDeliveryGrant(origin, target, [(tenant, AuditEnvelopeKind.EntityChange)],
                DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5), ct);
            var sourceConnection = new SqlConnectionStringBuilder(source._connection) { Pooling = false };
            // Adopting a database user without a login is fixture-only. Preserve the delivery
            // target guard on every command and the actual grant, processor and state store.
            var restrictedOptions = new DbContextOptionsBuilder<AuditSourceDbContext>(
                    AuditSourceDbContext.SqlServerOptions(sourceConnection.ConnectionString))
                .AddInterceptors(new DeliverySession(source: true), new DeliveryTargetInterceptor(origin.Target)).Options;
            await using var services = new ServiceCollection().AddLogging()
                .AddDbContext<AuditDbContext>(o => o.UseSqlServer(connection.ConnectionString)
                    .AddInterceptors(new DeliverySession(source: false)))
                .AddSingleton(TimeProvider.System).AddSingleton<IOutboxStateStore, OutboxStateStore>()
                .AddScoped<IAuditEntityBatchWriter, AuditEntityBatchWriter>()
                .AddSingleton(Mock.Of<IAuditEventBatchWriter>())
                .AddSplitAuditDelivery(sourceConnection.ConnectionString, origin, target, [tenant], _ => grant)
                .Replace(ServiceDescriptor.Scoped<AuditSourceDbContext>(_ => new AuditSourceDbContext(restrictedOptions)))
                .BuildServiceProvider();
            using var observer = new AuditOutboxQueueObserver();
            using var drainer = new AuditOutboxDrainer(services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<AuditOutboxDrainer>.Instance, Options.Create(new SecurityOptions
                {
                    OutboxDrainerBatchSize = 256, OutboxDrainerRetryBackoff = [TimeSpan.FromMilliseconds(1)],
                    OutboxDrainerBackoffJitterRatio = 0
                }), observer);
            async Task Drain(int expected)
            {
                await using var scope = services.CreateAsyncScope();
                var start = Stopwatch.GetTimestamp();
                var applied = await drainer.DrainBatchAsync(scope.ServiceProvider, ct);
                TestContext.Progress.WriteLine($"BACKLOG rcsi={rcsi} applied={applied} ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}");
                Assert.That(applied, Is.EqualTo(expected));
            }

            await source.Outbox(false, rows[..4], dedicated: true);
            await using (var scope = services.CreateAsyncScope())
            {
                var sourceReader = scope.ServiceProvider.GetRequiredService<AuditSourceDbContext>();
                var permissions = await sourceReader.Database.SqlQueryRaw<int>("""
                    SELECT HAS_PERMS_BY_NAME('audit.AuditOutbox','OBJECT','UPDATE','EnvelopeJson','COLUMN') AS [Value]
                    UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditOutbox','OBJECT','UPDATE','IdempotencyKey','COLUMN')
                    UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditOutbox','OBJECT','DELETE')
                    UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditOutbox','OBJECT','INSERT')
                    UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditEnvelopeIdentities','OBJECT','INSERT')
                    UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditEnvelopeIdentities','OBJECT','UPDATE')
                    UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditOutboxOperations','OBJECT','DELETE')
                    UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditOutboxFailureHandoffs','OBJECT','UPDATE')
                    """).ToListAsync(ct);
                Assert.That(permissions, Has.Count.EqualTo(8));
                Assert.That(permissions, Is.All.Zero);
                var restricted = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
                var denied = await Assert.ThrowsAsync<SqlException>(() => restricted.AuditLogs.AnyAsync(ct));
                Assert.That(denied!.Number, Is.EqualTo(229));
            }
            await Drain(4);
            Assert.That(await local.AuditOutbox.CountAsync(x => x.Status == AuditOutboxStatus.Pending &&
                x.AttemptCount == 1 && x.NextRetryAt != null, ct), Is.EqualTo(4));
            Assert.That(await destination.AuditLogs.AnyAsync(ct), Is.False);
            Assert.That(await destination.Set<AuditEnvelopeIdentity>().AnyAsync(ct), Is.False);

            foreach (var batch in rows[4..259].Chunk(64))
                await source.Outbox(false, batch, dedicated: true);
            // Only corrupt the synthetic queue. Keep the original local receipts as evidence.
            var bad = rows[4..7].Select(x => x.EnvelopeId).ToArray();
            Assert.That(await local.AuditOutbox.Where(x => x.IdempotencyKey == bad[0])
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.EnvelopeVersion, 999), ct), Is.EqualTo(1));
            Assert.That(await local.AuditOutbox.Where(x => x.IdempotencyKey == bad[1])
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.EnvelopeJson,
                    x => x.EnvelopeJson.Replace("Invoice", "Altered")), ct), Is.EqualTo(1));
            await destination.Database.ExecuteSqlRawAsync("GRANT SELECT ON audit.AuditLogs TO entity_delivery", ct);

            for (var i = 0; i < 2; i++)
            {
                await Drain(128);
                Assert.That(await local.AuditOutbox.CountAsync(x => x.Status == AuditOutboxStatus.Pending, ct),
                    Is.EqualTo(259 + i - 128 * (i + 1)));
                await source.Outbox(false, [rows[259 + i]], dedicated: true);
            }
            await Drain(5);
            await Drain(0);
            var good = rows.Select(x => x.EnvelopeId).Except(bad).ToArray();
            var failures = await local.AuditOutbox.Where(x => x.Status == AuditOutboxStatus.Failed)
                .Select(x => new { x.Id, x.IdempotencyKey, x.FailureTenantId, x.LastError, x.ResolutionId }).ToListAsync(ct);
            Assert.That(failures.Select(x => x.IdempotencyKey), Is.EquivalentTo(bad));
            Assert.That(failures.Single(x => x.IdempotencyKey == bad[0]).LastError, Is.EqualTo("unsupported_version"));
            Assert.That(failures.Single(x => x.IdempotencyKey == bad[2]).FailureTenantId,
                Is.EqualTo(rows[6].GovernanceIdentity!.TenantId));
            Assert.That(failures.All(x => x.ResolutionId == null), Is.True);
            Assert.That(await local.AuditOutboxFailureHandoffs.Where(x => x.Status == AuditOutboxHandoffStatus.Pending)
                .Select(x => x.OutboxRowId).ToArrayAsync(ct), Is.EquivalentTo(failures.Select(x => x.Id)));
            Assert.That(await local.AuditOutbox.Where(x => x.Status == AuditOutboxStatus.Completed && x.LeaseOwner == null)
                .Select(x => x.IdempotencyKey).ToArrayAsync(ct), Is.EquivalentTo(good));
            Assert.That(await local.Set<AuditEnvelopeIdentity>().Select(x => x.LogicalId).ToArrayAsync(ct),
                Is.EquivalentTo(rows.Select(x => x.EnvelopeId)));
            Assert.That(await destination.AuditLogs.Select(x => x.EnvelopeId).ToArrayAsync(ct), Is.EquivalentTo(good));
            Assert.That(await destination.Set<AuditEnvelopeIdentity>().Where(x => x.TenantId == tenant && x.Channel == "entity")
                .Select(x => x.LogicalId).ToArrayAsync(ct), Is.EquivalentTo(good));
            Assert.That(await destination.AuditOutbox.AnyAsync(ct), Is.False);
            Assert.That(await destination.Set<AuditExecutionLinkEntity>().AnyAsync(ct), Is.False);
        }
        finally { await source.DropDisposableDatabase(); }
    }
}
