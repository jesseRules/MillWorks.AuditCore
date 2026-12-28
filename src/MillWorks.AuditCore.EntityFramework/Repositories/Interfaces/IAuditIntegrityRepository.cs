using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.EntityFramework.Entities;

namespace MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;

/// <summary>
/// Interface for Audit Integrity Repository
/// </summary>
public interface IAuditIntegrityRepository : IRepository<AuditIntegrityEntity>
{
    /// <summary>
    /// Gets the audit integrity record for a specific event.
    /// </summary>
    /// <param name="eventId"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<AuditIntegrityEntity?> GetByEventIdAsync(Guid eventId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the head of one chain: its record with the highest sequence number, or <c>null</c> when the
    /// chain has no records yet.
    /// </summary>
    /// <param name="chainId">The chain to read (<c>AuditChainScope.ChainId</c>).</param>
    /// <param name="cancellationToken"></param>
    Task<AuditIntegrityEntity?> GetLatestBySequenceAsync(Guid chainId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets one chain's audit integrity records within a sequence number range.
    /// </summary>
    /// <param name="chainId">The chain to read.</param>
    /// <param name="startSequence"></param>
    /// <param name="endSequence"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<IEnumerable<AuditIntegrityEntity>> GetBySequenceRangeAsync(Guid chainId, long startSequence,
        long endSequence, CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates one chain by checking hash linkage between consecutive records.
    /// Returns a detailed result that distinguishes "no data" from "valid" and validates
    /// boundary sequence numbers against the requested range.
    /// </summary>
    /// <param name="chainId">The chain to validate.</param>
    /// <param name="startSequence"></param>
    /// <param name="endSequence"></param>
    /// <param name="cancellationToken"></param>
    /// <returns>A result containing validity status and details about any issues found.</returns>
    Task<ChainValidationResult> ValidateIntegrityChainWithDetailsAsync(
        Guid chainId,
        long startSequence,
        long endSequence,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates one chain by checking hash linkage between consecutive records.
    /// Legacy method - use <see cref="ValidateIntegrityChainWithDetailsAsync"/> for boundary validation.
    /// </summary>
    /// <param name="chainId">The chain to validate.</param>
    /// <param name="startSequence"></param>
    /// <param name="endSequence"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<bool> ValidateIntegrityChainAsync(Guid chainId, long startSequence, long endSequence,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns MAX(SequenceNumber) + 1 within one chain (1 for an empty chain). Safe under that chain's
    /// append lock held by <c>TamperDetectionService</c>; not safe to call outside that lock.
    /// </summary>
    Task<long> GetNextSequenceNumberAsync(Guid chainId, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when <see cref="AcquireAppendLockAsync"/> takes a real cross-process lock on
    /// the active EF provider (SQL Server's <c>sp_getapplock</c>). False when it is a
    /// no-op (e.g. the SQLite test provider); in that case the caller is responsible
    /// for process-local serialization of the hash-chain append.
    /// </summary>
    bool SupportsCrossProcessAppendLock { get; }

    /// <summary>
    /// Acquires an exclusive database-level lock named <c>audit:integrity:append:{chainId:N}</c> bound
    /// to the current transaction. Serializes appends to one chain across every process talking
    /// to the same database, removing the duplicate-key race on
    /// (<c>ChainId</c>, <c>SequenceNumber</c>). Appends to different chains do not wait on each other.
    /// A caller that appends to several chains in one transaction must take the locks in one fixed
    /// order so two such callers cannot deadlock.
    /// <para>
    /// On SQL Server, uses <c>sp_getapplock</c> with <c>LockOwner='Transaction'</c>; the lock
    /// auto-releases when the enclosing transaction commits, rolls back, or the connection
    /// drops — there is no lease TTL to expire mid-critical-section. On other providers
    /// (e.g. SQLite test harness) this is a no-op; <see cref="SupportsCrossProcessAppendLock"/>
    /// tells the caller whether to arrange its own serialization.
    /// </para>
    /// <para>Must be called inside an active transaction.</para>
    /// </summary>
    /// <exception cref="InvalidOperationException">No active transaction.</exception>
    /// <exception cref="TimeoutException"><c>sp_getapplock</c> returned a negative code
    /// (timeout, cancel, deadlock, or parameter fault).</exception>
    Task AcquireAppendLockAsync(Guid chainId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets audit integrity records by algorithm version.
    /// </summary>
    /// <param name="algorithmVersion"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<IEnumerable<AuditIntegrityEntity>> GetByAlgorithmVersionAsync(int algorithmVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets audit integrity records within a trusted timestamp range.
    /// </summary>
    /// <param name="startDate"></param>
    /// <param name="endDate"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<IEnumerable<AuditIntegrityEntity>> GetByTrustedTimestampRangeAsync(DateTimeOffset startDate,
        DateTimeOffset endDate, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets one chain's audit integrity records with their associated audit events ordered by sequence number.
    /// </summary>
    /// <param name="chainId">The chain to read.</param>
    /// <param name="startDate"></param>
    /// <param name="endDate"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<IEnumerable<AuditIntegrityEntity>> GetWithAuditEventsAsync(Guid chainId, DateTimeOffset? startDate = null,
        DateTimeOffset? endDate = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a page of one chain's audit integrity records with their associated audit events, ordered by
    /// sequence number. Use this instead of <see cref="GetWithAuditEventsAsync"/> when the result set may be large.
    /// </summary>
    /// <param name="chainId">The chain to read.</param>
    /// <param name="startDate">Optional start date filter on TrustedTimestamp.</param>
    /// <param name="endDate">Optional end date filter on TrustedTimestamp.</param>
    /// <param name="skip">Number of records to skip.</param>
    /// <param name="take">Number of records to return.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<List<AuditIntegrityEntity>> GetWithAuditEventsPagedAsync(
        Guid chainId,
        DateTimeOffset? startDate,
        DateTimeOffset? endDate,
        int skip,
        int take,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the next page of one chain's audit integrity records (with only the event fields used for verification) whose
    /// <see cref="AuditIntegrityEntity.SequenceNumber"/> is strictly greater than
    /// <paramref name="afterSequenceNumber"/>, ordered by sequence number.
    /// <para>
    /// Only verification inputs and identity are populated. Creation metadata and Parameters are omitted.
    /// Keyset (seek) pagination over the unique chain and sequence keys —
    /// unlike <see cref="GetWithAuditEventsPagedAsync"/> this stays O(rows) as the caller walks
    /// the chain, with no growing OFFSET cost and no sort. Start just before the window minimum
    /// and then pass the last returned sequence number to advance.
    /// </para>
    /// </summary>
    /// <param name="chainId">The chain to read.</param>
    /// <param name="startDate">Optional start date filter on TrustedTimestamp.</param>
    /// <param name="endDate">Optional end date filter on TrustedTimestamp.</param>
    /// <param name="afterSequenceNumber">Exclusive lower bound on SequenceNumber, or null for no lower bound.</param>
    /// <param name="take">Maximum number of records to return.</param>
    /// <param name="cancellationToken"></param>
    Task<List<AuditIntegrityEntity>> GetVerificationPageAsync(
        Guid chainId,
        DateTimeOffset? startDate,
        DateTimeOffset? endDate,
        long? afterSequenceNumber,
        int take,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the count and minimum sequence in one chain's inclusive timestamp window.
    /// FirstSequence is meaningful only when Count is positive.
    /// </summary>
    Task<(int Count, long FirstSequence)> GetVerificationWindowAsync(
        Guid chainId,
        DateTimeOffset? startDate = null,
        DateTimeOffset? endDate = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks that one chain's sequence numbers are distinct and contiguous using database aggregates.
    /// An empty chain is valid; the first sequence number need not be 1.
    /// SQL Server uses a separate read-only SERIALIZABLE transaction, with two-second
    /// commands, at most two transient retries, and a seven-second overall cancellation
    /// deadline. Caller transactions are not reused. Failed/incomplete reads throw;
    /// only a successfully read invalid summary returns false.
    /// </summary>
    /// <param name="chainId">The chain to check.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<bool> IsSequenceContiguousAsync(Guid chainId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the chains that have at least one integrity record, one page at a time, in the database's
    /// <c>ChainId</c> order. Pass <c>null</c> for the first page, then the last returned id to advance;
    /// an empty or short page ends the listing. The system chain is returned like any other chain when it
    /// has records.
    /// </summary>
    /// <param name="afterChainId">Exclusive lower bound, or <c>null</c> to start from the beginning.</param>
    /// <param name="take">Maximum number of chain ids to return; at least 1.</param>
    /// <param name="cancellationToken"></param>
    Task<List<Guid>> GetChainIdsAsync(Guid? afterChainId, int take, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes up to <paramref name="take"/> integrity records written under an algorithm version older
    /// than <paramref name="algorithmVersion"/>, without loading them. Used only by the chain rebuild,
    /// which re-creates a record for every event whose record it removes.
    /// </summary>
    /// <returns>The number of records deleted; 0 when none are left.</returns>
    Task<int> DeleteBelowAlgorithmVersionAsync(int algorithmVersion, int take,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams integrity records for the given event IDs in chunks, without buffering the
    /// full result set. IDs are queried in batches to stay within relational parameter limits.
    /// Intended for archival and bulk export scenarios.
    /// </summary>
    IAsyncEnumerable<AuditIntegrityEntity> StreamByEventIdsAsync(
        IReadOnlyList<Guid> eventIds,
        CancellationToken cancellationToken = default);

    /// <summary>Reads the first retained link inside the caller's archive transaction.</summary>
    Task<AuditIntegrityEntity?> GetFirstBySequenceAsync(Guid chainId, CancellationToken cancellationToken);
}