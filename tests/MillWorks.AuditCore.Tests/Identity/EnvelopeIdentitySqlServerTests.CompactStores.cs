using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.Abstractions.Exceptions;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Options;
using MillWorks.AuditCore.EntityFramework.Repositories;
using MillWorks.AuditCore.EntityFramework.Sinks;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Identity;
using MillWorks.AuditCore.Services.Sinks.Recovery;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    private sealed class CompactModel(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder builder, DbContext context)
        {
            base.Customize(builder, context);
            var link = builder.Entity<AuditExecutionLinkEntity>();
            link.Property(x => x.TraceId).HasConversion(s => Decode(s!, 16), b => Convert.ToHexStringLower(b))
                .HasMaxLength(16).HasColumnType("binary(16)");
            link.Property(x => x.ServerSpanId).HasConversion(s => Decode(s!, 8), b => Convert.ToHexStringLower(b))
                .HasMaxLength(8).HasColumnType("binary(8)");
        }

        private static byte[] Decode(string hex, int length)
        {
            var bytes = Convert.FromHexString(hex);
            if (bytes.Length != length || Convert.ToHexStringLower(bytes) != hex) throw new FormatException();
            return bytes;
        }
    }

    private AuditDbContext CompactContext() => new(new DbContextOptionsBuilder<AuditDbContext>()
        .UseSqlServer(_connection).ReplaceService<IModelCustomizer, CompactModel>().Options);

    private static async Task PrepareEmptyLinks(DbContext db, bool compact)
    {
        await db.Database.ExecuteSqlRawAsync("""
            IF EXISTS (SELECT 1 FROM audit.AuditExecutionLinks) THROW 51000, 'Expected empty fixture', 1;
            DROP INDEX IX_AuditExecutionLinks_TenantId_TraceId_ServerSpanId ON audit.AuditExecutionLinks;
            ALTER TABLE audit.AuditExecutionLinks DROP COLUMN TraceId, ServerSpanId;
            """);
        await db.Database.ExecuteSqlRawAsync(compact
            ? "ALTER TABLE audit.AuditExecutionLinks ADD TraceId binary(16) NULL, ServerSpanId binary(8) NULL"
            : "ALTER TABLE audit.AuditExecutionLinks ADD TraceId nvarchar(32) NULL, ServerSpanId nvarchar(16) NULL");
        await db.Database.ExecuteSqlRawAsync("""
            CREATE INDEX IX_AuditExecutionLinks_TenantId_TraceId_ServerSpanId
            ON audit.AuditExecutionLinks(TenantId, TraceId, ServerSpanId)
            WHERE TraceId IS NOT NULL AND ServerSpanId IS NOT NULL;
            """);
    }

    private const string Parent = "00-000000000000000000000000000000ab-00000000000000cd-01";

    [Test]
    public async Task CompactDirectEventReplayPreservesOrigin()
    {
        var fixture = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            await fixture.CreateEmptyAsync();
            await using var db = fixture.CompactContext();
            await using (var schema = fixture.Context())
            {
                await schema.Database.MigrateAsync();
                await PrepareEmptyLinks(schema, true);
            }
            var item = Event();
            var tenant = item.GovernanceIdentity!.TenantId;
            var origin = AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status", Parent)!;
            var source = new Producer(tenant, origin);
            await fixture.Immediate(item, source, true);
            await fixture.Immediate(item, source, true);
            var changed = new Producer(tenant, AuditExecutionContext.TryCreate(origin.ExecutionId, origin.AttemptId, origin.OperationKey)!);
            var failure = await Assert.ThrowsAsync<AuditWriteException>(() => fixture.Immediate(item, changed, true));
            Assert.That(failure!.InnerException, Is.TypeOf<AuditIdentityConflictException>());
            var repo = new AuditExecutionLinkRepository(db, db);
            var id = item.ExplicitEventId!.Value;
            var link = await repo.FindAsync(tenant, "event", id, default);
            Assert.That(link?.TraceId, Is.EqualTo(Parent[3..35]));
            Assert.That(link!.ServerSpanId, Is.EqualTo(Parent[36..52]));
            Assert.That(await repo.FindAsync(Guid.NewGuid(), "event", id, default), Is.Null);
            Assert.That(await repo.FindAsync(tenant, "outbox", id, default), Is.Null);
            Assert.That(await db.AuditEvents.CountAsync(), Is.EqualTo(1));
            Assert.That(await db.Set<AuditEnvelopeIdentity>().CountAsync(), Is.EqualTo(1));
        }
        finally { await fixture.DropDisposableDatabase(); }
    }

    [Test]
    public async Task CompactDirectEntityReplayRepairsOnlyMissingProperties()
    {
        var fixture = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            await fixture.CreateEmptyAsync();
            await using (var schema = fixture.Context())
            {
                await schema.Database.MigrateAsync();
                await PrepareEmptyLinks(schema, true);
            }
            await using var db = fixture.CompactContext();
            var item = Event() with
            {
                Kind = AuditEnvelopeKind.EntityChange, ExplicitEventId = null, EventType = null,
                EntityId = Guid.NewGuid(),
                PropertyChanges = [new("Amount", "1", "2"), new("Status", "draft", "issued")]
            };
            var id = item.EnvelopeId;
            var tenant = item.GovernanceIdentity!.TenantId;
            var origin = AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status", Parent)!;
            var source = new Producer(tenant, origin);
            var repo = new AuditExecutionLinkRepository(db, db);
            var logs = db.AuditLogs.AsNoTracking().Where(x => x.EnvelopeId == id);
            await fixture.Immediate(item, source, true);
            var link = await repo.FindAsync(tenant, "entity", id, default);
            Assert.That(link?.TraceId, Is.EqualTo(Parent[3..35]));
            Assert.That(link!.ServerSpanId, Is.EqualTo(Parent[36..52]));
            Assert.That(await repo.FindAsync(Guid.NewGuid(), "entity", id, default), Is.Null);
            Assert.That(await repo.FindAsync(tenant, "event", id, default), Is.Null);
            await fixture.Immediate(item, source, true);
            Assert.That(await logs.CountAsync(), Is.EqualTo(2));

            // Simulate partial fan-out loss in the disposable database.
            Assert.That(await logs.Where(x => x.PropertyName == "Status").ExecuteDeleteAsync(), Is.EqualTo(1));
            var changed = item with { PropertyChanges = [new("Amount", "1", "9"), new("Status", "draft", "issued")] };
            var other = new Producer(tenant, AuditExecutionContext.TryCreate(origin.ExecutionId, origin.AttemptId, origin.OperationKey)!);
            foreach (var (candidate, producer) in new[] { (changed, source), (item, other) })
            {
                var error = await Assert.ThrowsAsync<AuditWriteException>(() => fixture.Immediate(candidate, producer, true));
                Assert.That(error!.InnerException, Is.TypeOf<AuditIdentityConflictException>());
                Assert.That(await logs.CountAsync(), Is.EqualTo(1));
            }
            await fixture.Immediate(item, source, true);
            var values = await logs.ToDictionaryAsync(x => x.PropertyName!, x => x.NewValue);
            Assert.That(values["Amount"], Is.EqualTo("2"));
            Assert.That(values["Status"], Is.EqualTo("issued"));
            Assert.That((await repo.FindAsync(tenant, "entity", id, default))!.AcceptedAt, Is.EqualTo(link.AcceptedAt));
            Assert.That(await repo.ExpireAsync(tenant, "entity", DateTimeOffset.MaxValue, 1, default), Is.EqualTo(1));
            await fixture.Immediate(item, source, true);
            Assert.That(await db.Set<AuditExecutionLinkEntity>().CountAsync(), Is.Zero);
            Assert.That(await db.Set<AuditEnvelopeIdentity>().CountAsync(), Is.EqualTo(1));
            Assert.That(await logs.CountAsync(), Is.EqualTo(2));
        }
        finally { await fixture.DropDisposableDatabase(); }
    }

    [Test]
    public async Task CompactDedicatedCrossWriterReplay()
    {
        var fixture = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            await fixture.CreateEmptyAsync();
            var options = AuditSourceDbContext.SqlServerOptions(fixture._connection);
            await using var schema = new AuditSourceDbContext(options);
            var provision = new AuditSourceSchemaRepository(schema);
            await provision.EnsureProvisionedAsync(default);
            await PrepareEmptyLinks(schema, true);
            await provision.VerifyAsync(default);
            var placement = await fixture.PlacementFor(schema);
            var mapped = new DbContextOptionsBuilder<AuditSourceDbContext>(options)
                .ReplaceService<IModelCustomizer, CompactModel>().AddInterceptors(placement.Producer).Options;
            var item = Event();
            var tenant = item.GovernanceIdentity!.TenantId;
            var source = new Producer(tenant, AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status", Parent)!);
            async Task Write(bool raw, AuditEnvelope envelope, bool rollback = false)
            {
                await using DbContext db = raw ? fixture.RawConsumer() : new AuditSourceDbContext(mapped);
                await using var tx = await db.Database.BeginTransactionAsync();
                var accessor = new ConsumerDbContextAccessor();
                using var bound = accessor.SetCurrent(db);
                await PublicationSink(accessor, placement, source, true).PublishAsync(envelope);
                await db.SaveChangesAsync();
                if (rollback) await tx.RollbackAsync();
                else await tx.CommitAsync();
            }
            foreach (var raw in new[] { false, true })
            {
                await Write(raw, Event(), true);
                await Write(raw, item);
                await Write(!raw, item);
                item = Event();
            }
            await using var local = new AuditSourceDbContext(mapped);
            await using var remote = Context();
            var repo = new AuditExecutionLinkRepository(remote, local);
            var rows = await local.AuditOutbox.AsNoTracking().ToListAsync();
            Assert.That(rows.Count, Is.EqualTo(2));
            Assert.That(await local.Set<AuditEnvelopeIdentity>().CountAsync(), Is.EqualTo(2));
            Assert.That(await local.Set<AuditExecutionLinkEntity>().CountAsync(), Is.EqualTo(2));
            foreach (var row in rows)
            {
                var key = row.IdempotencyKey;
                var link = await repo.FindAsync(tenant, "outbox", key, default);
                Assert.That(link?.TraceId, Is.EqualTo(Parent[3..35]));
                Assert.That(link!.ServerSpanId, Is.EqualTo(Parent[36..52]));
                Assert.That(await repo.FindAsync(Guid.NewGuid(), "outbox", key, default), Is.Null);
            }
            Assert.That(await remote.AuditOutbox.AnyAsync(), Is.False);
            Assert.That(await remote.Set<AuditExecutionLinkEntity>().AnyAsync(), Is.False);
        }
        finally { await fixture.DropDisposableDatabase(); }
    }

    private BareContext RawConsumer() => new(new DbContextOptionsBuilder<BareContext>().UseSqlServer(_connection).Options);

    private async Task<OutboxStorage> PlacementFor(AuditSourceDbContext schema)
    {
        var server = await schema.Database.SqlQueryRaw<string>(
            "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS [Value]").SingleAsync();
        return new OutboxStorage(new AuditInspectionTarget(server, _database, "delivery_only"), "dbo");
    }

    private static TransactionalOutboxSink PublicationSink(ConsumerDbContextAccessor accessor, OutboxStorage placement,
        Producer source, bool compact)
    {
        var writer = new AuditOutboxWriter(accessor, Options.Create(new EntityFrameworkOptions()),
            NullLogger<AuditOutboxWriter>.Instance, placement) { CompactOriginIds = compact };
        return new TransactionalOutboxSink(writer, NullLogger<TransactionalOutboxSink>.Instance,
            TestAuditWriteAuthorization.Instance, source);
    }
}
