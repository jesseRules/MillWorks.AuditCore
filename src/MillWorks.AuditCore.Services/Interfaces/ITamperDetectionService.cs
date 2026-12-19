using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.Abstractions.Models;

namespace MillWorks.AuditCore.Services.TamperDetection.Interfaces;

/// <summary>
/// Interface for tamper detection service
/// </summary>
public interface ITamperDetectionService
{
    /// <summary>
    /// Creates an integrity record for a given audit event. The record is appended to the chain derived
    /// from <see cref="AuditIntegrityDto.TenantId"/>: that tenant's chain, or the system chain when the
    /// event has no tenant. The caller must pass the event's tenant id; it does not choose a chain.
    /// </summary>
    /// <param name="auditEvent"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<AuditIntegrityDto> CreateIntegrityRecordAsync(AuditIntegrityDto auditEvent,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates integrity records for a batch of audit events atomically. Events are grouped by the chain
    /// derived from each event's <see cref="AuditIntegrityDto.TenantId"/> and chained sequentially within
    /// their own chain, keeping the input order. All chain locks are taken in one fixed order inside one
    /// transaction.
    /// </summary>
    Task<IReadOnlyList<AuditIntegrityDto>> CreateIntegrityRecordBatchAsync(
        IReadOnlyList<AuditIntegrityDto> auditEvents, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies the integrity of a specific audit event by its ID.
    /// </summary>
    /// <param name="eventId"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<bool> VerifyIntegrityAsync(Guid eventId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies one integrity chain within a specified date range: hash links between consecutive
    /// records, each record's hash, HMAC, checksum and signature, and that each record is in the chain
    /// its event belongs to.
    /// </summary>
    /// <param name="scope">The chain to verify. Authorizing the caller for this scope is the host's job.</param>
    /// <param name="startDate"></param>
    /// <param name="endDate"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<TamperDetectionResult> VerifyChainIntegrityAsync(AuditChainScope scope, DateTimeOffset? startDate = null,
        DateTimeOffset? endDate = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies that one chain's sequence numbers are distinct and contiguous.
    /// </summary>
    /// <param name="scope">The chain to verify.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<bool> VerifySequenceIntegrityAsync(AuditChainScope scope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Detects tampering in one chain within a specified time frame.
    /// </summary>
    /// <param name="scope">The chain to check. Every returned alert carries its chain id.</param>
    /// <param name="hoursBack"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<List<TamperAlert>> DetectTamperingAsync(AuditChainScope scope, int hoursBack = 24,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the chains that have at least one integrity record, one page at a time, for hosts that
    /// verify every chain on a schedule. Pass <c>null</c> for the first page, then the last returned
    /// scope to advance; an empty or short page ends the listing. The order is the database's
    /// <c>ChainId</c> order and is stable between calls.
    /// </summary>
    /// <param name="after">Exclusive lower bound, or <c>null</c> to start from the beginning.</param>
    /// <param name="take">Maximum number of chains to return; at least 1.</param>
    /// <param name="cancellationToken"></param>
    Task<IReadOnlyList<AuditChainScope>> ListChainsAsync(AuditChainScope? after, int take,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Exports the integrity proof for a specific audit event as a byte array. The proof names the
    /// chain the record belongs to.
    /// </summary>
    /// <param name="eventId"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<byte[]> ExportIntegrityProofAsync(Guid eventId, CancellationToken cancellationToken = default);

}