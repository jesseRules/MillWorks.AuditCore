using Microsoft.Extensions.Logging.Abstractions;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories;
using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;
using MillWorks.AuditCore.Services.Interfaces;
using MillWorks.AuditCore.Services.TamperDetection;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Services;

/// <summary>
/// Unit tests for the chain scope type and for the order in which a batch takes per-chain append locks.
/// </summary>
[TestFixture]
[Category("Unit")]
public sealed class TamperDetectionServiceChainTests
{
    [Test]
    public void Scope_ForEvent_MapsMissingTenantToSystemChain()
    {
        var tenant = Guid.NewGuid();

        Assert.Multiple(() =>
        {
            Assert.That(AuditChainScope.ForEvent(null), Is.SameAs(AuditChainScope.System));
            Assert.That(AuditChainScope.ForEvent(Guid.Empty), Is.SameAs(AuditChainScope.System));
            Assert.That(AuditChainScope.ForEvent(tenant).ChainId, Is.EqualTo(tenant));
            Assert.That(AuditChainScope.ForEvent(tenant).TenantId, Is.EqualTo(tenant));
            Assert.That(AuditChainScope.ForEvent(tenant).IsSystem, Is.False);

            Assert.That(AuditChainScope.System.ChainId, Is.EqualTo(AuditChainScope.SystemChainId));
            Assert.That(AuditChainScope.System.TenantId, Is.Null);
            Assert.That(AuditChainScope.System.IsSystem, Is.True);
            Assert.That(AuditChainScope.SystemChainId, Is.EqualTo(Guid.Empty));
        });
    }

    [Test]
    public void Scope_ForTenant_RejectsEmptyTenant()
    {
        Assert.That(static () => AuditChainScope.ForTenant(Guid.Empty), Throws.ArgumentException);
    }

    [Test]
    public void Scope_Equality_IsByChain()
    {
        var tenant = Guid.NewGuid();

        Assert.Multiple(() =>
        {
            Assert.That(AuditChainScope.ForTenant(tenant), Is.EqualTo(AuditChainScope.FromChainId(tenant)));
            Assert.That(AuditChainScope.ForTenant(tenant).GetHashCode(),
                Is.EqualTo(AuditChainScope.FromChainId(tenant).GetHashCode()));
            Assert.That(AuditChainScope.ForTenant(tenant), Is.Not.EqualTo(AuditChainScope.ForTenant(Guid.NewGuid())));
            Assert.That(AuditChainScope.ForTenant(tenant), Is.Not.EqualTo(AuditChainScope.System));
            Assert.That(AuditChainScope.FromChainId(Guid.Empty), Is.SameAs(AuditChainScope.System));
        });
    }

    [Test]
    public async Task ScopedOperations_RejectNullScope()
    {
        var service = CreateService(new Mock<IAuditIntegrityRepository>().Object);

        await Assert.ThatAsync(() => service.VerifyChainIntegrityAsync(null!), Throws.ArgumentNullException);
        await Assert.ThatAsync(() => service.VerifySequenceIntegrityAsync(null!), Throws.ArgumentNullException);
        await Assert.ThatAsync(() => service.DetectTamperingAsync(null!), Throws.ArgumentNullException);
    }

    [Test]
    public void AppendLockResource_IsPerChain()
    {
        var tenant = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

        Assert.Multiple(() =>
        {
            Assert.That(AuditIntegrityRepository.AppendLockResource(tenant),
                Is.EqualTo("audit:integrity:append:0f8fad5bd9cb469fa16570867728950e"));
            Assert.That(AuditIntegrityRepository.AppendLockResource(AuditChainScope.SystemChainId),
                Is.EqualTo("audit:integrity:append:00000000000000000000000000000000"));
        });
    }

    [Test]
    public async Task LoadedTenantLink_RequiresAuthenticatedMatchingEventAndTenantWithoutReadingAgain()
    {
        var tenant = Guid.NewGuid();
        var repository = CreateRepositoryMock(out _, out var added);
        var service = CreateService(repository.Object);
        var row = new AuditEventEntity { EventId = Guid.NewGuid(), TenantId = tenant, EventType = "Fixture" };
        await service.CreateIntegrityRecordAsync(new AuditIntegrityDto
        {
            EventId = row.EventId, TenantId = tenant, EventType = row.EventType, InsertedDate = row.InsertedDate,
            UserId = row.UserId, User = row.User, JsonData = row.JsonData
        });
        var proof = added.Single();
        repository.Invocations.Clear();
        Assert.That(await service.VerifyLoadedTenantLinkAsync(tenant, row, proof), Is.True);
        Assert.That(await service.VerifyLoadedTenantLinkAsync(Guid.NewGuid(), row, proof), Is.False);
        row.EventType = "Changed";
        Assert.That(await service.VerifyLoadedTenantLinkAsync(tenant, row, proof), Is.False);
        row.EventType = "Fixture";
        proof.HmacSignature = null;
        Assert.That(await service.VerifyLoadedTenantLinkAsync(tenant, row, proof), Is.False);
        Assert.That(repository.Invocations, Is.Empty);
    }

