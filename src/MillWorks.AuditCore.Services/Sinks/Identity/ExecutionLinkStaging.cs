using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.Abstractions.Exceptions;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Entities;

namespace MillWorks.AuditCore.Services.Sinks.Identity;

internal static class ExecutionLinkStaging
{
    internal static AuditExecutionLinkEntity Create(string channel, AuditEnvelope envelope, DateTimeOffset accepted)
    {
        var origin = envelope.Execution!;
        var traced = ActivityContext.TryParse(origin.TraceParent, null, out var trace);
        return new()
        {
            Channel = channel, LogicalId = AuditIdentityLedger.LogicalId(envelope),
            TenantId = envelope.GovernanceIdentity!.TenantId, EnvelopeId = envelope.EnvelopeId,
            EventId = envelope.ExplicitEventId, ExecutionId = origin.ExecutionId, AttemptId = origin.AttemptId,
            OperationKey = origin.OperationKey, TraceId = traced ? trace.TraceId.ToString() : null,
            ServerSpanId = traced ? trace.SpanId.ToString() : null,
            TraceFlags = traced ? (byte)trace.TraceFlags : null, AcceptedAt = accepted
        };
    }

    internal static async Task StageAsync(DbContext db, string channel, IReadOnlyList<AuditEnvelope> envelopes,
        IReadOnlyList<AuditEnvelopeIdentity> fresh, CancellationToken ct)
    {
        var model = db.Model.FindEntityType(typeof(AuditExecutionLinkEntity));
        var receipt = db.Model.FindEntityType(typeof(AuditEnvelopeIdentity))!;
        if (model?.GetTableName() != "AuditExecutionLinks" || model.GetSchema() != receipt.GetSchema())
            throw new AuditOutboxAtomicityException("Map execution links in the receipt schema before enabling audit origins.");

        var set = db.Set<AuditExecutionLinkEntity>();
        var newIds = fresh.ToDictionary(r => r.LogicalId);
        var candidates = envelopes.Where(e => e.Execution != null).GroupBy(AuditIdentityLedger.LogicalId)
            .ToDictionary(g => g.Key, g =>
            {
                var first = g.First();
                if (g.Any(e => e.Execution != first.Execution))
                    throw new AuditIdentityConflictException([g.Key]);
                return Create(channel, first, newIds.GetValueOrDefault(g.Key)?.AcceptedAt ?? default);
            });

        // Only duplicates need a read. Never backfill historical receipts or recreate expired links.
        var replay = candidates.Keys.Where(id => !newIds.ContainsKey(id)).ToHashSet();
        if (replay.Count != 0)
        {
            foreach (var tracked in db.ChangeTracker.Entries<AuditExecutionLinkEntity>()
                         .Where(e => e.State == EntityState.Added && e.Entity.Channel == channel))
                if (replay.Remove(tracked.Entity.LogicalId)) Verify(tracked.Entity);
            foreach (var chunk in replay.Chunk(500))
                foreach (var stored in await set.AsNoTracking()
                             .Where(x => x.Channel == channel && chunk.Contains(x.LogicalId)).ToListAsync(ct))
                    Verify(stored);
        }
        set.AddRange(candidates.Values.Where(x => newIds.ContainsKey(x.LogicalId)));

        void Verify(AuditExecutionLinkEntity existing)
        {
            var candidate = candidates[existing.LogicalId];
            if (candidate.TenantId != existing.TenantId || candidate.ExecutionId != existing.ExecutionId ||
                candidate.AttemptId != existing.AttemptId || candidate.OperationKey != existing.OperationKey ||
                candidate.TraceId != existing.TraceId || candidate.ServerSpanId != existing.ServerSpanId ||
                candidate.TraceFlags != existing.TraceFlags)
                throw new AuditIdentityConflictException([existing.LogicalId]);
        }
    }
}
