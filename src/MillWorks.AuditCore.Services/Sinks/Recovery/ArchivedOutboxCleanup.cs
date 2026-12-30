using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.EntityFramework.Entities;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

/// <summary>One signed payload and its retained evidence, identified by their combined digest.</summary>
public sealed record ArchivedOutboxMember(Guid Id, AuditOutboxStatus Status, DateTimeOffset CutoffUtc, string Sha256);

/// <summary>The host owns signed archive verification, current approval and tenant hold coordination.</summary>
public interface IArchivedOutboxAuthority
{
    ValueTask<IArchivedOutboxPermit> AcquireAsync(Guid runId, CancellationToken ct);
}

/// <summary>Compare locked rows to the archive without trusting caller-supplied row IDs alone.</summary>
public interface IArchivedOutboxPermit : IAuditOutboxRecoveryPermit
{
    IReadOnlyList<ArchivedOutboxMember> Members { get; }
    bool Matches(AuditOutboxEntity row, AuditEnvelopeIdentity? identity, AuditOutboxResolution? resolution);
}

/// <summary>One immutable operation per verified run. A retry recovers the original source commit.</summary>
public sealed class ArchivedOutboxCleanup(IServiceScopeFactory scopes, TimeProvider clock, IArchivedOutboxAuthority authority)
{
    /// <summary>Remove the entire authorized source batch or fail without a partial receipt.</summary>
    public async Task<int> ExecuteAsync(Guid runId, CancellationToken ct)
    {
        if (runId == Guid.Empty) throw new ArgumentException("Missing archive run.", nameof(runId));
        await using var permit = await authority.AcquireAsync(runId, ct) ?? throw new UnauthorizedAccessException();
        await permit.CheckCurrentAsync(ct);
        var members = permit.Members.ToArray();
        if (permit.TenantId is not Guid tenant || tenant == Guid.Empty ||
            string.IsNullOrWhiteSpace(permit.ActorId) || permit.ActorId.Length > 256 ||
            members.Length is < 1 or > 20000 || members.Select(m => m.Id).Distinct().Count() != members.Length ||
            members.Any(m => m.Id == Guid.Empty || m.CutoffUtc == default ||
                m.Status is not (AuditOutboxStatus.Completed or AuditOutboxStatus.Failed) ||
                m.Sha256 is not { Length: 64 } || !m.Sha256.All(char.IsAsciiHexDigit)))
            throw new InvalidOperationException("Invalid archived outbox selection.");
        var store = new OutboxStateStore(scopes, clock);
        var result = await store.RemoveArchivedAsync(runId, tenant, members, permit, ct);
        if (result.OperationId != runId || result.Rejected.Length != 0 ||
            !result.Applied.SequenceEqual(members.Select(m => m.Id)))
            throw new InvalidDataException("Archived outbox receipt does not match the signed selection.");
        return result.Applied.Length;
    }
}

internal sealed partial class OutboxStateStore
{
    private const string ArchivedCleanupKind = "archive_cleanup";

