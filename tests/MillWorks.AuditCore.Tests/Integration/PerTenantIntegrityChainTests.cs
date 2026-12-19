using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MillWorks.AuditCore.Abstractions.Canonicalization;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.Abstractions.Interfaces;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories;
using MillWorks.AuditCore.Services.Core;
using MillWorks.AuditCore.Services.Database.Options;
using MillWorks.AuditCore.Services.Interfaces;
using MillWorks.AuditCore.Services.TamperDetection;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Integration;

/// <summary>
/// One integrity chain per tenant plus one system chain, exercised end to end against SQLite with the
/// real repositories and <see cref="TamperDetectionService"/>: per-chain sequences and links,
/// isolation of verification between chains, chain binding of the signature, and chain listing.
/// </summary>
[TestFixture]
[Category("Integration")]
public sealed class PerTenantIntegrityChainTests : SqliteIntegrationFixture
{
    private static readonly Guid TenantA = Guid.Parse("a0000000-0000-0000-0000-00000000000a");
    private static readonly Guid TenantB = Guid.Parse("b0000000-0000-0000-0000-00000000000b");

    // One fixed key for every service instance: records written through one context are verified through another.
    private static readonly byte[] HmacKey = "per-tenant-chain-test-hmac-key-0123456789"u8.ToArray();

    private Mock<IAuditSecurityEventService> _security = null!;
    private readonly List<string> _alerts = [];

    [SetUp]
    public void SetUp()
    {
        _security = new Mock<IAuditSecurityEventService>();
        _security
            .Setup(static x => x.RecordEventAsync(It.IsAny<SecurityEventDto>(), It.IsAny<CancellationToken>()))
            .Callback<SecurityEventDto, CancellationToken>((e, _) => _alerts.Add(e.Message))
            .ReturnsAsync(new SecurityEventDto());
        _alerts.Clear();
    }

    [TearDown]
    public void WriteRecordedAlerts()
    {
        // The tamper reason is only in the security event, so show it when a test fails.
        if (TestContext.CurrentContext.Result.FailCount > 0)
        {
            foreach (var alert in _alerts) TestContext.Out.WriteLine($"security event: {alert}");
        }
    }

    [Test]
    public async Task Append_KeepsOneSequenceAndOneHashChainPerTenant()
    {
        // 3 events for tenant A and 2 for tenant B, interleaved.
        await AppendAsync(TenantA, TenantB, TenantA, TenantB, TenantA);

        using var context = CreateContext();
        var chainA = await ReadChainAsync(context, TenantA);
        var chainB = await ReadChainAsync(context, TenantB);

        Assert.Multiple(() =>
        {
            Assert.That(chainA.Select(static r => r.SequenceNumber), Is.EqualTo(new long[] { 1, 2, 3 }));
            Assert.That(chainB.Select(static r => r.SequenceNumber), Is.EqualTo(new long[] { 1, 2 }));

            // Each chain links only to its own previous record.
            Assert.That(chainA[0].PreviousEventHash, Is.Null);
            Assert.That(chainA[1].PreviousEventHash, Is.EqualTo(chainA[0].EventHash));
            Assert.That(chainA[2].PreviousEventHash, Is.EqualTo(chainA[1].EventHash));
            Assert.That(chainB[0].PreviousEventHash, Is.Null);
            Assert.That(chainB[1].PreviousEventHash, Is.EqualTo(chainB[0].EventHash));

            Assert.That(chainA.Concat(chainB).Select(static r => r.AlgorithmVersion),
                Is.All.EqualTo(AuditCanonicalizer.CurrentVersion));
        });
    }

    [Test]
    public async Task Append_EventWithoutTenant_GoesToSystemChain()
    {
        var events = await AppendAsync(null, Guid.Empty, TenantA);

        using var context = CreateContext();
        var system = await ReadChainAsync(context, AuditChainScope.SystemChainId);

        Assert.Multiple(() =>
        {
            // A null tenant and an empty tenant id both mean "no tenant".
            Assert.That(system.Select(static r => r.EventId), Is.EqualTo(new[] { events[0].EventId, events[1].EventId }));
            Assert.That(system.Select(static r => r.SequenceNumber), Is.EqualTo(new long[] { 1, 2 }));
        });
    }

