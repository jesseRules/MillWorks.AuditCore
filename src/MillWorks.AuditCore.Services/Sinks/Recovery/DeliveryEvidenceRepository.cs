using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.EntityFramework.Entities;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

internal sealed record DeliveryEvidence(Guid Key, Guid Tenant, AuditEnvelopeKind Kind, int Version,
    string Fingerprint, string? Owner, string Payload, int EnvelopeVersion)
{
    public override string ToString() => nameof(DeliveryEvidence);
}

/// <summary>Bound to the trusted source scope. Read committed evidence in one bounded local query.</summary>
internal sealed class DeliveryEvidenceRepository(DbContext source)
{
    internal Task<Dictionary<Guid, DeliveryEvidence>> ReadAsync(Guid[] ids, Guid[] tenants, CancellationToken ct)
    {
        return (from row in source.Set<AuditOutboxEntity>().AsNoTracking()
                join receipt in source.Set<AuditEnvelopeIdentity>().AsNoTracking()
                    on row.IdempotencyKey equals receipt.LogicalId
                where ids.Contains(row.Id) && receipt.Channel == "outbox" &&
                    receipt.TenantId.HasValue && tenants.Contains(receipt.TenantId.Value) &&
                    row.Status == AuditOutboxStatus.InFlight && row.LeaseExpiresAt > DateTimeOffset.UtcNow
                select new { row.Id, row.IdempotencyKey, receipt.TenantId, receipt.Kind, receipt.ContentVersion,
                    receipt.Fingerprint, row.LeaseOwner, row.EnvelopeJson, row.EnvelopeVersion })
            .ToDictionaryAsync(x => x.Id, x => new DeliveryEvidence(x.IdempotencyKey, x.TenantId!.Value,
                x.Kind, x.ContentVersion, x.Fingerprint, x.LeaseOwner, x.EnvelopeJson, x.EnvelopeVersion), ct);
    }
}