    internal Task<OutboxOperationResult> RemoveArchivedAsync(Guid runId, Guid tenant,
        ArchivedOutboxMember[] members, IArchivedOutboxPermit permit, CancellationToken ct) =>
        ExecuteAsync(runId, ArchivedCleanupKind, new { tenant, members, permit.ActorId }, async (db, token) =>
        {
            var now = await NowAsync(db, token);
            var safe = now - VerificationRetention;
            // A claim can require its original payload until the verification window closes.
            // Stream active receipts once per run, never once per member.
            var selected = members.Select(m => m.Id).ToHashSet();
            await foreach (var json in db.AuditOutboxOperations.Where(x => x.VerifyUntil > now)
                .Select(x => x.ResultJson).AsAsyncEnumerable().WithCancellation(token))
            {
                var operation = System.Text.Json.JsonSerializer.Deserialize<OutboxOperationResult>(json)
                    ?? throw new InvalidDataException("Malformed active outbox receipt.");
                if (selected.Overlaps(operation.Applied) || selected.Overlaps(operation.Rejected) ||
                    operation.Claims.Any(x => selected.Contains(x.Id)) ||
                    operation.Handoffs.Any(x => selected.Contains(x.OutboxRowId)))
                    throw new InvalidOperationException("Outbox verification window is still open.");
            }

            foreach (var page in members.Chunk(MaxBatchSize))
            {
                await permit.CheckCurrentAsync(token);
                var ids = page.Select(m => m.Id).ToArray();
                var rows = await LockedRows(db).Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, token);
                if (rows.Count != ids.Length) throw new DBConcurrencyException("Missing archived outbox member.");
                var keys = rows.Values.Select(x => x.IdempotencyKey).ToArray();
                var receipts = await db.Set<AuditEnvelopeIdentity>().AsNoTracking()
                    .Where(x => x.Channel == "outbox" && keys.Contains(x.LogicalId)).ToDictionaryAsync(x => x.LogicalId, token);
                var decisions = await db.AuditOutboxResolutions.AsNoTracking()
                    .Where(x => ids.Contains(x.OutboxRowId)).OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
                    .ToArrayAsync(token);
                var latest = decisions.GroupBy(x => x.OutboxRowId).ToDictionary(g => g.Key, g => g.First());
                var handoffs = await LockedHandoffs(db).Where(x => ids.Contains(x.OutboxRowId)).ToArrayAsync(token);
                if (handoffs.Any(h => !latest.ContainsKey(h.OutboxRowId) || h.TenantId != tenant ||
                    h.Status is AuditOutboxHandoffStatus.Pending or AuditOutboxHandoffStatus.Dispatching ||
                    h.CompletedAt == null || h.CompletedAt > safe || h.EnvelopeJson != rows[h.OutboxRowId].EnvelopeJson))
                    throw new InvalidOperationException("Protected or inconsistent outbox handoff.");

                foreach (var member in page)
                {
                    var row = rows[member.Id];
                    receipts.TryGetValue(row.IdempotencyKey, out var identity);
                    latest.TryGetValue(row.Id, out var decision);
                    bool completed = row.Status == AuditOutboxStatus.Completed;
                    if (row.Status != member.Status || row.LeaseOwner != null || row.LeaseExpiresAt != null ||
                        (identity != null && identity.TenantId != tenant) ||
                        (row.FailureTenantId != null && row.FailureTenantId != tenant) ||
                        (completed && (row.CompletedAt == null || row.CompletedAt >= member.CutoffUtc || row.CompletedAt > safe)))
                        throw new InvalidOperationException("Outbox member no longer eligible.");
                    if (decision == null)
                    {
                        if (!completed || identity == null || row.FailureCycleId != null || row.ResolutionId != null)
                            throw new InvalidOperationException("Missing outbox disposition evidence.");
                    }
                    else
                    {
                        if (decision.Action != (completed ? "Replay" : "Skip") || decision.TenantId != tenant || row.FailureTenantId != tenant ||
                            decision.CreatedAt >= member.CutoffUtc || decision.CreatedAt > safe ||
                            decision.FailureCycleId == Guid.Empty || (!completed &&
                                (row.ResolutionId != decision.Id || row.FailureCycleId != decision.FailureCycleId)))
                            throw new InvalidOperationException("Outbox disposition changed.");
                    }
                    if (!permit.Matches(row, identity, decision))
                        throw new InvalidDataException("Outbox payload or evidence changed after archival.");
                    if (decision != null)
                        db.AuditOutboxResolutions.Add(new AuditOutboxResolution
                        {
                            Id = Guid.NewGuid(), OutboxRowId = row.Id, FailureCycleId = decision.FailureCycleId,
                            TenantId = tenant, ActorId = permit.ActorId, Action = "Cleanup", CreatedAt = now,
                            Reason = $"Verified archive {runId:D} following resolution {decision.Id:D}."
                        });
                }
                await permit.CheckCurrentAsync(token);
                if (await db.AuditOutboxFailureHandoffs.Where(x => ids.Contains(x.OutboxRowId))
                        .ExecuteDeleteAsync(token) != handoffs.Length ||
                    await db.AuditOutbox.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync(token) != ids.Length)
                    throw new DBConcurrencyException("Incomplete outbox cleanup.");
            }
            return new(runId, members.Select(m => m.Id).ToArray(), [], [], []);
        }, ct, permit);
}
