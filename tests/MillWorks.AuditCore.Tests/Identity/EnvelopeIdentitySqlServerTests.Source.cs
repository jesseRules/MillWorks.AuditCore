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
using Microsoft.Extensions.Configuration;
using MillWorks.AuditCore.AspNetCore.Extensions;
using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;
using MillWorks.AuditCore.Services.Database.Options;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Processing;
using MillWorks.AuditCore.Services.Sinks.Recovery;
using MillWorks.AuditCore.Services.Sinks.Writers;
using MillWorks.AuditCore.Services.Telemetry;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    [Test]
    public async Task DedicatedSourceInspectionNeverProvisionsOrAdoptsPopulatedStores()
    {
        var source = new EnvelopeIdentitySqlServerTests(rcsi);
        var target = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            await source.CreateEmptyAsync();
            await target.CreateEmptyAsync();
            await using var local = new AuditSourceDbContext(AuditSourceDbContext.SqlServerOptions(source._connection));
            await using var destination = new AuditDbContext(new DbContextOptionsBuilder<AuditDbContext>()
                .UseSqlServer(target._connection, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "audit")).Options);
            var inspection = new SplitStoreInspectionRepository(local, destination);
            var server = await local.Database.SqlQueryRaw<string>(
                "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS [Value]").SingleAsync();
            var expectedSource = new AuditInspectionTarget(server, source._database, "dbo");
            var expectedDestination = new AuditInspectionTarget(server, target._database, "dbo");
            Task Inspect() => inspection.VerifyFreshPairAsync(expectedSource, expectedDestination, default);

            await Assert.ThrowsAsync<InvalidOperationException>(Inspect);
            Assert.That(await local.Database.GetAppliedMigrationsAsync(), Is.Empty);
            await new AuditSourceSchemaRepository(local).EnsureProvisionedAsync(default);
            await Assert.ThrowsAsync<InvalidOperationException>(Inspect);
            Assert.That(await destination.Database.GetAppliedMigrationsAsync(), Is.Empty);
            await destination.Database.MigrateAsync();
            await using var wrongHistory = target.Context();
            await Assert.ThrowsAsync<InvalidOperationException>(() => new SplitStoreInspectionRepository(local, wrongHistory)
                .VerifyFreshPairAsync(expectedSource, expectedDestination, default));
            var start = Stopwatch.GetTimestamp();
            await Inspect();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            TestContext.Progress.WriteLine($"INSPECT rcsi={rcsi} freshPairMs={elapsed:F3}");
            await using (var fault = await destination.Database.BeginTransactionAsync())
            {
                await destination.Database.ExecuteSqlRawAsync("CREATE TABLE [audit].[UnexpectedEvidence] (Id int NOT NULL)");
                await Assert.ThrowsAsync<InvalidOperationException>(Inspect);
                await fault.RollbackAsync();
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                inspection.VerifyFreshPairAsync(expectedDestination, expectedSource, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                inspection.VerifyFreshPairAsync(expectedSource with { Server = "other-" + server }, expectedDestination, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                inspection.VerifyFreshPairAsync(expectedSource, expectedDestination with { Principal = "other" }, default));

            var tenant = Guid.NewGuid();
            var key = Guid.NewGuid();
            AuditExecutionLinkEntity Link(string channel) => new()
            {
                TenantId = tenant, LogicalId = key, Channel = channel, OperationKey = "invoice.status",
                ExecutionId = Guid.NewGuid(), AttemptId = Guid.NewGuid(), EnvelopeId = Guid.NewGuid(),
                AcceptedAt = DateTimeOffset.UtcNow
            };
            await using (var fault = await local.Database.BeginTransactionAsync())
            {
                local.Add(Link("outbox"));
                await local.SaveChangesAsync();
                await Assert.ThrowsAsync<InvalidOperationException>(Inspect);
                await fault.RollbackAsync();
                local.ChangeTracker.Clear();
            }
            await Inspect();
            var remote = Link("outbox");
            var direct = Link("event");
            destination.AddRange(remote, direct);
            await destination.SaveChangesAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(Inspect);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddMillWorksAudit(builder =>
            {
                builder.Options.Environment = "Development";
                builder.UseEntityFramework(ef => ef.ConnectionString = target._connection);
            });
            services.AddSingleton<OutboxStorage>();
            services.AddScoped(_ => new AuditSourceDbContext(AuditSourceDbContext.SqlServerOptions(source._connection)));
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var links = scope.ServiceProvider.GetRequiredService<IAuditExecutionLinkRepository>();
            Assert.That(await links.FindAsync(tenant, "outbox", key, default), Is.Null);
            Assert.That((await links.FindAsync(tenant, "event", key, default))?.ExecutionId, Is.EqualTo(direct.ExecutionId));
            var origin = Link("outbox");
            local.Add(origin);
            await local.SaveChangesAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(Inspect);
            Assert.That((await links.FindAsync(tenant, "outbox", key, default))?.ExecutionId, Is.EqualTo(origin.ExecutionId));
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(1);
            Assert.That(await links.ExpireAsync(Guid.NewGuid(), "outbox", cutoff, 1, default), Is.Zero);
            Assert.That(await links.ExpireAsync(tenant, "outbox", cutoff, 1, default), Is.EqualTo(1));
            Assert.That(await links.FindAsync(tenant, "outbox", key, default), Is.Null);
            Assert.That(await destination.Set<AuditExecutionLinkEntity>().CountAsync(), Is.EqualTo(2));
        }
        finally
        {
            await target.DropDisposableDatabase();
            await source.DropDisposableDatabase();
        }
    }

    [Test]
    public async Task DedicatedSourcePreservesSharedHistoryAndRejectsAmbiguousSelection()
    {
        await Outbox(false, [Event()]);
        await using var shared = Context();
        Assert.That(shared.Database.HasPendingModelChanges(), Is.False);
        var history = await shared.Database.GetAppliedMigrationsAsync();
        var id = await shared.AuditOutbox.Select(x => x.Id).SingleAsync();
        await using var existing = new AuditSourceDbContext(AuditSourceDbContext.SqlServerOptions(_connection));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AuditSourceSchemaRepository(existing).EnsureProvisionedAsync(default));
        Assert.That(await shared.Database.GetAppliedMigrationsAsync(), Is.EqualTo(history));
        Assert.That(await shared.AuditOutbox.Select(x => x.Id).SingleAsync(), Is.EqualTo(id));
        Assert.That(await existing.Database.GetAppliedMigrationsAsync(), Is.Empty);
        await using var incorrect = new AuditSourceDbContext(new DbContextOptionsBuilder<AuditSourceDbContext>()
            .UseSqlServer(_connection).Options);
        Assert.Throws<InvalidOperationException>(() => _ = incorrect.Model);
        await using var missing = new ServiceCollection().AddSingleton<OutboxStorage>()
            .AddDbContext<AuditDbContext>(o => o.UseSqlServer(_connection)).BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => OutboxStorage.Resolve(missing));
    }

    [Test]
    public async Task DedicatedSourceMigrationDeliveryAndReconciliation()
    {
        var source = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            await source.CreateEmptyAsync();
            var options = AuditSourceDbContext.SqlServerOptions(source._connection);
            await using var local = new AuditSourceDbContext(options);
            var schema = new AuditSourceSchemaRepository(local);
            var start = Stopwatch.GetTimestamp();
            await schema.EnsureProvisionedAsync(default);
            var provision = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.That(local.Database.HasPendingModelChanges(), Is.False);
            Assert.That(await local.Database.GetAppliedMigrationsAsync(), Is.EqualTo(local.Database.GetMigrations()));
            Assert.That(await local.Database.SqlQueryRaw<string>(
                "SELECT name AS [Value] FROM sys.tables WHERE schema_id=SCHEMA_ID(N'audit')").ToListAsync(), Is.EquivalentTo(new[]
            {
                AuditSourceDbContext.HistoryTable, "AuditOutbox", "AuditOutboxOperations", "AuditOutboxFailureHandoffs",
                "AuditOutboxResolutions", "AuditExecutionLinks", "AuditEnvelopeIdentities"
            }));
            await using (var fault = await local.Database.BeginTransactionAsync())
            {
                await local.Database.ExecuteSqlRawAsync(
                    "ALTER TABLE audit.AuditExecutionLinks NOCHECK CONSTRAINT CK_AuditExecutionLinks_SourceChannel");
                await Assert.ThrowsAsync<InvalidOperationException>(() => schema.EnsureProvisionedAsync(default));
                await fault.RollbackAsync();
            }
            var changes = Enumerable.Range(0, 4).Select(_ => Event() with
            {
                Kind = AuditEnvelopeKind.EntityChange, ExplicitEventId = null, EventType = null, EntityId = Guid.NewGuid()
            }).ToArray();
            changes[0] = changes[0] with { PropertyChanges = [new("Amount", "1", "2"), new("Status", "draft", "issued")] };
            var ids = changes.Select(x => x.EnvelopeId).ToArray();
            var tenant = changes[0].GovernanceIdentity!.TenantId;
            var origin = new Producer(tenant, AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status")!);
            await source.Outbox(false, changes, rollback: true, source: origin, dedicated: true);
            Assert.That(await local.AuditOutbox.AnyAsync(), Is.False);
            Assert.That(await local.Set<AuditEnvelopeIdentity>().AnyAsync(), Is.False);
            Assert.That(await local.Set<AuditExecutionLinkEntity>().AnyAsync(), Is.False);
            await source.Outbox(false, changes, source: origin, dedicated: true);
            await schema.EnsureProvisionedAsync(default);
            Assert.That(await local.Set<AuditExecutionLinkEntity>().CountAsync(), Is.EqualTo(4));

            await using var destination = Context();
            var reconcile = new CustodyReconciliation(new CustodyEvidenceRepository(local, destination));
            Assert.That((await reconcile.CompareAsync(tenant, ids, default)).Values, Is.All.EqualTo(CustodyFinding.PendingWithoutReceipt));
            Assert.That((await reconcile.CompareAsync(Guid.NewGuid(), ids, default)).Values, Is.All.EqualTo(CustodyFinding.Unverified));
            await using var services = new ServiceCollection().AddSingleton<OutboxStorage>()
                .AddScoped(_ => new AuditSourceDbContext(options))
                .AddDbContext<AuditDbContext>(o => o.UseSqlServer(_connection))
                .AddSingleton(TimeProvider.System).AddSingleton<IOutboxStateStore, OutboxStateStore>()
                .AddScoped<IAuditBatchProcessor>(sp => new SplitDeliveryProcessor(
                    new DeliveryEvidenceRepository(sp.GetRequiredService<AuditSourceDbContext>()),
                    new AuditBatchProcessor(new AuditEntityBatchWriter(sp.GetRequiredService<IServiceScopeFactory>(),
                        NullLogger<AuditEntityBatchWriter>.Instance), Mock.Of<IAuditEventBatchWriter>(),
                        TimeProvider.System, NullLogger<AuditBatchProcessor>.Instance), [tenant], FixtureRoute, new FixtureDeliveryAuthority()))
                .BuildServiceProvider();
            var factory = services.GetRequiredService<IServiceScopeFactory>();
            using var observer = new AuditOutboxQueueObserver();
            using var drainer = new AuditOutboxDrainer(factory, NullLogger<AuditOutboxDrainer>.Instance,
                Options.Create(new SecurityOptions { OutboxDrainerBatchSize = 4 }), observer);
            await using var scope = services.CreateAsyncScope();
            var db = OutboxStorage.Resolve(scope.ServiceProvider);
            Assert.That((await AuditOutboxDrainer.ComputeQueueDepthAsync(db, DateTimeOffset.UtcNow, default)).Pending, Is.EqualTo(4));
            start = Stopwatch.GetTimestamp();
            Assert.That(await drainer.DrainBatchAsync(scope.ServiceProvider, default), Is.EqualTo(4));
            var delivery = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            var findings = await reconcile.CompareAsync(tenant, ids, default);
            var comparison = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.That(findings.Values, Is.All.EqualTo(CustodyFinding.Matched));
            Assert.That(await local.AuditOutbox.CountAsync(x => x.Status == AuditOutboxStatus.Completed), Is.EqualTo(4));
            Assert.That(await local.AuditOutboxOperations.CountAsync(), Is.EqualTo(2));
            Assert.That(await destination.AuditOutbox.AnyAsync(), Is.False);
            Assert.That(await destination.AuditLogs.Select(x => x.EnvelopeId).ToArrayAsync(), Is.EquivalentTo(ids.Append(ids[0])));
            Assert.That(await destination.Set<AuditExecutionLinkEntity>().AnyAsync(), Is.False);
            // Roll back every diagnostic fault. Never rewrite receipt or migration history.
            await using (var fault = await destination.Database.BeginTransactionAsync())
            {
                await destination.AuditLogs.Where(x => x.EnvelopeId == ids[0] && x.PropertyName == "Status").ExecuteDeleteAsync();
                Assert.That((await reconcile.CompareAsync(tenant, ids, default))[ids[0]], Is.EqualTo(CustodyFinding.Unverified));
                await fault.RollbackAsync();
            }
            await using (var fault = await local.Database.BeginTransactionAsync())
            {
                var swapped = await local.AuditOutbox.Where(x => x.IdempotencyKey == ids[0]).Select(x => x.EnvelopeJson).SingleAsync();
                await local.AuditOutbox.Where(x => x.IdempotencyKey == ids[1]).ExecuteUpdateAsync(x => x.SetProperty(y => y.EnvelopeJson, swapped));
                Assert.That((await reconcile.CompareAsync(tenant, ids, default))[ids[1]], Is.EqualTo(CustodyFinding.Conflict));
                await fault.RollbackAsync();
            }
            Assert.That((await reconcile.CompareAsync(tenant, ids, default)).Values, Is.All.EqualTo(CustodyFinding.Matched));
            await Assert.ThrowsAsync<ArgumentException>(() => reconcile.CompareAsync(tenant, [ids[0], ids[0]], default));
            await Assert.ThrowsAsync<ArgumentException>(() => reconcile.CompareAsync(Guid.Empty, ids, default));
            var failed = changes[1] with { EnvelopeId = Guid.NewGuid(), EntityId = Guid.NewGuid() };
            await source.Outbox(false, [failed], source: origin, dedicated: true);
            var state = services.GetRequiredService<IOutboxStateStore>();
            var claim = (await state.ClaimAsync(Guid.NewGuid(), 1, TimeSpan.FromMinutes(1), default)).Claims.Single();
            var cycle = Guid.NewGuid();
            var failureChange = new OutboxChange(claim.Id, claim.Token, AuditOutboxStatus.Failed);
            await state.ApplyAsync(cycle, [failureChange], default);
            await state.ApplyAsync(cycle, [failureChange], default);
            Assert.That((await reconcile.CompareAsync(tenant, [failed.EnvelopeId], default))[failed.EnvelopeId],
                Is.EqualTo(CustodyFinding.FailedSource));
            var authority = new Mock<IAuditOutboxRecoveryAuthorization>();
            var permit = new Mock<IAuditOutboxRecoveryPermit>();
            permit.SetupGet(x => x.ActorId).Returns("automated:source-test");
            permit.SetupGet(x => x.TenantId).Returns(tenant);
            authority.Setup(x => x.AcquireAsync(It.Is<AuditOutboxRecoveryTarget>(t => t.RowId == claim.Id && t.TenantId == tenant),
                It.IsAny<AuditOutboxRecoveryAction>(), default)).ReturnsAsync(permit.Object);
            var recovery = new AuditOutboxRecovery(state, factory, authority.Object);
            var summary = await recovery.InspectAsync(claim.Id, tenant);
            Assert.That(summary!.PendingProjections, Is.EqualTo(1));
            Assert.That(summary.FailureCycleId, Is.EqualTo(cycle));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => recovery.InspectAsync(claim.Id, Guid.NewGuid()));
            Assert.That((await recovery.ReplayAsync(Guid.NewGuid(), claim.Id, tenant, Guid.NewGuid(), "stale")).Applied, Is.False);
            Assert.That((await recovery.ReplayAsync(Guid.NewGuid(), claim.Id, tenant, cycle, "fixture")).Applied, Is.True);
            Assert.That(await drainer.DrainBatchAsync(scope.ServiceProvider, default), Is.EqualTo(1));
            Assert.That(await recovery.CleanupAsync(Guid.NewGuid(), claim.Id, tenant, cycle), Is.False);
            Assert.That(await local.AuditOutboxResolutions.CountAsync(), Is.EqualTo(1));
            Assert.That((await local.AuditOutboxFailureHandoffs.SingleAsync()).Status, Is.EqualTo(AuditOutboxHandoffStatus.Suppressed));
            Assert.That(await destination.AuditOutboxOperations.AnyAsync(), Is.False);
            Assert.That(await destination.AuditLogs.CountAsync(x => x.EnvelopeId == failed.EnvelopeId), Is.EqualTo(1));
            var receipt = await local.Set<AuditEnvelopeIdentity>().FirstAsync();
            local.Remove(receipt);
            await Assert.ThrowsAsync<InvalidOperationException>(() => local.SaveChangesAsync());
            local.ChangeTracker.Clear();
            local.Add(new AuditEnvelopeIdentity { Channel = "event", LogicalId = Guid.NewGuid(), TenantId = tenant });
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => local.SaveChangesAsync());
            Assert.That((failure!.InnerException as SqlException)?.Number, Is.EqualTo(547));
            TestContext.Progress.WriteLine($"SOURCE rcsi={rcsi} provisionMs={provision:F3} deliveryMs={delivery:F3} compareMs={comparison:F3}");
        }
        finally { await source.DropDisposableDatabase(); }
    }
}
