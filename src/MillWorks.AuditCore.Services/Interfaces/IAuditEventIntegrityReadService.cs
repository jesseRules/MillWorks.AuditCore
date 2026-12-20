namespace MillWorks.AuditCore.Services.TamperDetection.Interfaces;

/// <summary>Verifies integrity for an exact event under a scope established by the caller.</summary>
public interface IAuditEventIntegrityReadService
{
    /// <summary>
    /// Verifies the matching event without recording a security alert. Returns null if the event
    /// is unavailable in the supplied scope and false if its evidence is missing or invalid.
    /// </summary>
    Task<bool?> VerifyAsync(AuditEventIntegrityTarget target, CancellationToken cancellationToken = default);
}

/// <summary>The tenant and resource identity of an event authorized for verification. Both entity fields must be nonblank or both null for a recordless event.</summary>
public sealed record AuditEventIntegrityTarget(Guid TenantId, Guid EventId, string? EntityType, string? EntityId,
    string? EventType);