    [Test]
    public async Task BatchAppend_MixedTenants_ChainsEachTenantInInputOrder()
    {
        var events = await SaveEventsAsync(TenantB, TenantA, null, TenantA, TenantB, TenantA);

        using (var context = CreateContext())
        {
            var results = await CreateService(context).CreateIntegrityRecordBatchAsync(events.Select(ToDto).ToList());

            // The result keeps the input order and reports each record's chain.
            Assert.That(results.Select(static r => r.EventId), Is.EqualTo(events.Select(static e => e.EventId)));
            Assert.That(results.Select(static r => r.ChainId),
                Is.EqualTo(events.Select(static e => (Guid?)AuditChainScope.ForEvent(e.TenantId).ChainId)));
        }

        using var verify = CreateContext();
        var chainA = await ReadChainAsync(verify, TenantA);
        var chainB = await ReadChainAsync(verify, TenantB);
        var system = await ReadChainAsync(verify, AuditChainScope.SystemChainId);

        Assert.Multiple(() =>
        {
            Assert.That(chainA.Select(static r => r.EventId),
                Is.EqualTo(new[] { events[1].EventId, events[3].EventId, events[5].EventId }));
            Assert.That(chainB.Select(static r => r.EventId), Is.EqualTo(new[] { events[0].EventId, events[4].EventId }));
            Assert.That(system.Select(static r => r.EventId), Is.EqualTo(new[] { events[2].EventId }));
            Assert.That(chainA.Select(static r => r.SequenceNumber), Is.EqualTo(new long[] { 1, 2, 3 }));
            Assert.That(chainA[2].PreviousEventHash, Is.EqualTo(chainA[1].EventHash));
            Assert.That(chainB[1].PreviousEventHash, Is.EqualTo(chainB[0].EventHash));
        });

        var service = CreateService(verify);
        foreach (var scope in new[] { AuditChainScope.ForTenant(TenantA), AuditChainScope.ForTenant(TenantB), AuditChainScope.System })
        {
            var result = await service.VerifyChainIntegrityAsync(scope);
            Assert.That(result.IsValid, Is.True, $"chain {scope} should verify");
            Assert.That(result.ChainId, Is.EqualTo(scope.ChainId));
        }
    }

    [Test]
    public async Task BatchAppend_AppendsToExistingChainHeads()
    {
        await AppendAsync(TenantA, TenantB);
        var events = await SaveEventsAsync(TenantB, TenantA);

        using (var context = CreateContext())
        {
            await CreateService(context).CreateIntegrityRecordBatchAsync(events.Select(ToDto).ToList());
        }

        using var verify = CreateContext();
        var chainA = await ReadChainAsync(verify, TenantA);
        var chainB = await ReadChainAsync(verify, TenantB);

        Assert.Multiple(() =>
        {
            Assert.That(chainA.Select(static r => r.SequenceNumber), Is.EqualTo(new long[] { 1, 2 }));
            Assert.That(chainB.Select(static r => r.SequenceNumber), Is.EqualTo(new long[] { 1, 2 }));
            Assert.That(chainA[1].PreviousEventHash, Is.EqualTo(chainA[0].EventHash));
            Assert.That(chainB[1].PreviousEventHash, Is.EqualTo(chainB[0].EventHash));
        });
    }

    [Test]
    public async Task VerifyChain_BreakInOneTenantChain_DoesNotAffectAnotherTenant()
    {
        await AppendAsync(TenantA, TenantB, TenantA, TenantB, TenantA);

        using (var context = CreateContext())
        {
            // Break chain B only: its second record no longer links to its first.
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE \"AuditIntegrity\" SET \"PreviousEventHash\" = 'not-the-previous-hash' WHERE \"ChainId\" = {0} AND \"SequenceNumber\" = 2",
                TenantB);
        }

        using var verify = CreateContext();
        var service = CreateService(verify);
        var resultA = await service.VerifyChainIntegrityAsync(AuditChainScope.ForTenant(TenantA));
        var resultB = await service.VerifyChainIntegrityAsync(AuditChainScope.ForTenant(TenantB));

