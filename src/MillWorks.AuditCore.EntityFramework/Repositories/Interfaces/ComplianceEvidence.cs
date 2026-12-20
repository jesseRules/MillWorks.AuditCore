using MillWorks.AuditCore.EntityFramework.Entities;

namespace MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;

/// <summary>Explicit evidence partition selected by the host authorization boundary.</summary>
public sealed record ComplianceScope
{
    private ComplianceScope(Guid? tenantId) => TenantId = tenantId;

    /// <summary>Null exclusively identifies unattributed platform evidence.</summary>
    public Guid? TenantId { get; }

    /// <summary>Restrict reads to the authorized tenant.</summary>
    public static ComplianceScope Tenant(Guid id) => id != Guid.Empty
        ? new(id) : throw new ArgumentException("Empty tenant.", nameof(id));

    /// <summary>Only for platform-authorized investigations of missing attribution.</summary>
    public static ComplianceScope Unattributed { get; } = new((Guid?)null);
}

/// <summary>Host authority, evaluated for every call including evidence reuse.</summary>
public interface IComplianceScopeProvider
{
    /// <summary>Refuse unresolved or unauthorized operations.</summary>
    ComplianceScope RequireScope();
}

/// <summary>Validator inputs and database-collation matches from one statement.</summary>
public sealed record ComplianceEvidence(List<AuditEventEntity> Events, int Unprotected,
    int Users, int Updates, int Security, int Deletes)
{
    /// <summary>Maximum projected events per authorized window.</summary>
    public const int RowLimit = 10_000;

    /// <summary>All matching rows, including those omitted from the projection.</summary>
    public int TotalEvents { get; init; } = Events.Count;

    /// <summary>Content rules require a complete projection.</summary>
    public bool IsTruncated => TotalEvents != Events.Count;
}
