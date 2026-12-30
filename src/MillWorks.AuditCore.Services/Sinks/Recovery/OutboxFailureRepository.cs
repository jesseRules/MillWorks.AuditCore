using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

internal sealed class OutboxFailureRepository(AuditCustodyDbContext db)
{
    // The source key bounds this to one failure. Count all handoff cycles as before,
    // using the OutboxRowId prefix of the unique handoff index. Never select payloads.
    internal Task<AuditOutboxFailureSummary?> InspectAsync(Guid rowId, Guid? tenantId, CancellationToken ct)
    {
        var counts = db.AuditOutboxFailureHandoffs
            .Where(h => h.OutboxRowId == rowId)
            .GroupBy(h => h.OutboxRowId)
            .Select(g => new
            {
                RowId = g.Key,
                Pending = g.Sum(h => h.Status == AuditOutboxHandoffStatus.Pending ||
                    h.Status == AuditOutboxHandoffStatus.Dispatching ? 1 : 0),
                Delivered = g.Sum(h => h.Status == AuditOutboxHandoffStatus.Delivered ? 1 : 0)
            });
        return (from row in db.AuditOutbox.AsNoTracking()
                where row.Id == rowId && row.FailureTenantId == tenantId && row.FailureCycleId != null
                join count in counts on row.Id equals count.RowId into projections
                from count in projections.DefaultIfEmpty()
                select new AuditOutboxFailureSummary(row.Id, row.FailureTenantId, row.FailureCycleId!.Value,
                    row.AttemptCount, row.LastError ?? "write_failed", row.ResolutionId != null,
                    (int?)count.Pending ?? 0, (int?)count.Delivered ?? 0))
            .SingleOrDefaultAsync(ct);
    }
}
