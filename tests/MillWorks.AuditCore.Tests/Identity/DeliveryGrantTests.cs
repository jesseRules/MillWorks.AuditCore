using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Processing;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed class DeliveryGrantTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Test]
    public async Task OnlyTheCurrentOrderedPairAndEveryGrantedTenantAndKindCanDispatch()
    {
        var source = new AuditDeliveryEndpoint(Guid.NewGuid(), "local", "source", "drain");
        var target = new AuditDeliveryEndpoint(Guid.NewGuid(), "local", "destination", "write");
        var route = new AuditDeliveryRoute(source.DeploymentId, target.DeploymentId);
        var clock = new Clock();
        using var revoked = new CancellationTokenSource();
        var item = new AuditDeliveryItem(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            AuditEnvelopeKind.EntityChange, 1, "receipt");
        var rights = new[] { (item.TenantId, item.Kind) };
        var start = clock.Now.AddMinutes(1);
        AuditDeliveryGrant Grant(AuditDeliveryEndpoint destination) =>
            new(source, destination, rights, start, start.AddMinutes(1), revoked.Token);
        AuditDeliveryGrant? grant = null;
        var authority = new GrantDeliveryAuthorization(source, target, () => grant, clock);
        Task Acquire() => authority.AcquireAsync(route, [item], default).AsTask();
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => Acquire());
        grant = Grant(target);
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => Acquire());
        clock.Now = start;
        grant = Grant(target with { Principal = "other" });
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => Acquire());
        grant = Grant(target);
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => authority.AcquireAsync(
            new(target.DeploymentId, source.DeploymentId), [item], default).AsTask());
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => authority.AcquireAsync(
            route, [item, item with { Kind = AuditEnvelopeKind.ExplicitEvent }], default).AsTask());
        var foreign = item with { TenantId = Guid.NewGuid() };
        rights[0] = (foreign.TenantId, item.Kind);
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => authority.AcquireAsync(
            route, [item, foreign], default).AsTask());
        rights[0] = (item.TenantId, item.Kind);
        await using var old = await authority.AcquireAsync(route, [item], default);
        await old.CheckCurrentAsync(default);
        grant = Grant(target);
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => old.CheckCurrentAsync(default).AsTask());
        await using var permit = await authority.AcquireAsync(route, [item], default);
        clock.Now = start.AddMinutes(1);
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => permit.CheckCurrentAsync(default).AsTask());
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => Acquire());
        grant = new(source, target, rights, start, start.AddMinutes(2), revoked.Token);
        await using var renewed = await authority.AcquireAsync(route, [item], default);
        revoked.Cancel();
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => renewed.CheckCurrentAsync(default).AsTask());
        await Assert.ThrowsAsync<AuditPublicationAuthorizationException>(() => Acquire());
    }

    [Test]
    public void ProducerCannotReuseTheDeliveryPrincipal()
    {
        var registrations = new ServiceCollection();
        Assert.Throws<AuditPublicationAuthorizationException>(() => registrations.AddSplitAuditDelivery("unused",
            new(Guid.NewGuid(), "local", "source", "drain"), new(Guid.NewGuid(), "local", "destination", "write"),
            [Guid.NewGuid()], _ => null, "DRAIN"));
        Assert.That(registrations, Is.Empty);
    }
}
