using System.Collections.Frozen;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Services.Sinks.Processing;

/// <summary>Trusted deployment identity and expected SQL session. Contains no connection string.</summary>
public sealed record AuditDeliveryEndpoint(Guid DeploymentId, string Server, string Catalog, string Principal)
{
    internal AuditInspectionTarget Target => new(Server, Catalog, Principal);
    public override string ToString() => nameof(AuditDeliveryEndpoint);
}

/// <summary>One immutable host decision for an ordered pair. Replace the instance on policy
/// changes and cancel the previous revocation token. Times use a half-open interval.</summary>
public sealed class AuditDeliveryGrant
{
    internal AuditDeliveryEndpoint Source { get; }
    internal AuditDeliveryEndpoint Destination { get; }
    internal FrozenSet<(Guid Tenant, AuditEnvelopeKind Kind)> Rights { get; }
    private readonly DateTimeOffset _start, _end;
    private readonly CancellationToken _revocation;

    public AuditDeliveryGrant(AuditDeliveryEndpoint source, AuditDeliveryEndpoint destination,
        IEnumerable<(Guid Tenant, AuditEnvelopeKind Kind)> rights, DateTimeOffset validFrom,
        DateTimeOffset expiresAt, CancellationToken revocation)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(rights);
        Rights = rights.ToFrozenSet();
        if (validFrom >= expiresAt || !revocation.CanBeCanceled || source.DeploymentId == Guid.Empty ||
            destination.DeploymentId == Guid.Empty || source.DeploymentId == destination.DeploymentId ||
            Rights.Count == 0 || Rights.Any(x => x.Tenant == Guid.Empty ||
                x.Kind is not (AuditEnvelopeKind.EntityChange or AuditEnvelopeKind.ExplicitEvent)))
            throw new AuditPublicationAuthorizationException();
        Source = source;
        Destination = destination;
        _start = validFrom;
        _end = expiresAt;
        _revocation = revocation;
    }

    internal void RequireCurrent(DateTimeOffset now)
    {
        if (now < _start || now >= _end || _revocation.IsCancellationRequested)
            throw new AuditPublicationAuthorizationException();
    }
}

internal sealed class GrantDeliveryAuthorization(AuditDeliveryEndpoint source, AuditDeliveryEndpoint destination,
    Func<AuditDeliveryGrant?> current, TimeProvider clock) : IAuditDeliveryAuthorization
{
    public ValueTask<IAuditEnvelopeWritePermit> AcquireAsync(AuditDeliveryRoute route,
        IReadOnlyList<AuditDeliveryItem> items, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var grant = current() ?? throw new AuditPublicationAuthorizationException();
        if (grant.Source != source || grant.Destination != destination ||
            route.SourceId != source.DeploymentId || route.DestinationId != destination.DeploymentId ||
            items.Count == 0 || items.Any(item => !grant.Rights.Contains((item.TenantId, item.Kind))))
            throw new AuditPublicationAuthorizationException();
        grant.RequireCurrent(clock.GetUtcNow());
        return ValueTask.FromResult<IAuditEnvelopeWritePermit>(new Permit(grant, current, clock));
    }

    private sealed class Permit(AuditDeliveryGrant grant, Func<AuditDeliveryGrant?> current, TimeProvider clock)
        : IAuditEnvelopeWritePermit
    {
        private bool _disposed;

        public ValueTask CheckCurrentAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || !ReferenceEquals(current(), grant))
                throw new AuditPublicationAuthorizationException();
            grant.RequireCurrent(clock.GetUtcNow());
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
