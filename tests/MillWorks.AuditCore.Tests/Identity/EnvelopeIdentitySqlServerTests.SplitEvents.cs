using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Interfaces;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories;
using MillWorks.AuditCore.Services.Core;
using MillWorks.AuditCore.Services.Database.Options;
using MillWorks.AuditCore.Services.Interfaces;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Identity;
using MillWorks.AuditCore.Services.Sinks.Processing;
using MillWorks.AuditCore.Services.Sinks.Recovery;
using MillWorks.AuditCore.Services.Sinks.Writers;
using MillWorks.AuditCore.Services.TamperDetection;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    [Test]
    public async Task SplitExplicitEventIntegrity()
    {
        var destination = new EnvelopeIdentitySqlServerTests(rcsi);
        using var rsa = RSA.Create(2048);
        var key = RandomNumberGenerator.GetBytes(32);
        TamperDetectionService Integrity(AuditDbContext db) => new(
            new AuditEventRepository(db), new AuditIntegrityRepository(db),
            Mock.Of<IAuditSecurityEventService>(), NullLogger<TamperDetectionService>.Instance,
            IntegrityTestCrypto.Hasher, IntegrityTestCrypto.CreateHmacSigner(key, "fixture-hmac"),
            IntegrityTestCrypto.CreateRsaSigner(rsa, "fixture-rsa"));

        var events = new[] { Event(), Event(), Event(), Event() };
        var ids = events.Select(x => x.ExplicitEventId!.Value).ToArray();
        var tenant = events[0].GovernanceIdentity!.TenantId;
        var origin = AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status")!;
        await Outbox(false, events, source: new Producer(tenant, origin));
        await using var local = Context();
        await local.Database.ExecuteSqlRawAsync("""
            CREATE USER source_claim WITHOUT LOGIN;
            GRANT SELECT ON audit.AuditOutbox TO source_claim;
            GRANT UPDATE ON OBJECT::audit.AuditOutbox
                (Status, LeaseOwner, LeaseExpiresAt, CompletedAt, NextRetryAt, AttemptCount,
                 LastError, FailureCycleId, ResolutionId) TO source_claim;
            GRANT SELECT ON audit.AuditEnvelopeIdentities TO source_claim;
            GRANT SELECT, INSERT ON audit.AuditOutboxOperations TO source_claim;
            """);
        var server = await local.Database.SqlQueryRaw<string>(
            "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS [Value]").SingleAsync();
        var sourceConnection = new SqlConnectionStringBuilder(_connection) { Pooling = false };
        await using var services = new ServiceCollection().AddDbContext<AuditDbContext>(o => o
            .UseSqlServer(sourceConnection.ConnectionString)
            .AddInterceptors(new DeliverySession(source: true),
                new DeliveryTargetInterceptor(new AuditInspectionTarget(server, _database, "source_claim"))))
            .BuildServiceProvider();
        await using var readScope = services.CreateAsyncScope();
        var evidence = new DeliveryEvidenceRepository(readScope.ServiceProvider.GetRequiredService<AuditDbContext>());
        var state = new OutboxStateStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var claims = (await state.ClaimAsync(Guid.NewGuid(), 4, TimeSpan.FromMinutes(2), default)).Claims;
        Assert.That(claims, Has.Length.EqualTo(4));
        var rows = claims.Select(x => new ClaimedOutboxRow
        {
            RowId = x.Id, LeaseToken = x.Token, AttemptCount = x.AttemptCount, CreatedAt = x.CreatedAt,
            Envelope = QueuedEnvelopeValidator.Read(x.EnvelopeJson, x.EnvelopeVersion)
        }).ToArray();

        async Task<double> Deliver(ClaimedOutboxRow[] input, RowStatus expected)
        {
            // A non-pooled session confines EXECUTE AS to this one disposable catalog.
            var target = new SqlConnectionStringBuilder(destination._connection) { Pooling = false };
            await using var db = new AuditDbContext(new DbContextOptionsBuilder<AuditDbContext>()
                .UseSqlServer(target.ConnectionString).Options);
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("EXECUTE AS USER = 'fixture_delivery'");
            var grants = await db.Database.SqlQueryRaw<int>("""
                SELECT HAS_PERMS_BY_NAME('audit.AuditOutbox', 'OBJECT', 'INSERT') AS [Value]
                UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditExecutionLinks', 'OBJECT', 'INSERT')
                UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditEvents', 'OBJECT', 'DELETE')
                UNION ALL SELECT HAS_PERMS_BY_NAME('audit.AuditIntegrity', 'OBJECT', 'UPDATE')
                """).ToListAsync();
            Assert.That(grants, Is.All.Zero);
            var logger = new AuditLogger(NullLogger<AuditLogger>.Instance, Mock.Of<IAuditEventFactory>(),
                new AuditEventRepository(db), db, Mock.Of<IAuditContext>(), new PassThroughAuditFieldRedactor(),
                Integrity(db), securityOptions: Options.Create(new SecurityOptions
                    { EnableTamperDetection = true, EnableBatchedIntegrityWrites = false }));
            var writer = new AuditEventBatchWriter(logger, NullLogger<AuditEventBatchWriter>.Instance);
            var processor = new AuditBatchProcessor(Mock.Of<IAuditEntityBatchWriter>(), writer,
                TimeProvider.System, NullLogger<AuditBatchProcessor>.Instance);

            // Check that the destination catalog cannot substitute for the trusted source.
            if (expected == RowStatus.Succeeded)
            {
                await using var wrong = destination.Context();
                var wrongRoute = new SplitDeliveryProcessor(new DeliveryEvidenceRepository(wrong), processor,
                    [tenant], FixtureRoute, new FixtureDeliveryAuthority());
                var rejected = await wrongRoute.ProcessBatchAsync(input, default);
                Assert.That(rejected.Outcomes.Select(x => x.Status), Is.All.EqualTo(RowStatus.Failed));
            }

            // The conflict control deliberately probes the underlying destination ledger.
            IAuditBatchProcessor delivery = expected == RowStatus.Failed ? processor :
                new SplitDeliveryProcessor(evidence, processor, [tenant], FixtureRoute, new FixtureDeliveryAuthority());
            var started = Stopwatch.GetTimestamp();
            var result = await delivery.ProcessBatchAsync(input, default);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Assert.That(result.Outcomes.Select(x => x.RowId), Is.EquivalentTo(input.Select(x => x.RowId)));
            foreach (var outcome in result.Outcomes)
            {
                Assert.That(outcome.Status, Is.EqualTo(expected), outcome.Exception?.Message);
                if (expected == RowStatus.RetryLater)
                {
                    var error = outcome.Exception?.GetBaseException() as SqlException;
                    Assert.That(error?.Number, Is.EqualTo(229), outcome.Exception?.Message);
                    Assert.That(error!.Message, Does.Contain("AuditIntegrity"));
                }
                if (expected == RowStatus.Failed)
                    Assert.That(outcome.Exception, Is.TypeOf<AuditIdentityConflictException>());
            }
            return elapsed;
        }

        try
        {
            await destination.CreateDisposableDatabase();
            await destination.Reset();
            await using var admin = destination.Context();
            await admin.Database.ExecuteSqlRawAsync("""
                CREATE USER fixture_delivery WITHOUT LOGIN;
                GRANT SELECT, INSERT ON audit.AuditEnvelopeIdentities TO fixture_delivery;
                GRANT SELECT, INSERT ON audit.AuditEvents TO fixture_delivery;
                GRANT SELECT ON audit.AuditIntegrity TO fixture_delivery;
                GRANT VIEW DEFINITION ON audit.AuditOutbox TO fixture_delivery;
                GRANT VIEW DEFINITION ON audit.AuditExecutionLinks TO fixture_delivery;
                """);
            var denied = await Deliver(rows, RowStatus.RetryLater);
            Assert.That(await admin.AuditEvents.AnyAsync(), Is.False);
            Assert.That(await admin.Set<AuditEnvelopeIdentity>().AnyAsync(), Is.False);
            Assert.That(await admin.Set<AuditIntegrityEntity>().AnyAsync(), Is.False);
            Assert.That(await local.AuditOutbox.CountAsync(x => x.Status == AuditOutboxStatus.InFlight), Is.EqualTo(4));

            await admin.Database.ExecuteSqlRawAsync("GRANT INSERT ON audit.AuditIntegrity TO fixture_delivery");
            var accepted = await Deliver(rows, RowStatus.Succeeded);
            var comparison = new CustodyReconciliation(new CustodyEvidenceRepository(local, admin));
            Assert.That((await comparison.CompareAsync(tenant, ids, default)).Values, Is.All.EqualTo(CustodyFinding.AwaitingAcknowledgement));
            var replay = await Deliver(rows, RowStatus.Duplicate);
            var foreign = new ClaimedOutboxRow
            {
                RowId = rows[0].RowId, CreatedAt = rows[0].CreatedAt, AttemptCount = 1,
                Envelope = rows[0].Envelope with { GovernanceIdentity = new AuditGovernanceIdentity(Guid.NewGuid()) }
            };
            await Deliver([foreign], RowStatus.Failed);
            Assert.That(await local.AuditOutbox.AnyAsync(x => x.CompletedAt != null), Is.False);
            var operation = Guid.NewGuid();
            var changes = claims.Select(x => new OutboxChange(x.Id, x.Token, AuditOutboxStatus.Completed)).ToArray();
            Task<OutboxOperationResult> Acknowledge() => state.ApplyAsync(operation, changes, default);
            // Destination already committed. Losing source receipt authority must roll back
            // every local completion, leaving the same operation and leases retryable.
            await local.Database.ExecuteSqlRawAsync("REVOKE INSERT ON audit.AuditOutboxOperations FROM source_claim");
            var deniedAck = await Assert.ThrowsAsync<DbUpdateException>(() => Acknowledge());
            Assert.That((deniedAck!.GetBaseException() as SqlException)?.Number, Is.EqualTo(229));
            Assert.That(await local.AuditOutboxOperations.AnyAsync(x => x.Id == operation), Is.False);
            var pending = await local.AuditOutbox.AsNoTracking().Where(x => x.Status == AuditOutboxStatus.InFlight &&
                x.CompletedAt == null).Select(x => new { x.Id, x.LeaseOwner }).ToListAsync();
            Assert.That(pending.Select(x => (x.Id, x.LeaseOwner)), Is.EquivalentTo(claims.Select(x => (x.Id, x.Token))));
            Assert.That((await comparison.CompareAsync(tenant, ids, default)).Values,
                Is.All.EqualTo(CustodyFinding.AwaitingAcknowledgement));
            await local.Database.ExecuteSqlRawAsync("GRANT INSERT ON audit.AuditOutboxOperations TO source_claim");
            var applied = await Acknowledge();
            Assert.That((await Acknowledge()).Applied, Is.EquivalentTo(applied.Applied));
            Assert.That(await local.AuditOutboxOperations.CountAsync(x => x.Id == operation), Is.EqualTo(1));
            Assert.That(applied.Applied, Is.EquivalentTo(claims.Select(x => x.Id)));
            Assert.That((await comparison.CompareAsync(tenant, ids, default)).Values, Is.All.EqualTo(CustodyFinding.Matched));
            Assert.That(await local.AuditEvents.AnyAsync(), Is.False);
            Assert.That(await local.Set<AuditIntegrityEntity>().AnyAsync(), Is.False);
            Assert.That(await local.Set<AuditExecutionLinkEntity>().Where(x => x.Channel == "outbox" &&
                x.TenantId == tenant && x.ExecutionId == origin.ExecutionId).Select(x => x.LogicalId).ToListAsync(),
                Is.EquivalentTo(ids));
            Assert.That(await admin.Set<AuditExecutionLinkEntity>().AnyAsync(), Is.False);
            Assert.That(await admin.AuditEvents.Where(x => x.TenantId == tenant).Select(x => x.EventId).ToListAsync(),
                Is.EquivalentTo(ids));
            Assert.That(await admin.Set<AuditEnvelopeIdentity>().Where(x => x.TenantId == tenant && x.Channel == "event")
                .Select(x => x.LogicalId).ToListAsync(), Is.EquivalentTo(ids));
            Assert.That(await admin.Set<AuditIntegrityEntity>().Select(x => x.EventId).ToListAsync(), Is.EquivalentTo(ids));
            await using var reader = destination.Context();
            var start = Stopwatch.GetTimestamp();
            var check = await Integrity(reader).VerifyChainIntegrityAsync(AuditChainScope.ForTenant(tenant));
            var verify = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.That(check.EventsChecked, Is.EqualTo(4));
            Assert.That(check.ChainBroken, Is.False);
            Assert.That(check.IsValid, Is.True);
            TestContext.Progress.WriteLine($"EVENTS rcsi={rcsi} deniedMs={denied:F3} acceptedMs={accepted:F3} replayMs={replay:F3} verifyMs={verify:F3}");
        }
        finally { await destination.DropDisposableDatabase(); }
    }
}
