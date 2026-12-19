using MillWorks.AuditCore.Abstractions.Dto;

namespace MillWorks.AuditCore.Services.TamperDetection.Interfaces;

/// <summary>
/// Rebuilds the integrity chains from the stored audit events.
/// </summary>
/// <remarks>
/// <para>
/// This is a one-time upgrade for databases that hold integrity records written before chains were
/// scoped per tenant. Those records all sit in the system chain. The rebuild removes them and writes
/// a new record for each of their events in the chain the event's tenant owns, under the current
/// algorithm version. Audit events themselves are never changed or deleted.
/// </para>
/// <para>
/// It discards the previous chain: the new records are signed now, with the current key, and carry the
/// time of the rebuild as their trusted timestamp. Evidence that the old chain was intact before the
/// rebuild is lost. Only a host operator who has decided that is acceptable should call this. The
/// library does not authorize the caller.
/// </para>
/// <para>
/// It is safe to run while events are being written, safe to interrupt and safe to run again: a second
/// run continues with the events that still have no record and does nothing once none are left.
/// </para>
/// </remarks>
public interface IAuditIntegrityRebuildService
{
    /// <summary>
    /// Removes integrity records older than the current algorithm version and re-chains their events.
    /// </summary>
    /// <param name="batchSize">Events handled per transaction; between 1 and 5,000.</param>
    /// <param name="cancellationToken"></param>
    Task<IntegrityChainRebuildResult> RebuildLegacyChainsAsync(int batchSize = 500,
        CancellationToken cancellationToken = default);
}
