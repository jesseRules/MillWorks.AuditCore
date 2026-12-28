using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;

namespace MillWorks.AuditCore.EntityFramework.Repositories;

/// <summary>
/// AuditEventRepository provides methods to interact with audit events in the system, enabling comprehensive audit trail management and analysis.
/// </summary>
/// <param name="context"></param>
public sealed class AuditEventRepository(AuditDbContext context)
    : Repository<AuditEventEntity>(context), IAuditEventRepository
{
    /// <inheritdoc />
    public async Task<ArchiveWindow> ReadArchiveWindowAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        var candidates = DbSet.AsNoTracking().Where(e => e.InsertedDate < cutoff);
        var range = await candidates.GroupBy(_ => 1).Select(g => new
        {
            Count = g.LongCount(), Oldest = g.Min(e => e.InsertedDate), Newest = g.Max(e => e.InsertedDate)
        }).SingleOrDefaultAsync(ct);
        if (range is null) return new(0, null, null, 0, 0, 0, 0, 0);

        var ids = candidates.Select(e => e.EventId);
        var work = await Context.IntegrityWorkItems.LongCountAsync(w => ids.Contains(w.EventId), ct);
        var security = await Context.SecurityEvents.LongCountAsync(
            x => x.RelatedAuditEventId.HasValue && ids.Contains(x.RelatedAuditEventId.Value), ct);
        var links = Context.AuditIntegrity.AsNoTracking();
        var selected = links.Where(i => ids.Contains(i.EventId));
        var ends = selected.GroupBy(i => i.ChainId).Select(g => new
        {
            Chain = g.Key, Last = g.Max(i => i.SequenceNumber), Count = g.LongCount()
        });
        // One bounded projection per affected chain. Mirror the post-delete successor check.
        var boundaries = await (from end in ends
            join last in links on new { end.Chain, end.Last } equals
                new { Chain = last.ChainId, Last = last.SequenceNumber }
            select new
            {
                end.Count,
                HasSuccessor = links.Any(i => i.ChainId == end.Chain &&
                    i.SequenceNumber == end.Last + 1 && i.PreviousEventHash == last.EventHash),
                HasEarlierSurvivor = links.Any(i => i.ChainId == end.Chain && i.SequenceNumber < end.Last &&
                    (i.AuditEvent!.InsertedDate == null || i.AuditEvent.InsertedDate >= cutoff))
            }).ToListAsync(ct);
        return new(range.Count, range.Oldest, range.Newest, range.Count - boundaries.Sum(x => x.Count),
            work, security, boundaries.Count, boundaries.Count(x => !x.HasSuccessor || x.HasEarlierSurvivor));
    }

    /// <inheritdoc />
    public async Task<ComplianceEvidence> ReadComplianceAsync(ComplianceScope scope,
        DateTimeOffset start, DateTimeOffset end, string[]? types, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var query = DbSet.AsNoTracking().TagWith("AuditCore scoped compliance evidence").Where(e => e.TenantId == scope.TenantId &&
            e.InsertedDate >= start && e.InsertedDate <= end);
        if (types is { Length: > 0 })
            query = query.Where(e => e.EventType != null && types.Contains(e.EventType));

        // Aggregate the entire authorized set using database collation. Join the single
        // summary to bounded details in the same statement, never fetching JsonData.
        // EventId is unique on both sides. Count missing rows in the same aggregate
        // so EF does not repeat the scoped event query in a correlated subquery.
        var coverage = from e in query
                       join i in Context.AuditIntegrity on e.EventId equals i.EventId into matches
                       from i in matches.DefaultIfEmpty()
                       select new { e.EventType, ProtectedId = (Guid?)i.EventId };
        var totals = coverage.GroupBy(_ => 1).Select(g => new
        {
            Total = g.Count(),
            Missing = g.Count(e => e.ProtectedId == null),
            Users = g.Count(e => e.EventType != null && e.EventType.Contains("User")),
            Updates = g.Count(e => e.EventType != null && e.EventType.Contains("Update")),
            Security = g.Count(e => e.EventType != null && e.EventType.Contains("Security")),
            Deletes = g.Count(e => e.EventType != null && e.EventType.Contains("Delete"))
        });
        var details = query.OrderBy(e => e.InsertedDate).ThenBy(e => e.EventId)
            .Take(ComplianceEvidence.RowLimit);
        var rows = from summary in totals
                   from e in details
                   orderby e.InsertedDate, e.EventId
                   select new
                   {
                       summary,
                       Event = new AuditEventEntity
                       {
                           EventId = e.EventId, TenantId = e.TenantId, InsertedDate = e.InsertedDate,
                           EventType = e.EventType, User = e.User, Action = e.Action, EntityType = e.EntityType,
                           IpAddress = e.IpAddress, MachineName = e.MachineName, AssemblyName = e.AssemblyName,
                           CorrelationId = e.CorrelationId
                       }
                   };
        ComplianceEvidence? evidence = null;
        try
        {
            await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(ct))
            {
                var counts = row.summary;
                evidence ??= new ComplianceEvidence([], counts.Missing, counts.Users, counts.Updates,
                    counts.Security, counts.Deletes) { TotalEvents = counts.Total };
                evidence.Events.Add(row.Event);
            }
        }
        catch (System.Data.Common.DbException ex) when (ct.IsCancellationRequested)
        {
            // SqlClient can surface cancellation of an executing reader as a provider error.
            throw new OperationCanceledException("Compliance read cancelled.", ex, ct);
        }
        ct.ThrowIfCancellationRequested();
        return evidence ?? new([], 0, 0, 0, 0, 0);
    }


    /// <inheritdoc />
    public override async Task<(IEnumerable<AuditEventEntity> Items, int TotalCount)> GetByOffsetAsync(
        int offset, int limit, Expression<Func<AuditEventEntity, bool>>? predicate = null,
        Func<IQueryable<AuditEventEntity>, IOrderedQueryable<AuditEventEntity>>? orderBy = null,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0) throw new ArgumentException("Offset cannot be negative", nameof(offset));
        if (limit < 1) throw new ArgumentException("Limit must be greater than 0", nameof(limit));
        IQueryable<AuditEventEntity> query = DbSet.AsNoTracking();
        if (predicate is not null) query = query.Where(predicate);
        var total = await query.CountAsync(cancellationToken);
        var ordered = orderBy is not null ? orderBy(query)
            : query.OrderByDescending(static e => e.InsertedDate).ThenByDescending(static e => e.EventId);
        var items = await AuditEventPaging.ReadAsync(query, ordered, offset, limit, cancellationToken);
        return (items, total);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetByEventTypeAsync(string eventType,
        int maxResults = 1000, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.EventType == eventType)
            .OrderByDescending(static ae => ae.InsertedDate)
            .Take(maxResults)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetByUserIdAsync(Guid userId,
        int maxResults = 1000, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.UserId == userId)
            .OrderByDescending(static ae => ae.InsertedDate)
            .Take(maxResults)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetByAspNetUserIdAsync(string aspNetUserId,
        int maxResults = 1000, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.AspNetUserId == aspNetUserId)
            .OrderByDescending(static ae => ae.InsertedDate)
            .Take(maxResults)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetByEntityAsync(string entityType, string entityId,
        int maxResults = 1000, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.EntityType == entityType && ae.EntityId == entityId)
            .OrderByDescending(static ae => ae.InsertedDate)
            .Take(maxResults)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetByCorrelationIdAsync(string correlationId,
        int maxResults = 1000, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.CorrelationId == correlationId)
            .OrderByDescending(static ae => ae.InsertedDate)
            .Take(maxResults)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetByTenantIdAsync(Guid tenantId,
        int maxResults = 1000, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.TenantId == tenantId)
            .OrderByDescending(static ae => ae.InsertedDate)
            .Take(maxResults)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetByActionAsync(string action,
        int maxResults = 1000, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.Action == action)
            .OrderByDescending(static ae => ae.InsertedDate)
            .Take(maxResults)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetByMinimumDurationAsync(int minimumDuration,
        int maxResults = 1000, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.Duration.HasValue && ae.Duration.Value >= minimumDuration)
            .OrderByDescending(static ae => ae.Duration)
            .Take(maxResults)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetByEnvironmentAsync(string environment,
        int maxResults = 1000, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.Environment == environment)
            .OrderByDescending(static ae => ae.InsertedDate)
            .Take(maxResults)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetWithIntegrityAsync(IEnumerable<Guid> eventIds,
        CancellationToken cancellationToken = default)
    {
        var eventIdList = eventIds as IList<Guid> ?? eventIds.ToList();
        return await DbSet.AsNoTracking()
            .Include(static ae => ae.AuditIntegrity)
            .Where(ae => eventIdList.Contains(ae.EventId))
            .OrderByDescending(static ae => ae.InsertedDate)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<AuditEventEntity>> GetForTamperDetectionAsync(DateTimeOffset fromDate,
        int maxResults = 10000, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.InsertedDate >= fromDate)
            .OrderBy(static ae => ae.InsertedDate)
            .Take(maxResults)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> EventExistsAsync(Guid auditEventEventId, CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .AnyAsync(ae => ae.EventId == auditEventEventId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<HashSet<Guid>> GetExistingEventIdsAsync(IEnumerable<Guid> eventIds,
        CancellationToken cancellationToken = default)
    {
        var idList = eventIds.ToList();
        if (idList.Count == 0)
            return [];

        var existing = await DbSet.AsNoTracking()
            .Where(ae => idList.Contains(ae.EventId))
            .Select(static ae => ae.EventId)
            .ToListAsync(cancellationToken);

        return [.. existing];
    }

    /// <summary>
    /// Gets distinct event types from audit events.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    public async Task<List<string>> GetDistinctEventTypesAsync(CancellationToken cancellationToken = default)
    {
        return await AuditEventDistinctValues.EventTypesAsync(Context, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<string>> GetDistinctUsersAsync(CancellationToken cancellationToken = default)
    {
        return await AuditEventDistinctValues.UsersAsync(Context, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> GetUniqueUserCountAsync(
        System.Linq.Expressions.Expression<Func<AuditEventEntity, bool>>? predicate = null,
        CancellationToken cancellationToken = default)
    {
        var query = DbSet.AsNoTracking()
            .Where(static e => e.User != null && e.User != "");

        if (predicate is not null)
            query = query.Where(predicate);

        return await query.Select(static e => e.User).Distinct().CountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<KeyValuePair<string, int>>> GetEventTypeCountsAsync(
        System.Linq.Expressions.Expression<Func<AuditEventEntity, bool>>? predicate = null,
        CancellationToken cancellationToken = default)
    {
        IQueryable<AuditEventEntity> query = DbSet.AsNoTracking();

        if (predicate is not null)
            query = query.Where(predicate);

        var grouped = await query
            .GroupBy(static e => e.EventType ?? "Unknown")
            .Select(static g => new { Type = g.Key, Count = g.Count() })
            .OrderByDescending(static x => x.Count)
            .ToListAsync(cancellationToken);

        return grouped
            .Select(static x => new KeyValuePair<string, int>(x.Type, x.Count))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<List<KeyValuePair<string, int>>> GetTopUsersByActivityAsync(
        int take = 10,
        System.Linq.Expressions.Expression<Func<AuditEventEntity, bool>>? predicate = null,
        CancellationToken cancellationToken = default)
    {
        var query = DbSet.AsNoTracking()
            .Where(static e => e.User != null && e.User != "");

        if (predicate is not null)
            query = query.Where(predicate);

        var grouped = await query
            .GroupBy(static e => e.User!)
            .Select(static g => new { User = g.Key, Count = g.Count() })
            .OrderByDescending(static x => x.Count)
            .Take(take)
            .ToListAsync(cancellationToken);

        return grouped
            .Select(static x => new KeyValuePair<string, int>(x.User, x.Count))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<List<(DateTimeOffset Date, string EventType, int Count)>> GetDailyEventCountsAsync(
        DateTimeOffset startDate, DateTimeOffset endDate,
        CancellationToken cancellationToken = default)
    {
        var results = await DbSet.AsNoTracking()
            .Where(ae => ae.InsertedDate >= startDate && ae.InsertedDate <= endDate && ae.InsertedDate.HasValue)
            .GroupBy(static ae => new { ae.InsertedDate!.Value.Date, EventType = ae.EventType ?? "Unknown" })
            .Select(static g => new { g.Key.Date, g.Key.EventType, Count = g.Count() })
            .OrderBy(static x => x.Date)
            .ToListAsync(cancellationToken);

        return results
            .Select(static r => (Date: (DateTimeOffset)r.Date, r.EventType, r.Count))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<List<(string User, string EventType, int Count)>> GetUserEventCountsAsync(
        DateTimeOffset startDate, DateTimeOffset endDate, int take = 20,
        CancellationToken cancellationToken = default)
    {
        return await DbSet.AsNoTracking()
            .Where(ae => ae.InsertedDate >= startDate && ae.InsertedDate <= endDate)
            .GroupBy(static ae => new { User = ae.User ?? "Unknown", EventType = ae.EventType ?? "Unknown" })
            .Select(static g => new ValueTuple<string, string, int>(g.Key.User, g.Key.EventType, g.Count()))
            .OrderByDescending(static x => x.Item3)
            .Take(take)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AuditEventEntity> StreamByDateAsync(
        Expression<Func<AuditEventEntity, bool>> predicate,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Release the reader before the caller verifies each event on the same connection.
        const int size = 500;
        var source = DbSet.AsNoTracking().Where(predicate);
        var query = source;
        while (true)
        {
            var page = await query.OrderBy(e => e.InsertedDate).ThenBy(e => e.EventId)
                .Take(size).ToListAsync(cancellationToken);
            foreach (var item in page) yield return item;
            if (page.Count < size) yield break;
            var date = page[^1].InsertedDate;
            var id = page[^1].EventId;
            query = source.Where(e => (date == null ? e.InsertedDate != null : e.InsertedDate > date)
                || (e.InsertedDate == date && e.EventId.CompareTo(id) > 0));
        }
    }

    /// <inheritdoc />
    public async Task<List<AuditEventEntity>> GetChainedWithoutIntegrityPageAsync(
        DateTimeOffset? afterInsertedDate, Guid? afterEventId, int take,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);

        var query = DbSet.AsNoTracking()
            .Where(static e => e.InsertedDate != null
                               && (e.IntegrityStatus == Abstractions.Enums.IntegrityStatus.Completed
                                   || e.IntegrityStatus == Abstractions.Enums.IntegrityStatus.Reconciled)
                               && e.AuditIntegrity == null);
        if (afterInsertedDate is { } date && afterEventId is { } id)
        {
            query = query.Where(e => e.InsertedDate > date
                                     || (e.InsertedDate == date && e.EventId.CompareTo(id) > 0));
        }

        return await query
            .OrderBy(static e => e.InsertedDate)
            .ThenBy(static e => e.EventId)
            .Take(take)
            .ToListAsync(cancellationToken);
    }
}
