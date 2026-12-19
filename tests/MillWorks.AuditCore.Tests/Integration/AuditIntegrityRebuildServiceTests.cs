using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Canonicalization;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories;
using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;
using MillWorks.AuditCore.Services.Core;
using MillWorks.AuditCore.Services.Database.Options;
using MillWorks.AuditCore.Services.Interfaces;
using MillWorks.AuditCore.Services.TamperDetection;
using MillWorks.AuditCore.Services.TamperDetection.Interfaces;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Integration;

/// <summary>
/// Rebuilding the integrity chains from stored events, against SQLite with the real repositories and
/// <see cref="TamperDetectionService"/>: records written before per-tenant chains are replaced by
/// records in each event's own chain, events are untouched, and a second run does nothing.
/// </summary>
[TestFixture]
[Category("Integration")]
public sealed class AuditIntegrityRebuildServiceTests : SqliteIntegrationFixture
{
    private static readonly Guid TenantA = Guid.Parse("a0000000-0000-0000-0000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("b0000000-0000-0000-0000-00000000000b");
    private static readonly byte[] HmacKey = "integrity-rebuild-test-hmac-key-0123456789"u8.ToArray();
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Rebuild_MovesEveryEventIntoItsOwnChain_AndEveryChainVerifies()
    {
        // Old layout: one global sequence in the system chain, whatever the event's tenant.
        var events = await SeedLegacyAsync(TenantA, null, TenantB, TenantA, null, TenantA);
        await using var provider = CreateProvider();

        var result = await CreateRebuild(provider).RebuildLegacyChainsAsync(batchSize: 4);

        using var context = CreateContext();
        var rows = await context.AuditIntegrity.AsNoTracking().ToListAsync();
        var byEvent = rows.ToDictionary(static row => row.EventId);
        await using var scope = provider.CreateAsyncScope();
        var verifier = scope.ServiceProvider.GetRequiredService<ITamperDetectionService>();
        var chainA = await verifier.VerifyChainIntegrityAsync(AuditChainScope.ForTenant(TenantA));
        var chainB = await verifier.VerifyChainIntegrityAsync(AuditChainScope.ForTenant(TenantB));
        var system = await verifier.VerifyChainIntegrityAsync(AuditChainScope.System);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(result.LegacyRecordsRemoved, Is.EqualTo(6));
            Assert.That(result.EventsRechained, Is.EqualTo(6));
            Assert.That(result.ChainsWritten, Is.EqualTo(3));
            Assert.That(rows, Has.Count.EqualTo(6));
            Assert.That(rows.Select(static row => row.AlgorithmVersion),
                Is.All.EqualTo(AuditCanonicalizer.CurrentVersion));
            foreach (var auditEvent in events)
            {
                Assert.That(byEvent[auditEvent.EventId].ChainId,
                    Is.EqualTo(AuditChainScope.ForEvent(auditEvent.TenantId).ChainId));
            }

            // Oldest event first within each chain.
            Assert.That(SequenceOf(byEvent, events, TenantA), Is.EqualTo(new long[] { 1, 2, 3 }));
            Assert.That(SequenceOf(byEvent, events, TenantB), Is.EqualTo(new long[] { 1 }));
            Assert.That(SequenceOf(byEvent, events, null), Is.EqualTo(new long[] { 1, 2 }));

            Assert.That(chainA.ChainBroken, Is.False);
            Assert.That(chainA.TamperedEvents, Is.Empty);
            Assert.That(chainA.TotalEvents, Is.EqualTo(3));
            Assert.That(chainB.ChainBroken, Is.False);
            Assert.That(chainB.TotalEvents, Is.EqualTo(1));
            Assert.That(system.ChainBroken, Is.False);
            Assert.That(system.TotalEvents, Is.EqualTo(2));
            await Assert.ThatAsync(
                () => verifier.VerifySequenceIntegrityAsync(AuditChainScope.ForTenant(TenantA)), Is.True);
        });
    }

    [Test]
    public async Task Rebuild_LeavesAuditEventsUnchanged()
    {
        var events = await SeedLegacyAsync(TenantA, null, TenantB);
        await using var provider = CreateProvider();

        await CreateRebuild(provider).RebuildLegacyChainsAsync();

        using var context = CreateContext();
        var stored = await context.AuditEvents.AsNoTracking().OrderBy(static e => e.InsertedDate).ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(stored.Select(static e => e.EventId), Is.EqualTo(events.Select(static e => e.EventId)));
            Assert.That(stored.Select(static e => e.JsonData), Is.EqualTo(events.Select(static e => e.JsonData)));
            Assert.That(stored.Select(static e => e.TenantId), Is.EqualTo(events.Select(static e => e.TenantId)));
            Assert.That(stored.Select(static e => e.IntegrityStatus), Is.All.EqualTo(IntegrityStatus.Completed));
        });
    }

    [Test]
    public async Task Rebuild_RunAgain_DoesNothing()
    {
        await SeedLegacyAsync(TenantA, null);
        await using var provider = CreateProvider();
        var rebuild = CreateRebuild(provider);
        await rebuild.RebuildLegacyChainsAsync();
        string[] before = await ReadSignaturesAsync();

        var second = await rebuild.RebuildLegacyChainsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.LegacyRecordsRemoved, Is.Zero);
            Assert.That(second.EventsRechained, Is.Zero);
            Assert.That(second.ChainsWritten, Is.Zero);
        });
        Assert.That(await ReadSignaturesAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task Rebuild_KeepsCurrentRecords_AndAppendsOlderEventsAfterThem()
    {
        // A record written after the upgrade is already in tenant A's chain at sequence 1.
        await SeedLegacyAsync(TenantA);
        await using var provider = CreateProvider();
        AuditEventEntity current = await SaveEventAsync(TenantA, minute: 100, IntegrityStatus.Completed);
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ITamperDetectionService>()
                .CreateIntegrityRecordAsync(ToDto(current));
        }

        var result = await CreateRebuild(provider).RebuildLegacyChainsAsync();

        using var context = CreateContext();
        var chain = await context.AuditIntegrity.AsNoTracking()
            .Where(row => row.ChainId == TenantA)
            .OrderBy(static row => row.SequenceNumber)
            .ToListAsync();
        await using var verifyScope = provider.CreateAsyncScope();
        var verification = await verifyScope.ServiceProvider.GetRequiredService<ITamperDetectionService>()
            .VerifyChainIntegrityAsync(AuditChainScope.ForTenant(TenantA));
        Assert.Multiple(() =>
        {
            Assert.That(result.EventsRechained, Is.EqualTo(1));
            Assert.That(chain.Select(static row => row.SequenceNumber), Is.EqualTo(new long[] { 1, 2 }));
            Assert.That(chain[0].EventId, Is.EqualTo(current.EventId));
            Assert.That(verification.ChainBroken, Is.False);
            Assert.That(verification.TamperedEvents, Is.Empty);
        });
    }

    [Test]
    public async Task Rebuild_DoesNotChainEventsThatNeverHadARecord()
    {
        await SeedLegacyAsync(TenantA);
        AuditEventEntity pending = await SaveEventAsync(TenantA, minute: 50, IntegrityStatus.Pending);
        await using var provider = CreateProvider();

        var result = await CreateRebuild(provider).RebuildLegacyChainsAsync();

        using var context = CreateContext();
        Assert.That(result.EventsRechained, Is.EqualTo(1));
        Assert.That(await context.AuditIntegrity.AnyAsync(row => row.EventId == pending.EventId), Is.False);
    }

    [Test]
    public async Task Rebuild_WhenTamperDetectionIsDisabled_ThrowsAndRemovesNothing()
    {
        await SeedLegacyAsync(TenantA, null);
        await using var provider = CreateProvider();
        var rebuild = new AuditIntegrityRebuildService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new SecurityOptions { EnableTamperDetection = false }),
            NullLogger<AuditIntegrityRebuildService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rebuild.RebuildLegacyChainsAsync());

        using var context = CreateContext();
        Assert.That(await context.AuditIntegrity.CountAsync(), Is.EqualTo(2));
    }

    private static long[] SequenceOf(
        Dictionary<Guid, AuditIntegrityEntity> byEvent, List<AuditEventEntity> events, Guid? tenantId) =>
        events.Where(e => e.TenantId == tenantId).Select(e => byEvent[e.EventId].SequenceNumber).ToArray();

    private async Task<string[]> ReadSignaturesAsync()
    {
        using var context = CreateContext();
        return await context.AuditIntegrity.AsNoTracking()
            .OrderBy(static row => row.ChainId).ThenBy(static row => row.SequenceNumber)
            .Select(static row => row.ChainId + ":" + row.SequenceNumber + ":" + row.HmacSignature)
            .ToArrayAsync();
    }

    /// <summary>Saves events and, for each, a record as the previous schema held it: system chain, global sequence.</summary>
    private async Task<List<AuditEventEntity>> SeedLegacyAsync(params Guid?[] tenantIds)
    {
        var events = new List<AuditEventEntity>();
        for (int i = 0; i < tenantIds.Length; i++)
            events.Add(await SaveEventAsync(tenantIds[i], minute: i, IntegrityStatus.Completed));

        using var context = CreateContext();
        for (int i = 0; i < events.Count; i++)
        {
            context.AuditIntegrity.Add(new AuditIntegrityEntity
            {
                EventId = events[i].EventId,
                ChainId = AuditChainScope.SystemChainId,
                SequenceNumber = i + 1,
                EventHash = $"legacy-hash-{i + 1}",
                PreviousEventHash = i == 0 ? null : $"legacy-hash-{i}",
                HmacSignature = "legacy-signature",
                Checksum = "legacy-checksum",
                TrustedTimestamp = Start.AddMinutes(i),
                AlgorithmVersion = 3
            });
        }

        await context.SaveChangesAsync();
        return events;
    }

    private async Task<AuditEventEntity> SaveEventAsync(Guid? tenantId, int minute, IntegrityStatus status)
    {
        var auditEvent = new AuditEventEntity
        {
            EventId = Guid.NewGuid(),
            EventType = "Rebuild.Test",
            User = "test@test.com",
            UserId = Guid.NewGuid(),
            TenantId = tenantId,
            JsonData = $$"""{"minute":{{minute}}}""",
            InsertedDate = Start.AddMinutes(minute),
            EntityType = "Thing",
            EntityId = Guid.NewGuid().ToString(),
            IntegrityStatus = status
        };
        using var context = CreateContext();
        context.AuditEvents.Add(auditEvent);
        await context.SaveChangesAsync();
        return auditEvent;
    }

    private static AuditIntegrityDto ToDto(AuditEventEntity e) => new()
    {
        EventId = e.EventId,
        InsertedDate = e.InsertedDate,
        LastUpdatedDate = e.LastUpdatedDate,
        JsonData = e.JsonData,
        EventType = e.EventType,
        User = e.User,
        UserId = e.UserId,
        TenantId = e.TenantId
    };

    private ServiceProvider CreateProvider()
    {
        var security = new Mock<IAuditSecurityEventService>();
        security
            .Setup(static x => x.RecordEventAsync(It.IsAny<SecurityEventDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SecurityEventDto());

        var services = new ServiceCollection();
        services.AddScoped(_ => CreateContext());
        services.AddScoped<IAuditEventRepository>(sp =>
            new AuditEventRepository(sp.GetRequiredService<AuditDbContext>()));
        services.AddScoped<IAuditIntegrityRepository>(sp =>
            new AuditIntegrityRepository(sp.GetRequiredService<AuditDbContext>()));
        services.AddScoped<ITamperDetectionService>(sp => new TamperDetectionService(
            sp.GetRequiredService<IAuditEventRepository>(),
            sp.GetRequiredService<IAuditIntegrityRepository>(),
            security.Object,
            NullLogger<TamperDetectionService>.Instance,
            IntegrityTestCrypto.Hasher,
            IntegrityTestCrypto.CreateHmacSigner(HmacKey, "integrity-rebuild-test-key")));
        return services.BuildServiceProvider();
    }

    private static AuditIntegrityRebuildService CreateRebuild(ServiceProvider provider) => new(
        provider.GetRequiredService<IServiceScopeFactory>(),
        Microsoft.Extensions.Options.Options.Create(new SecurityOptions { EnableTamperDetection = true }),
        NullLogger<AuditIntegrityRebuildService>.Instance);
}
