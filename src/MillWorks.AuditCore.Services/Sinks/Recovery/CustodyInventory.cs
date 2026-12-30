using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Sinks.Identity;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

internal enum ReceiptLedger { Outbox, Event, Entity }
internal enum ReceiptComparison { EqualReceipts, SourceOnly, DestinationOnly, Conflict, Unverified }
internal sealed record ReceiptCursor(Guid Tenant, ReceiptLedger Ledger, Guid After);
internal sealed record ReceiptObservation(Guid Key, AuditEnvelopeKind Kind, ReceiptComparison Comparison,
    AuditOutboxStatus? QueueStatus, bool HasLiveLease, bool HasFailureCycle);
internal sealed record ReceiptPage(IReadOnlyList<ReceiptObservation> Items, ReceiptCursor? Next);

/// <summary>Scan all three ledgers separately under a stable deployment window.
/// Equal receipts do not prove payload retention, chain integrity or delivery. Direct writes
/// may legitimately lack an outbox receipt. This internal diagnostic never authorizes a move.</summary>
internal sealed partial class CustodyReconciliation
{
    internal async Task<ReceiptPage> InventoryAsync(Guid tenant, ReceiptLedger ledger, int limit,
        ReceiptCursor? cursor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (tenant == Guid.Empty || !Enum.IsDefined(ledger) || limit is < 1 or > OutboxStateStore.MaxBatchSize ||
            cursor is not null && (cursor.Tenant != tenant || cursor.Ledger != ledger))
            throw new ArgumentException("Select a bounded page for the same tenant and ledger.");

        var page = await evidence.ReadLedgerAsync(tenant, ledger, cursor?.After, limit + 1, null, ct);
        ReceiptCursor? next = null;
        if (page.Count > limit)
        {
            page.RemoveAt(limit);
            next = new(tenant, ledger, page[^1].Key);
        }

        var items = new List<ReceiptObservation>(page.Count);
        var fromSource = ledger == ReceiptLedger.Outbox;
        var counterparts = new Dictionary<(Guid, ReceiptLedger), LedgerEntry>();
        foreach (var group in page.Where(x => Valid(x, ledger))
                     .GroupBy(x => fromSource ? Destination(x.Kind) : ReceiptLedger.Outbox))
        {
            var keys = group.Select(x => x.Key).ToArray();
            var matches = await evidence.ReadLedgerAsync(tenant, group.Key, null, keys.Length, keys, ct);
            foreach (var match in matches) counterparts.Add((match.Key, group.Key), match);
        }

        foreach (var entry in page)
        {
            ct.ThrowIfCancellationRequested();
            var other = fromSource ? Destination(entry.Kind) : ReceiptLedger.Outbox;
            counterparts.TryGetValue((entry.Key, other), out var peer);
            // Event and entity IDs occupy separate destination namespaces. An unrelated
            // source kind cannot establish queue ownership for a direct write with the same ID.
            if (!fromSource && peer != null && Valid(peer, other) && peer.Kind != entry.Kind)
                peer = null;
            var local = fromSource ? entry : peer;
            var result = !Valid(entry, ledger) || peer != null && !Valid(peer, other)
                ? ReceiptComparison.Unverified
                : peer is null
                    ? fromSource ? ReceiptComparison.SourceOnly : ReceiptComparison.DestinationOnly
                    : entry.Kind != peer.Kind || entry.Fingerprint != peer.Fingerprint
                        ? ReceiptComparison.Conflict : ReceiptComparison.EqualReceipts;
            items.Add(new(entry.Key, entry.Kind, result, local?.Status,
                local?.LiveLease == true, local?.FailureCycle == true));
        }
        return new(items, next);
    }

    private static ReceiptLedger Destination(AuditEnvelopeKind kind) =>
        kind == AuditEnvelopeKind.EntityChange ? ReceiptLedger.Entity : ReceiptLedger.Event;

    private static bool Valid(LedgerEntry entry, ReceiptLedger ledger) =>
        entry.Key != Guid.Empty && entry.Version == AuditEnvelopeContent.Version &&
        entry.Kind is AuditEnvelopeKind.EntityChange or AuditEnvelopeKind.ExplicitEvent &&
        (ledger == ReceiptLedger.Outbox || Destination(entry.Kind) == ledger) &&
        entry.Fingerprint is { Length: 64 } && entry.Fingerprint.All(char.IsAsciiHexDigit);
}

internal sealed record LedgerEntry(Guid Key, AuditEnvelopeKind Kind, int Version, string Fingerprint,
    AuditOutboxStatus? Status, bool LiveLease, bool FailureCycle)
{
    public override string ToString() => nameof(LedgerEntry);
}

internal sealed partial class CustodyEvidenceRepository
{
    internal Task<List<LedgerEntry>> ReadLedgerAsync(Guid tenant, ReceiptLedger ledger, Guid? after,
        int take, Guid[]? keys, CancellationToken ct)
    {
        var channel = ledger switch
        {
            ReceiptLedger.Outbox => "outbox",
            ReceiptLedger.Entity => "entity",
            ReceiptLedger.Event => "event",
            _ => throw new ArgumentOutOfRangeException(nameof(ledger))
        };
        var db = ledger == ReceiptLedger.Outbox ? source : destination;
        var query = db.Set<AuditEnvelopeIdentity>().AsNoTracking()
            .Where(r => r.TenantId == tenant && r.Channel == channel);
        if (after is Guid last) query = query.Where(r => r.LogicalId.CompareTo(last) > 0);
        if (keys is not null) query = query.Where(r => keys.Contains(r.LogicalId));
        // Page on the receipt index before touching the queue. A retained receipt may outlive its payload.
        var receipts = query.OrderBy(r => r.LogicalId).Take(take);
        if (ledger != ReceiptLedger.Outbox)
            return receipts.Select(r => new LedgerEntry(r.LogicalId, r.Kind, r.ContentVersion,
                r.Fingerprint, null, false, false)).ToListAsync(ct);

        return (from r in receipts
                join row in source.AuditOutbox.AsNoTracking() on r.LogicalId equals row.IdempotencyKey into rows
                from row in rows.DefaultIfEmpty()
                orderby r.LogicalId
                select new LedgerEntry(r.LogicalId, r.Kind, r.ContentVersion, r.Fingerprint,
                    (AuditOutboxStatus?)row.Status,
                    row != null && row.Status == AuditOutboxStatus.InFlight &&
                        !string.IsNullOrWhiteSpace(row.LeaseOwner) && row.LeaseExpiresAt > DateTimeOffset.UtcNow,
                    row != null && row.FailureCycleId != null)).ToListAsync(ct);
    }
}
