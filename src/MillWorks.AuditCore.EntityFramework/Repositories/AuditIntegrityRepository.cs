using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;

namespace MillWorks.AuditCore.EntityFramework.Repositories;

/// <summary>
/// AuditIntegrityRepository provides methods to interact with audit integrity records for tamper evidence and blockchain-style verification.
/// </summary>
/// <param name="context"></param>
public sealed class AuditIntegrityRepository(AuditDbContext context)
    : Repository<AuditIntegrityEntity>(context), IAuditIntegrityRepository
{
    /// <summary>
    /// Gets the audit integrity record for a specific event.
    /// </summary>
    /// <param name="eventId"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task<AuditIntegrityEntity?> GetByEventIdAsync(Guid eventId,
        CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .FirstOrDefaultAsync(ai => ai.EventId == eventId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<AuditIntegrityEntity?> GetLatestBySequenceAsync(Guid chainId,
        CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ai => ai.ChainId == chainId)
            .OrderByDescending(static ai => ai.SequenceNumber)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditIntegrityEntity>> GetBySequenceRangeAsync(Guid chainId, long startSequence,
        long endSequence, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ai => ai.ChainId == chainId && ai.SequenceNumber >= startSequence && ai.SequenceNumber <= endSequence)
            .OrderBy(static ai => ai.SequenceNumber)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ChainValidationResult> ValidateIntegrityChainWithDetailsAsync(
        Guid chainId,
        long startSequence,
        long endSequence,
        CancellationToken cancellationToken = default)
    {
        // Validates boundary sequence numbers against the requested range (#6) and distinguishes
        // "no data" from "valid".
        var records = await DbSet.AsNoTracking()
            .Where(ai => ai.ChainId == chainId && ai.SequenceNumber >= startSequence && ai.SequenceNumber <= endSequence)
            .OrderBy(static ai => ai.SequenceNumber)
            .ToListAsync(cancellationToken);

        if (records.Count == 0)
        {
            return new ChainValidationResult
            {
                IsValid = false,
                IsEmpty = true,
                Message = $"No records found in range [{startSequence}, {endSequence}]"
            };
        }

        // #6: Validate boundary sequence numbers against the requested range
        if (records[0].SequenceNumber != startSequence)
        {
            return new ChainValidationResult
            {
                IsValid = false,
                Message =
                    $"First record sequence {records[0].SequenceNumber} does not match requested start {startSequence} (possible truncation)"
            };
        }

        if (records[^1].SequenceNumber != endSequence)
        {
            return new ChainValidationResult
            {
                IsValid = false,
                Message =
                    $"Last record sequence {records[^1].SequenceNumber} does not match requested end {endSequence} (possible truncation)"
            };
        }

        // Validate chain linkage
        for (int i = 1; i < records.Count; i++)
        {
            var current = records[i];
            var previous = records[i - 1];

            // Check if current record's PreviousEventHash matches previous record's EventHash
            if (current.PreviousEventHash != previous.EventHash)
            {
                return new ChainValidationResult
                {
                    IsValid = false,
                    Message = $"Chain broken at sequence {current.SequenceNumber}: PreviousEventHash does not match"
                };
            }

            // Verify sequence continuity
            if (current.SequenceNumber != previous.SequenceNumber + 1)
            {
                return new ChainValidationResult
                {
                    IsValid = false,
                    Message = $"Sequence gap between {previous.SequenceNumber} and {current.SequenceNumber}"
                };
            }
        }

        return new ChainValidationResult
        {
            IsValid = true,
            RecordCount = records.Count
        };
    }

    /// <inheritdoc />
    public async Task<bool> ValidateIntegrityChainAsync(Guid chainId, long startSequence, long endSequence,
        CancellationToken cancellationToken = default)
    {
        var result = await ValidateIntegrityChainWithDetailsAsync(chainId, startSequence, endSequence,
            cancellationToken);
        // For backward compatibility, treat empty as valid (callers may depend on this)
        return result.IsValid || result.IsEmpty;
    }

    /// <inheritdoc />
    public async Task<long> GetNextSequenceNumberAsync(Guid chainId, CancellationToken cancellationToken = default)
    {
        var maxSequence = await DbSet.AsNoTracking()
            .Where(ai => ai.ChainId == chainId)
            .MaxAsync(static ai => (long?)ai.SequenceNumber, cancellationToken);

        return (maxSequence ?? 0) + 1;
    }

    /// <inheritdoc />
    public bool SupportsCrossProcessAppendLock => Context.Database.IsSqlServer();

    /// <inheritdoc />
    public async Task AcquireAppendLockAsync(Guid chainId, CancellationToken cancellationToken = default)
    {
        // Non-SQL-Server providers (SQLite in tests) don't support sp_getapplock.
        // SQLite serializes writes natively; the caller checks
        // SupportsCrossProcessAppendLock and arranges process-local serialization.
        if (!Context.Database.IsSqlServer())
        {
            return;
        }

        var transaction = Context.Database.CurrentTransaction
                          ?? throw new InvalidOperationException(
                              "AcquireAppendLockAsync must be called inside an active transaction.");

        var connection = Context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = ((IInfrastructure<DbTransaction>)transaction).Instance;
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.CommandText = "sp_getapplock";
        // Slightly above @LockTimeout so a timed-out applock surfaces via the return
        // code rather than a command-level SQL timeout.
        cmd.CommandTimeout = 35;

        var returnValue = cmd.CreateParameter();
        returnValue.Direction = ParameterDirection.ReturnValue;
        returnValue.DbType = DbType.Int32;
        cmd.Parameters.Add(returnValue);

        // One lock per chain: appends to different tenants' chains never wait on each other.
        var resource = AppendLockResource(chainId);
        AddInputParameter(cmd, "@Resource", DbType.String, resource);
        AddInputParameter(cmd, "@LockMode", DbType.String, "Exclusive");
        AddInputParameter(cmd, "@LockOwner", DbType.String, "Transaction");
        AddInputParameter(cmd, "@LockTimeout", DbType.Int32, 30_000);

        await cmd.ExecuteNonQueryAsync(cancellationToken);

        // sp_getapplock return codes:
        //   0  = granted synchronously
        //   1  = granted after waiting
        //  -1  = lock request timed out
        //  -2  = lock request cancelled
        //  -3  = lock request chosen as deadlock victim
        // -999 = parameter/call fault
        var code = returnValue.Value is int v ? v : -999;
        if (code < 0)
        {
            throw new TimeoutException(
                $"Failed to acquire {resource} applock (sp_getapplock returned {code}).");
        }
    }

    /// <summary>
    /// The <c>sp_getapplock</c> resource name that serializes appends to one chain.
    /// </summary>
    public static string AppendLockResource(Guid chainId) => $"audit:integrity:append:{chainId:N}";

    /// <summary>
    /// Helper method to add input parameters to a DbCommand for sp_getapplock.
    /// </summary>
    /// <param name="cmd"></param>
    /// <param name="name"></param>
    /// <param name="type"></param>
    /// <param name="value"></param>
    private static void AddInputParameter(DbCommand cmd, string name, DbType type, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = type;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    /// <summary>
    /// Gets audit integrity records by algorithm version.
    /// </summary>
    /// <param name="algorithmVersion"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task<IEnumerable<AuditIntegrityEntity>> GetByAlgorithmVersionAsync(int algorithmVersion,
        CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ai => ai.AlgorithmVersion == algorithmVersion)
            .OrderBy(static ai => ai.ChainId)
            .ThenBy(static ai => ai.SequenceNumber)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Gets audit integrity records within a trusted timestamp range.
    /// </summary>
    /// <param name="startDate"></param>
    /// <param name="endDate"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task<IEnumerable<AuditIntegrityEntity>> GetByTrustedTimestampRangeAsync(DateTimeOffset startDate,
        DateTimeOffset endDate, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ai => ai.TrustedTimestamp >= startDate && ai.TrustedTimestamp <= endDate)
            .OrderBy(static ai => ai.TrustedTimestamp)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditIntegrityEntity>> GetWithAuditEventsAsync(Guid chainId,
        DateTimeOffset? startDate = null, DateTimeOffset? endDate = null,
        CancellationToken cancellationToken = default)
    {
        var query = DbSet.AsNoTracking()
            .Include(static i => i.AuditEvent)
            .Where(i => i.ChainId == chainId);

        if (startDate.HasValue)
        {
            query = query.Where(i => i.TrustedTimestamp >= startDate.Value);
        }

        if (endDate.HasValue)
        {
            query = query.Where(i => i.TrustedTimestamp <= endDate.Value);
        }

        return await query
            .OrderBy(static i => i.SequenceNumber)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<AuditIntegrityEntity>> GetWithAuditEventsPagedAsync(
        Guid chainId,
        DateTimeOffset? startDate,
        DateTimeOffset? endDate,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        var query = DbSet.AsNoTracking()
            .Include(static i => i.AuditEvent)
            .Where(i => i.ChainId == chainId);

        if (startDate.HasValue)
        {
            query = query.Where(i => i.TrustedTimestamp >= startDate.Value);
        }

        if (endDate.HasValue)
        {
            query = query.Where(i => i.TrustedTimestamp <= endDate.Value);
        }

        return await query
            .OrderBy(static i => i.SequenceNumber)
            .Skip(skip)
            .Take(take)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<AuditIntegrityEntity>> GetVerificationPageAsync(
        Guid chainId,
        DateTimeOffset? startDate,
        DateTimeOffset? endDate,
        long? afterSequenceNumber,
        int take,
        CancellationToken cancellationToken = default)
    {
        var query = VerificationWindow(chainId, startDate, endDate);
        if (afterSequenceNumber.HasValue)
            query = query.Where(i => i.SequenceNumber > afterSequenceNumber.Value);

        // Page first and preserve dangling records as findings even if the FK is absent.
        var page = query.OrderBy(i => i.SequenceNumber).Take(take);
        var rows = await (from i in page
                          join e in Context.AuditEvents on i.EventId equals e.EventId into events
                          from e in events.DefaultIfEmpty()
                          orderby i.SequenceNumber
                          select new
                          {
                              Integrity = new AuditIntegrityEntity
                              {
                                  Id = i.Id, ChainId = i.ChainId, SequenceNumber = i.SequenceNumber,
                                  TrustedTimestamp = i.TrustedTimestamp, EventId = i.EventId,
                                  EventHash = i.EventHash, PreviousEventHash = i.PreviousEventHash,
                                  Checksum = i.Checksum, AlgorithmVersion = i.AlgorithmVersion,
                                  DigitalSignature = i.DigitalSignature, DigitalSignatureKeyId = i.DigitalSignatureKeyId,
                                  HmacSignature = i.HmacSignature, HmacKeyId = i.HmacKeyId
                              },
                              Event = e == null ? null : new AuditEventEntity
                              {
                                  EventId = e.EventId, TenantId = e.TenantId, EventType = e.EventType,
                                  User = e.User, UserId = e.UserId, InsertedDate = e.InsertedDate,
                                  JsonData = e.JsonData
                              }
                          }).AsNoTracking().ToListAsync(cancellationToken);
        foreach (var row in rows)
            row.Integrity.AuditEvent = row.Event;
        return rows.Select(row => row.Integrity).ToList();
    }

    /// <inheritdoc />
    public async Task<(int Count, long FirstSequence)> GetVerificationWindowAsync(
        Guid chainId,
        DateTimeOffset? startDate = null,
        DateTimeOffset? endDate = null,
        CancellationToken cancellationToken = default)
    {
        // The compact chain index covers both aggregates. Timestamps need not follow
        // sequence order, so the earliest timestamp is not a safe starting cursor.
        var window = await VerificationWindow(chainId, startDate, endDate)
            .GroupBy(i => i.ChainId)
            .Select(g => new { Count = g.Count(), FirstSequence = g.Min(i => i.SequenceNumber) })
            .SingleOrDefaultAsync(cancellationToken);
        return window is null ? default : (window.Count, window.FirstSequence);
    }

    private IQueryable<AuditIntegrityEntity> VerificationWindow(
        Guid chainId, DateTimeOffset? startDate, DateTimeOffset? endDate)
    {
        var query = DbSet.AsNoTracking().Where(i => i.ChainId == chainId);

        if (startDate.HasValue)
        {
            query = query.Where(i => i.TrustedTimestamp >= startDate.Value);
        }

        if (endDate.HasValue)
        {
            query = query.Where(i => i.TrustedTimestamp <= endDate.Value);
        }

        return query;
    }

    /// <inheritdoc />
    public async Task<bool> IsSequenceContiguousAsync(Guid chainId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Context.Database.IsSqlServer())
            return await ReadSequenceSummaryAsync(Context, chainId, cancellationToken);

        // Do not inherit an ambient/caller transaction, a possibly weaker isolation level,
        // or its tracked changes. Each retry gets its own connection, context and transaction.
        using var suppressed = new System.Transactions.TransactionScope(
            System.Transactions.TransactionScopeOption.Suppress,
            System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Reserve the last 250 ms of the seven-second budget for transaction/connection cleanup.
        deadline.CancelAfter(TimeSpan.FromMilliseconds(6750));
        try
        {
            for (var attempt = 0;; attempt++)
            {
                try
                {
                    return await ReadSerializableSequenceSummaryAsync(chainId, deadline.Token);
                }
                catch (SqlException ex) when (attempt < 2 &&
                                              ex.Number is 1205 or 1222 or -2 && !deadline.IsCancellationRequested)
                {
                    // A failed/blocked read is not corruption. Retry only transient database
                    // failures, never a valid summary that actually reports a gap/duplicate.
                    await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested &&
                                                    deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Sequence validation did not complete within its seven-second deadline.", ex);
        }
    }

    private async Task<bool> ReadSerializableSequenceSummaryAsync(Guid chainId,
        CancellationToken cancellationToken)
    {
        // Clone preserves SqlCredential/token authentication as well as connection-string
        // credentials, even if the original open connection hides its password.
        await using var connection = (SqlConnection)((ICloneable)Context.Database.GetDbConnection()).Clone();
        // Do not rebuild ConnectionString: an already-open source can hide its password,
        // whereas SqlConnection.Clone retains its private authentication state. Ambient
        // enlistment is suppressed above; opening is bounded by the overall cancellation token.

        // Retain the configured model (including custom schema), logging and interceptors,
        // but disable provider retries: this method owns the bounded fresh-context retry loop.
        var sourceOptions = Context.GetService<IDbContextOptions>();
        var options = new DbContextOptionsBuilder<AuditDbContext>(
                new DbContextOptions<AuditDbContext>(sourceOptions.Extensions.ToDictionary(static e => e.GetType())))
            .UseSqlServer(connection, static sql => sql.CommandTimeout(2)
                .ExecutionStrategy(static dependencies => new NonRetryingExecutionStrategy(dependencies)))
            .UseModel(Context.Model)
            .Options;
        await using var readContext = new AuditDbContext(options);
        await readContext.Database.OpenConnectionAsync(cancellationToken);
        // Bound lock waits below the per-command deadline so SQL can report a retryable 1222.
        await readContext.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 1500;", cancellationToken);
        await using var transaction = await readContext.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        var result = await ReadSequenceSummaryAsync(readContext, chainId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<bool> ReadSequenceSummaryAsync(AuditDbContext readContext, Guid chainId,
        CancellationToken cancellationToken)
    {
        // One aggregate result instead of transferring the entire sequence column.
        // Distinct count also detects duplicates when the unique index is absent or damaged.
        var summary = await readContext.AuditIntegrity.AsNoTracking()
            .Where(ai => ai.ChainId == chainId)
            .GroupBy(static ai => 1)
            .Select(static group => new
            {
                Count = group.LongCount(),
                DistinctCount = group.Select(static ai => ai.SequenceNumber).Distinct().LongCount(),
                Minimum = group.Min(static ai => ai.SequenceNumber),
                Maximum = group.Max(static ai => ai.SequenceNumber)
            })
            .SingleOrDefaultAsync(cancellationToken);

        // Decimal arithmetic keeps the range calculation safe across the full Int64 domain.
        return summary == null ||
               (summary.Count == summary.DistinctCount &&
                (decimal)summary.Maximum - summary.Minimum + 1 == summary.Count);
    }

    /// <inheritdoc />
    public async Task<List<Guid>> GetChainIdsAsync(Guid? afterChainId, int take,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);

        // Keyset paging in the database's own uniqueidentifier order: the comparison and the ORDER BY
        // are both evaluated by the provider, so the page boundary is consistent even though that
        // order differs from Guid.CompareTo in .NET.
        var query = DbSet.AsNoTracking().Select(static ai => ai.ChainId).Distinct();
        if (afterChainId is { } after)
        {
            query = query.Where(chainId => chainId.CompareTo(after) > 0);
        }

        return await query
            .OrderBy(static chainId => chainId)
            .Take(take)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AuditIntegrityEntity> StreamByEventIdsAsync(
        IReadOnlyList<Guid> eventIds,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        const int batchSize = 500;

        for (var offset = 0; offset < eventIds.Count; offset += batchSize)
        {
            var end = Math.Min(offset + batchSize, eventIds.Count);
            var batch = new Guid[end - offset];
            for (var i = offset; i < end; i++)
            {
                batch[i - offset] = eventIds[i];
            }

            var records = await DbSet.AsNoTracking()
                .Where(ai => ((IEnumerable<Guid>)batch).Contains(ai.EventId))
                .OrderBy(static ai => ai.ChainId)
                .ThenBy(static ai => ai.SequenceNumber)
                .ToListAsync(cancellationToken);

            foreach (var record in records)
            {
                yield return record;
            }
        }
    }

    /// <inheritdoc />
    public async Task<int> DeleteBelowAlgorithmVersionAsync(int algorithmVersion, int take,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);

        // Two statements instead of DELETE TOP: the id list keeps the statement portable across providers.
        var eventIds = await DbSet.AsNoTracking()
            .Where(ai => ai.AlgorithmVersion < algorithmVersion)
            .OrderBy(static ai => ai.ChainId)
            .ThenBy(static ai => ai.SequenceNumber)
            .Select(static ai => ai.EventId)
            .Take(take)
            .ToListAsync(cancellationToken);
        if (eventIds.Count == 0)
            return 0;

        return await DbSet
            .Where(ai => eventIds.Contains(ai.EventId) && ai.AlgorithmVersion < algorithmVersion)
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task<AuditIntegrityEntity?> GetFirstBySequenceAsync(Guid chainId, CancellationToken cancellationToken) =>
        DbSet.AsNoTracking().Where(i => i.ChainId == chainId)
            .OrderBy(i => i.SequenceNumber).FirstOrDefaultAsync(cancellationToken);
}