    [Test]
    public async Task SingleAppend_LocksAndReadsOnlyTheEventsChain()
    {
        var tenant = Guid.NewGuid();
        var repository = CreateRepositoryMock(out var calls, out var added);

        await CreateService(repository.Object)
            .CreateIntegrityRecordAsync(new AuditIntegrityDto { EventId = Guid.NewGuid(), TenantId = tenant });

        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(new[] { $"lock:{tenant:N}", $"head:{tenant:N}" }));
            Assert.That(added.Single().ChainId, Is.EqualTo(tenant));
            Assert.That(added.Single().SequenceNumber, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task BatchAppend_TakesEveryChainLockInOneFixedOrder_BeforeReadingAnyHead()
    {
        var tenants = Enumerable.Range(0, 6).Select(static _ => Guid.NewGuid()).ToList();
        var expectedLockOrder = tenants.Append(AuditChainScope.SystemChainId)
            .Select(static id => id.ToString("N"))
            .Order(StringComparer.Ordinal)
            .Select(static id => $"lock:{id}")
            .ToList();

        // The same chains in two different input orders, each chain appearing twice.
        var forward = tenants.Select(static t => (Guid?)t).Append(null).ToList();
        var inputOrders = new[] { forward.Concat(forward).ToList(), forward.AsEnumerable().Reverse().Concat(forward).ToList() };

        foreach (var inputOrder in inputOrders)
        {
            var repository = CreateRepositoryMock(out var calls, out var added);

            await CreateService(repository.Object).CreateIntegrityRecordBatchAsync(
                inputOrder.Select(static t => new AuditIntegrityDto { EventId = Guid.NewGuid(), TenantId = t }).ToList());

            Assert.Multiple(() =>
            {
                // Each lock once, in the fixed order, and all of them before the first head read.
                Assert.That(calls.Take(expectedLockOrder.Count), Is.EqualTo(expectedLockOrder));
                Assert.That(calls.Skip(expectedLockOrder.Count), Is.All.StartsWith("head:"));
                Assert.That(calls.Count(static c => c.StartsWith("head:", StringComparison.Ordinal)),
                    Is.EqualTo(expectedLockOrder.Count));

                foreach (var chain in added.GroupBy(static e => e.ChainId))
                {
                    Assert.That(chain.Select(static e => e.SequenceNumber), Is.EqualTo(new long[] { 1, 2 }));
                    Assert.That(chain.Last().PreviousEventHash, Is.EqualTo(chain.First().EventHash));
                }
            });
        }
    }

    private static Mock<IAuditIntegrityRepository> CreateRepositoryMock(
        out List<string> calls, out List<AuditIntegrityEntity> added)
    {
        var recordedCalls = calls = [];
        var recordedAdds = added = [];
        var repository = new Mock<IAuditIntegrityRepository>();

        repository.SetupGet(static x => x.SupportsCrossProcessAppendLock).Returns(true);
        repository
            .Setup(static x => x.ExecuteInTransactionAsync(It.IsAny<Func<Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<Task>, CancellationToken>(static (action, _) => action());
        repository
            .Setup(static x => x.AcquireAppendLockAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, CancellationToken>((chainId, _) =>
            {
                recordedCalls.Add($"lock:{chainId:N}");
                return Task.CompletedTask;
            });
        repository
            .Setup(static x => x.GetLatestBySequenceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, CancellationToken>((chainId, _) =>
            {
                recordedCalls.Add($"head:{chainId:N}");
                return Task.FromResult<AuditIntegrityEntity?>(null);
            });
        repository
            .Setup(static x => x.AddAsync(It.IsAny<AuditIntegrityEntity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AuditIntegrityEntity entity, CancellationToken _) =>
            {
                recordedAdds.Add(entity);
                return entity;
            });
        repository
            .Setup(static x => x.AddRangeAsync(It.IsAny<IEnumerable<AuditIntegrityEntity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<AuditIntegrityEntity> entities, CancellationToken _) =>
            {
                recordedAdds.AddRange(entities);
                return entities;
            });
        repository.Setup(static x => x.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        return repository;
    }

    private static TamperDetectionService CreateService(IAuditIntegrityRepository repository) =>
        new(
            new Mock<IAuditEventRepository>().Object,
            repository,
            new Mock<IAuditSecurityEventService>().Object,
            NullLogger<TamperDetectionService>.Instance,
            IntegrityTestCrypto.Hasher,
            IntegrityTestCrypto.CreateHmacSigner());
}
