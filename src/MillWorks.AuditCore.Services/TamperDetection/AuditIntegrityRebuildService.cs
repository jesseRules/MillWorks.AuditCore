using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Canonicalization;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;
using MillWorks.AuditCore.Services.Database.Options;
using MillWorks.AuditCore.Services.TamperDetection.Interfaces;

namespace MillWorks.AuditCore.Services.TamperDetection;

/// <inheritdoc />
public sealed class AuditIntegrityRebuildService(
    IServiceScopeFactory scopeFactory,
    IOptions<SecurityOptions> securityOptions,
    ILogger<AuditIntegrityRebuildService> logger) : IAuditIntegrityRebuildService
{
    private const int MaxBatchSize = 5000;

    /// <inheritdoc />
    public async Task<IntegrityChainRebuildResult> RebuildLegacyChainsAsync(int batchSize = 500,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, MaxBatchSize);
        if (!securityOptions.Value.EnableTamperDetection)
            throw new InvalidOperationException("Integrity chains cannot be rebuilt while tamper detection is disabled.");

        var result = new IntegrityChainRebuildResult();

        // Each batch runs in its own scope so the DbContext never tracks more than one batch.
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var scope = scopeFactory.CreateAsyncScope();
            var integrity = scope.ServiceProvider.GetRequiredService<IAuditIntegrityRepository>();
            int removed = await integrity.DeleteBelowAlgorithmVersionAsync(
                AuditCanonicalizer.ChainBoundVersion, batchSize, cancellationToken);
            if (removed == 0)
                break;

            result.LegacyRecordsRemoved += removed;
        }

        // The events whose records were removed still say an integrity record was written. They are
        // re-chained oldest first. Appends made by live traffic meanwhile interleave safely: every batch
        // is an ordinary append under the chain locks.
        var chains = new HashSet<Guid>();
        DateTimeOffset? afterInsertedDate = null;
        Guid? afterEventId = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var scope = scopeFactory.CreateAsyncScope();
            var events = scope.ServiceProvider.GetRequiredService<IAuditEventRepository>();
            var page = await events.GetChainedWithoutIntegrityPageAsync(
                afterInsertedDate, afterEventId, batchSize, cancellationToken);
            if (page.Count == 0)
                break;

            var batch = page.Select(static auditEvent => new AuditIntegrityDto
            {
                EventId = auditEvent.EventId,
                InsertedDate = auditEvent.InsertedDate,
                LastUpdatedDate = auditEvent.LastUpdatedDate,
                JsonData = auditEvent.JsonData,
                EventType = auditEvent.EventType,
                User = auditEvent.User,
                UserId = auditEvent.UserId,
                TenantId = auditEvent.TenantId
            }).ToList();

            var tamperDetection = scope.ServiceProvider.GetRequiredService<ITamperDetectionService>();
            await tamperDetection.CreateIntegrityRecordBatchAsync(batch, cancellationToken);

            foreach (var item in batch)
                chains.Add(AuditChainScope.ForEvent(item.TenantId).ChainId);

            result.EventsRechained += batch.Count;
            afterInsertedDate = page[^1].InsertedDate;
            afterEventId = page[^1].EventId;

            if (result.EventsRechained % (batchSize * 100L) < batchSize)
            {
                logger.LogInformation(
                    "Integrity chain rebuild in progress: {EventsRechained} events re-chained",
                    result.EventsRechained);
            }
        }

        result.ChainsWritten = chains.Count;
        if (result.LegacyRecordsRemoved > 0 || result.EventsRechained > 0)
        {
            logger.LogWarning(
                "Integrity chains rebuilt: {LegacyRecordsRemoved} old records removed, {EventsRechained} events " +
                "re-chained into {ChainsWritten} chain(s). The previous chain is no longer verifiable",
                result.LegacyRecordsRemoved, result.EventsRechained, result.ChainsWritten);
        }

        return result;
    }
}
