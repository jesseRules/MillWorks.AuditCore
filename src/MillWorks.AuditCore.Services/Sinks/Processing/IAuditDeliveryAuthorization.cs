using MillWorks.AuditCore.Abstractions.Enums;

namespace MillWorks.AuditCore.Services.Sinks.Processing;

/// <summary>Host-owned deployment identities. Never derive these from queued content.</summary>
internal sealed record AuditDeliveryRoute
{
    public Guid SourceId { get; }
    public Guid DestinationId { get; }

    public AuditDeliveryRoute(Guid sourceId, Guid destinationId)
    {
        if (sourceId == Guid.Empty || destinationId == Guid.Empty || sourceId == destinationId)
            throw new AuditPublicationAuthorizationException();
        SourceId = sourceId;
        DestinationId = destinationId;
    }
}

/// <summary>Immutable receipt facts only. No mutable payload, execution metadata or lease secret.</summary>
internal sealed record AuditDeliveryItem(Guid TenantId, Guid RowId, Guid LogicalId, AuditEnvelopeKind Kind,
    int ContentVersion, string Fingerprint)
{
    public override string ToString() => nameof(AuditDeliveryItem);
}

/// <summary>Authorize this ordered route and every verified item through dispatch.
/// A producer authorization cannot substitute for this grant.</summary>
internal interface IAuditDeliveryAuthorization
{
    ValueTask<IAuditEnvelopeWritePermit> AcquireAsync(AuditDeliveryRoute route,
        IReadOnlyList<AuditDeliveryItem> items, CancellationToken cancellationToken);
}