        Assert.Multiple(() =>
        {
            Assert.That(resultA.IsValid, Is.True);
            Assert.That(resultA.EventsChecked, Is.EqualTo(3));
            Assert.That(resultA.TotalEvents, Is.EqualTo(3));
            Assert.That(resultA.TamperedEvents, Is.Empty);

            Assert.That(resultB.IsValid, Is.False);
            Assert.That(resultB.ChainBroken, Is.True);
            Assert.That(resultB.EventsChecked, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task VerifySequence_GapInOneTenantChain_DoesNotAffectAnotherTenant()
    {
        await AppendAsync(TenantA, TenantA, TenantA, TenantB, TenantB);

        using (var context = CreateContext())
        {
            await context.Database.ExecuteSqlRawAsync(
                "DELETE FROM \"AuditIntegrity\" WHERE \"ChainId\" = {0} AND \"SequenceNumber\" = 2", TenantA);
        }

        using var verify = CreateContext();
        var service = CreateService(verify);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await service.VerifySequenceIntegrityAsync(AuditChainScope.ForTenant(TenantA)), Is.False);
            Assert.That(await service.VerifySequenceIntegrityAsync(AuditChainScope.ForTenant(TenantB)), Is.True);
            // A chain with no records is valid.
            Assert.That(await service.VerifySequenceIntegrityAsync(AuditChainScope.System), Is.True);
        });
    }

    [Test]
    public async Task RecordMovedToAnotherChain_FailsVerification_AndIsReportedAsChainMismatch()
    {
        var events = await AppendAsync(TenantA, TenantA, TenantB);
        var moved = events[1];

        using (var context = CreateContext())
        {
            // Move tenant A's second record to the end of tenant B's chain, with a consistent link and
            // sequence, as someone with database access would.
            var headOfB = (await ReadChainAsync(context, TenantB)).Single();
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE \"AuditIntegrity\" SET \"ChainId\" = {0}, \"SequenceNumber\" = 2, \"PreviousEventHash\" = {1} WHERE \"EventId\" = {2}",
                TenantB, headOfB.EventHash, moved.EventId);
        }

        using var verify = CreateContext();
        var service = CreateService(verify);

        var single = await service.VerifyIntegrityAsync(moved.EventId);
        var chainB = await service.VerifyChainIntegrityAsync(AuditChainScope.ForTenant(TenantB));
        var alerts = await service.DetectTamperingAsync(AuditChainScope.ForTenant(TenantB));

        Assert.Multiple(() =>
        {
            Assert.That(single, Is.False);
            Assert.That(chainB.IsValid, Is.False);
            Assert.That(chainB.TamperedEvents.Select(static t => t.EventId), Is.EqualTo(new[] { moved.EventId }));
            Assert.That(chainB.TamperedEvents.Select(static t => t.Reason),
                Is.EqualTo(new[] { TamperDetectionService.ChainMismatchReason }));

            var mismatch = alerts.Single(static a => a.AlertType == TamperDetectionService.ChainMismatchAlertType);
            Assert.That(mismatch.EventId, Is.EqualTo(moved.EventId));
            Assert.That(mismatch.ChainId, Is.EqualTo(TenantB));
            Assert.That(alerts.Select(static a => a.ChainId), Is.All.EqualTo(TenantB));
        });

        _security.Verify(x => x.RecordEventAsync(
            It.Is<SecurityEventDto>(e => e.RelatedAuditEventId == moved.EventId &&
                                         e.Details != null && Equals(e.Details["ChainId"], TenantB)),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Test]
    public async Task ChainIdIsSigned_EditingEventTenantAndChainTogether_StillFailsSignature()
    {
        var events = await AppendAsync(TenantA);
        var moved = events[0];

        using (var context = CreateContext())
        {
            // Rewrite both the record's chain and the event's tenant so the placement check agrees.
            // Only the signature over the chain id can still catch the move.
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE \"AuditIntegrity\" SET \"ChainId\" = {0} WHERE \"EventId\" = {1}", TenantB, moved.EventId);
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE \"AuditEvents\" SET \"TenantId\" = {0} WHERE \"EventId\" = {1}", TenantB, moved.EventId);
        }

