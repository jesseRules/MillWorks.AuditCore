using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Sinks.Identity;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

internal enum CustodyFinding { Matched, PendingWithoutReceipt, AwaitingAcknowledgement, CompletedWithoutReceipt, FailedSource, Conflict, Unverified }

/// <summary>Read-only, tenant-bound comparison of selected logical keys. No automatic repairs or delivery decisions.</summary>
internal sealed partial class CustodyReconciliation(CustodyEvidenceRepository evidence)
{
    internal async Task<Dictionary<Guid, CustodyFinding>> CompareAsync(Guid tenant, Guid[] keys, CancellationToken ct)
    {
        if (tenant == Guid.Empty || keys.Length is 0 or > OutboxStateStore.MaxBatchSize ||
            keys.Contains(Guid.Empty) || keys.Distinct().Count() != keys.Length)
            throw new ArgumentException("Select a tenant and a bounded set of unique receipt keys.");

        var rows = await evidence.SourceAsync(tenant, keys, ct);
        var effects = await evidence.DestinationAsync(tenant, rows, ct);
        var findings = keys.ToDictionary(x => x, _ => CustodyFinding.Unverified);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.Version != AuditEnvelopeContent.Version || row.Payload is null) continue;
            AuditEnvelope stored;
            try
            {
                stored = QueuedEnvelopeValidator.Read(row.Payload, row.EnvelopeVersion, out var fingerprint);
                if (stored.Kind != row.Kind || AuditIdentityLedger.LogicalId(stored) != row.Key ||
                    stored.GovernanceIdentity?.TenantId != tenant || fingerprint != row.Fingerprint ||
                    (row.Link is { } link && !MatchesOrigin(stored, link)))
                {
                    findings[row.Key] = CustodyFinding.Conflict;
                    continue;
                }
            }
            catch (InvalidDataException) { continue; }

            if (row.Status == AuditOutboxStatus.Failed)
            {
                findings[row.Key] = CustodyFinding.FailedSource;
                continue;
            }
            var completed = row.Status == AuditOutboxStatus.Completed;
            if (!effects.TryGetValue(row.Key, out var effect))
            {
                findings[row.Key] = completed ? CustodyFinding.CompletedWithoutReceipt : CustodyFinding.PendingWithoutReceipt;
                continue;
            }
            if (effect.Version != AuditEnvelopeContent.Version) continue;
            if (effect.Fingerprint != row.Fingerprint || effect.Kind != row.Kind)
            {
                findings[row.Key] = CustodyFinding.Conflict;
                continue;
            }
            if (stored.Kind == AuditEnvelopeKind.EntityChange)
            {
                // A receipt and a single property cannot prove the whole fan-out.
                string?[] expected = stored.PropertyChanges is { Count: > 0 } changes
                    ? changes.Select(x => (string?)x.PropertyName).ToArray() : [null];
                if (effect.Properties is null || effect.Properties.Count != expected.Length ||
                    !expected.ToHashSet(StringComparer.Ordinal).SetEquals(effect.Properties)) continue;
            }
            else if (!effect.HasEvent) continue;
            findings[row.Key] = completed ? CustodyFinding.Matched : CustodyFinding.AwaitingAcknowledgement;
        }
        return findings;
    }

    // Retention may remove a link. A surviving link must describe the original queued
    // envelope, even when a later idempotent replay supplied a new envelope ID.
    private static bool MatchesOrigin(AuditEnvelope stored, AuditExecutionLinkEntity link)
    {
        if (stored.Execution is null) return false;
        var expected = ExecutionLinkStaging.Create("outbox", stored, link.AcceptedAt);
        return link.Channel == expected.Channel && link.TenantId == expected.TenantId &&
            link.LogicalId == expected.LogicalId && link.EnvelopeId == expected.EnvelopeId &&
            link.EventId == expected.EventId && link.ExecutionId == expected.ExecutionId &&
            link.AttemptId == expected.AttemptId && link.OperationKey == expected.OperationKey &&
            link.TraceId == expected.TraceId && link.ServerSpanId == expected.ServerSpanId &&
            link.TraceFlags == expected.TraceFlags;
    }
}

internal sealed record SourceReceipt(Guid Key, AuditEnvelopeKind Kind, int Version, string Fingerprint,
    AuditOutboxStatus Status, string Payload, int EnvelopeVersion, AuditExecutionLinkEntity? Link)
{
    public override string ToString() => nameof(SourceReceipt);
}
internal sealed record DestinationReceipt(Guid Key, AuditEnvelopeKind Kind, int Version, string Fingerprint, bool HasEvent, List<string?>? Properties)
{
    public override string ToString() => nameof(DestinationReceipt);
}

/// <summary>Query each catalog separately. Tenant orphans and removed payloads are never treated as verified.</summary>
internal sealed partial class CustodyEvidenceRepository(AuditCustodyDbContext source, AuditDbContext destination)
{
    internal Task<List<SourceReceipt>> SourceAsync(Guid tenant, Guid[] keys, CancellationToken ct) =>
        (from receipt in source.Set<AuditEnvelopeIdentity>().AsNoTracking()
         join row in source.AuditOutbox.AsNoTracking() on receipt.LogicalId equals row.IdempotencyKey
         join candidate in source.Set<AuditExecutionLinkEntity>().AsNoTracking()
             .Where(x => x.TenantId == tenant && x.Channel == "outbox")
             on receipt.LogicalId equals candidate.LogicalId into retained
         from link in retained.DefaultIfEmpty()
         where receipt.Channel == "outbox" && receipt.TenantId == tenant && keys.Contains(receipt.LogicalId)
         select new SourceReceipt(receipt.LogicalId, receipt.Kind, receipt.ContentVersion, receipt.Fingerprint,
             row.Status, row.EnvelopeJson, row.EnvelopeVersion, link)).ToListAsync(ct);

    internal async Task<Dictionary<Guid, DestinationReceipt>> DestinationAsync(Guid tenant,
        List<SourceReceipt> rows, CancellationToken ct)
    {
        var results = new Dictionary<Guid, DestinationReceipt>();
        foreach (var group in rows.GroupBy(x => x.Kind))
        {
            var ids = group.Select(x => x.Key).ToArray();
            var events = group.Key == AuditEnvelopeKind.ExplicitEvent;
            var channel = events ? "event" : "entity";
            var receipts = destination.Set<AuditEnvelopeIdentity>().AsNoTracking()
                .Where(x => x.Channel == channel && x.TenantId == tenant && ids.Contains(x.LogicalId));
            var found = events
                ? await receipts.Select(x => new DestinationReceipt(x.LogicalId, x.Kind, x.ContentVersion, x.Fingerprint,
                    destination.AuditEvents.Any(e => e.EventId == x.LogicalId && e.TenantId == tenant), null)).ToListAsync(ct)
                : await receipts.Select(x => new DestinationReceipt(x.LogicalId, x.Kind, x.ContentVersion, x.Fingerprint,
                    false, destination.AuditLogs.Where(e => e.EnvelopeId == x.LogicalId).Select(e => e.PropertyName).ToList())).ToListAsync(ct);
            foreach (var item in found) results.Add(item.Key, item);
        }
        return results;
    }
}
