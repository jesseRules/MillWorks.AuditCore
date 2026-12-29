using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;

namespace MillWorks.AuditCore.EntityFramework.Repositories;

public sealed class AuditExecutionLinkRepository(AuditDbContext db, AuditCustodyDbContext custody) : IAuditExecutionLinkRepository
{
    private IQueryable<AuditExecutionLinkEntity> Scoped(Guid tenantId, string channel)
    {
        if (tenantId == Guid.Empty || channel is not ("entity" or "event" or "outbox"))
            throw new ArgumentException("An audit tenant and known identity channel are required.");
        var store = channel == "outbox" ? custody : db;
        return store.Set<AuditExecutionLinkEntity>().AsNoTracking()
            .Where(x => x.Channel == channel && x.TenantId == tenantId);
    }

    public Task<AuditExecutionLinkEntity?> FindAsync(Guid tenantId, string channel, Guid logicalId, CancellationToken ct)
        => Scoped(tenantId, channel).SingleOrDefaultAsync(x => x.LogicalId == logicalId, ct);

    // The caller supplies a policy-approved cutoff. No cascade to receipts or audit records.
    public Task<int> ExpireAsync(Guid tenantId, string channel, DateTimeOffset before, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 500);
        var eligible = Scoped(tenantId, channel).Where(x => x.AcceptedAt < before);
        var keys = eligible.OrderBy(x => x.AcceptedAt).ThenBy(x => x.LogicalId)
            .Take(limit).Select(x => x.LogicalId);
        return eligible.Where(x => keys.Contains(x.LogicalId)).ExecuteDeleteAsync(ct);
    }
}