        using var verify = CreateContext();
        var service = CreateService(verify);
        var result = await service.VerifyChainIntegrityAsync(AuditChainScope.ForTenant(TenantB));

        Assert.Multiple(() =>
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.TamperedEvents.Select(static t => t.Reason),
                Is.EqualTo(new[] { "Integrity verification failed" }));
        });

        _security.Verify(x => x.RecordEventAsync(
            It.Is<SecurityEventDto>(e => e.Message.Contains("HMAC verification failed")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task DowngradingAlgorithmVersion_DoesNotHideAChainMove()
    {
        var events = await AppendAsync(TenantA);

        using (var context = CreateContext())
        {
            // Claim the record was written before chain binding and park it in the system chain.
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE \"AuditIntegrity\" SET \"ChainId\" = {0}, \"AlgorithmVersion\" = {1} WHERE \"EventId\" = {2}",
                AuditChainScope.SystemChainId, AuditCanonicalizer.ChainBoundVersion - 1, events[0].EventId);
        }

        using var verify = CreateContext();
        Assert.That(await CreateService(verify).VerifyIntegrityAsync(events[0].EventId), Is.False,
            "the signature was computed over the chain-bound input, so the older framing cannot verify it");
    }

    [Test]
    public async Task EventTenantChanged_IsReportedAsChainMismatch()
    {
        var events = await AppendAsync(TenantA);

        using (var context = CreateContext())
        {
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE \"AuditEvents\" SET \"TenantId\" = {0} WHERE \"EventId\" = {1}", TenantB, events[0].EventId);
        }

        using var verify = CreateContext();
        var result = await CreateService(verify).VerifyChainIntegrityAsync(AuditChainScope.ForTenant(TenantA));

        Assert.That(result.TamperedEvents.Select(static t => t.Reason),
            Is.EqualTo(new[] { TamperDetectionService.ChainMismatchReason }));
    }

    [Test]
    public async Task ListChains_ReturnsEveryChainOnce_AcrossPages()
    {
        var tenants = Enumerable.Range(0, 5).Select(static _ => Guid.NewGuid()).ToArray();
        await AppendAsync([null, .. tenants.Select(static t => (Guid?)t), tenants[0], null]);

        using var context = CreateContext();
        var service = CreateService(context);

        var listed = new List<AuditChainScope>();
        AuditChainScope? after = null;
        var pages = 0;
        while (true)
        {
            var page = await service.ListChainsAsync(after, take: 2);
            pages++;
            listed.AddRange(page);
            if (page.Count < 2) break;
            after = page[^1];
        }

        Assert.Multiple(() =>
        {
            Assert.That(pages, Is.EqualTo(4), "6 chains at 2 per page: three full pages, then an empty one");
            Assert.That(listed.Select(static s => s.ChainId),
                Is.EquivalentTo(tenants.Append(AuditChainScope.SystemChainId)));
            Assert.That(listed, Is.Unique);
            Assert.That(listed.Count(static s => s.IsSystem), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ListChains_NoRecords_ReturnsEmpty()
    {
        using var context = CreateContext();
        Assert.That(await CreateService(context).ListChainsAsync(null, 10), Is.Empty);
    }

    [Test]
    public async Task ExportIntegrityProof_NamesTheChain()
    {
        var events = await AppendAsync(TenantA);

        using var context = CreateContext();
        var proof = await CreateService(context).ExportIntegrityProofAsync(events[0].EventId);

        using var document = System.Text.Json.JsonDocument.Parse(proof);
        Assert.That(document.RootElement.GetProperty("ChainId").GetGuid(), Is.EqualTo(TenantA));
    }

    [Test]
    public async Task AuditLogger_SingleAndBatchWrites_PutEachEventInItsTenantChain()
    {
        var single = NewAuditEvent(TenantA);
        var batch = new[] { NewAuditEvent(TenantB), NewAuditEvent(null), NewAuditEvent(TenantA) };

        using (var context = CreateContext())
        {
            var eventRepo = new AuditEventRepository(context);
            var auditLogger = new AuditLogger(
                NullLogger<AuditLogger>.Instance,
                Mock.Of<IAuditEventFactory>(),
                eventRepo,
                context,
                Mock.Of<IAuditContext>(),
                new PassThroughAuditFieldRedactor(),
                tamperDetectionService: CreateService(context),
                integrityWriteBatcher: null,
                securityOptions: Microsoft.Extensions.Options.Options.Create(new SecurityOptions
                {
                    EnableTamperDetection = true,
                    EnableBatchedIntegrityWrites = false
                }));

            await auditLogger.LogAsync(single);
            await auditLogger.LogBatchAsync(batch);
        }

        using var verify = CreateContext();
        var rows = await verify.AuditIntegrity.AsNoTracking().Include(static i => i.AuditEvent).ToListAsync();

        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.EqualTo(4));
            foreach (var row in rows)
            {
                Assert.That(row.ChainId, Is.EqualTo(AuditChainScope.ForEvent(row.AuditEvent!.TenantId).ChainId),
                    $"event {row.EventId} with tenant {row.AuditEvent.TenantId}");
            }

            Assert.That(rows.Where(static r => r.ChainId == TenantA).Select(static r => r.SequenceNumber),
                Is.EquivalentTo(new long[] { 1, 2 }));
            Assert.That(rows.Count(static r => r.ChainId == TenantB), Is.EqualTo(1));
            Assert.That(rows.Count(static r => r.ChainId == AuditChainScope.SystemChainId), Is.EqualTo(1));
        });

        var service = CreateService(verify);
        foreach (var scope in await service.ListChainsAsync(null, 10))
        {
            Assert.That((await service.VerifyChainIntegrityAsync(scope)).IsValid, Is.True, $"chain {scope}");
        }
    }

    private TamperDetectionService CreateService(AuditDbContext context) =>
        new(
            new AuditEventRepository(context),
            new AuditIntegrityRepository(context),
            _security.Object,
            NullLogger<TamperDetectionService>.Instance,
            IntegrityTestCrypto.Hasher,
            IntegrityTestCrypto.CreateHmacSigner(HmacKey, "per-tenant-chain-test-key"));

    /// <summary>Saves one event per tenant id and appends an integrity record for each, one at a time.</summary>
    private async Task<List<AuditEventEntity>> AppendAsync(params Guid?[] tenantIds)
    {
        var events = await SaveEventsAsync(tenantIds);

        using var context = CreateContext();
        var service = CreateService(context);
        foreach (var auditEvent in events)
        {
            await service.CreateIntegrityRecordAsync(ToDto(auditEvent));
        }

        return events;
    }

    private async Task<List<AuditEventEntity>> SaveEventsAsync(params Guid?[] tenantIds)
    {
        var events = tenantIds.Select(static tenantId => new AuditEventEntity
        {
            EventId = Guid.NewGuid(),
            EventType = "Chain.Test",
            User = "test@test.com",
            UserId = Guid.NewGuid(),
            TenantId = tenantId,
            JsonData = """{"action":"test"}""",
            InsertedDate = DateTimeOffset.UtcNow,
            EntityType = "Thing",
            EntityId = Guid.NewGuid().ToString()
        }).ToList();

        using var context = CreateContext();
        await context.AuditEvents.AddRangeAsync(events);
        await context.SaveChangesAsync();
        return events;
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

    private static Task<List<AuditIntegrityEntity>> ReadChainAsync(AuditDbContext context,
        Guid chainId) =>
        context.AuditIntegrity.AsNoTracking()
            .Where(i => i.ChainId == chainId)
            .OrderBy(static i => i.SequenceNumber)
            .ToListAsync();

    private static AuditEvent NewAuditEvent(Guid? tenantId)
    {
        var auditEvent = new AuditEvent
        {
            EventId = Guid.NewGuid(),
            EventType = "Chain.Logger.Test",
            StartDate = DateTimeOffset.UtcNow,
            EndDate = DateTimeOffset.UtcNow
        };
        if (tenantId is { } id)
            auditEvent.CustomFields["TenantId"] = id;
        return auditEvent;
    }
}
