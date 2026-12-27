using MillWorks.AuditCore.EntityFramework.Entities;

namespace MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;

/// <summary>Internal operational evidence. The caller must independently authorize the source
/// resource and trace. Only tenant-owned keys may enter this repository.</summary>
public interface IAuditExecutionLinkRepository
{
    Task<AuditExecutionLinkEntity?> FindAsync(Guid tenantId, string channel, Guid logicalId, CancellationToken ct);
    Task<int> ExpireAsync(Guid tenantId, string channel, DateTimeOffset before, int limit, CancellationToken ct);
}
