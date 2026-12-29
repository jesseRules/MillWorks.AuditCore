using System.Collections.Frozen;
using MillWorks.AuditCore.Services.Sinks.Identity;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Services.Sinks.Processing;

/// <summary>
/// One host-authorized source/destination pair per scope. The host must hold the tenant grants
/// through dispatch. No default registration, ambient user, payload-selected route or shared-mode fallback.
/// </summary>
internal sealed class SplitDeliveryProcessor(DeliveryEvidenceRepository source, IAuditBatchProcessor destination,
    IEnumerable<Guid> grantedTenants, AuditDeliveryRoute route, IAuditDeliveryAuthorization deliveryAuthority) : IAuditBatchProcessor
{
    private readonly FrozenSet<Guid> _tenants = grantedTenants.Where(x => x != Guid.Empty).ToFrozenSet();

    public async Task<BatchProcessingResult> ProcessBatchAsync(IReadOnlyList<ClaimedOutboxRow> rows,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (rows.Count == 0) return BatchProcessingResult.Empty;
        if (rows.Count > OutboxStateStore.MaxBatchSize || rows.Any(x => x?.Envelope is null) ||
            rows.Select(x => x.RowId).Distinct().Count() != rows.Count)
            throw new AuditBatchContractException("Split delivery requires unique bounded claims.");

        if (route is null || deliveryAuthority is null) throw new AuditPublicationAuthorizationException();
        var candidates = rows.Where(x => x.Envelope.GovernanceIdentity is { } identity &&
            _tenants.Contains(identity.TenantId) && !string.IsNullOrWhiteSpace(x.LeaseToken)).ToArray();
        var evidence = candidates.Length == 0 ? new Dictionary<Guid, DeliveryEvidence>() :
            await source.ReadAsync(candidates.Select(x => x.RowId).ToArray(),
                candidates.Select(x => x.Envelope.GovernanceIdentity!.TenantId).Distinct().ToArray(), cancellationToken);
        var verified = new List<ClaimedOutboxRow>();
        var outcomes = new List<RowOutcome>();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (evidence.TryGetValue(row.RowId, out var proof) && Verify(row, proof) is { } trusted)
                verified.Add(trusted);
            else
                outcomes.Add(RowOutcome.Failed(row.RowId, "delivery_not_authorized"));
        }

        if (verified.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The host supplies a delivery-specific permit, distinct from producer authorization.
            // Permit failure leaves the claims recoverable without an acknowledgement.
            var items = verified.Select(row =>
            {
                var proof = evidence[row.RowId];
                return new AuditDeliveryItem(proof.Tenant, row.RowId, proof.Key, proof.Kind, proof.Version, proof.Fingerprint);
            }).ToArray();
            await using var permit = await AuditEnvelopeWriteAuthority.RequireCurrentAsync(
                await deliveryAuthority.AcquireAsync(route, Array.AsReadOnly(items), cancellationToken), cancellationToken);
            var result = await destination.ProcessBatchAsync(verified, cancellationToken);
            await permit.CheckCurrentAsync(cancellationToken);
            outcomes.AddRange(result.Outcomes);
        }
        return new BatchProcessingResult { Outcomes = outcomes };
    }

    private static ClaimedOutboxRow? Verify(ClaimedOutboxRow row, DeliveryEvidence proof)
    {
        var input = row.Envelope;
        if (proof.Owner != row.LeaseToken || proof.Tenant != input.GovernanceIdentity?.TenantId ||
            proof.Version != AuditEnvelopeContent.Version || proof.Kind != input.Kind) return null;
        try
        {
            // The canonical digest deliberately excludes transport identity and execution metadata.
            // Dispatch a fresh copy from the bound source, never the caller's mutable collections.
            var stored = QueuedEnvelopeValidator.Read(proof.Payload, proof.EnvelopeVersion, out var fingerprint);
            if (stored.EnvelopeId != input.EnvelopeId || stored.Execution != input.Execution ||
                stored.Kind != proof.Kind || stored.GovernanceIdentity?.TenantId != proof.Tenant ||
                AuditIdentityLedger.LogicalId(stored) != proof.Key ||
                AuditEnvelopeContent.Fingerprint(input) != proof.Fingerprint ||
                AuditIdentityLedger.LogicalId(input) != proof.Key ||
                fingerprint != proof.Fingerprint) return null;
            return new ClaimedOutboxRow
            {
                RowId = row.RowId, Envelope = stored, CreatedAt = row.CreatedAt, AttemptCount = row.AttemptCount
            };
        }
        catch (InvalidDataException) { return null; }
        catch (ArgumentException) { return null; }
    }
}
