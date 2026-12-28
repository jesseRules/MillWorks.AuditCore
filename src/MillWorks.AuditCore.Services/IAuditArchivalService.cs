using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.EntityFramework.Dto;

namespace MillWorks.AuditCore.Services.Interfaces;

/// <summary>
/// Interface for audit archival service
/// </summary>
public interface IAuditArchivalService
{
    /// <summary>Inspect the global scheduled cutoff without creating or verifying an archive.</summary>
    Task<AuditArchivePreview> PreviewAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default);

    /// <summary>Archives only one explicitly authorized tenant, recording its immutable ownership.</summary>
    Task<AuditArchivalResult> ArchiveTenantEventsAsync(Guid tenantId, Guid actorId,
        DateTimeOffset archiveBefore, CancellationToken cancellationToken = default);

    /// <summary>Restores a tenant-owned archive into the same tenant; rejects unscoped archives.</summary>
    Task<AuditRestoreResult> RestoreTenantEventsAsync(Guid tenantId, string archiveId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Archives audit events older than the specified date.
    /// </summary>
    /// <param name="archiveBefore"></param>
    /// <param name="archiveId"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<AuditArchivalResult> ArchiveAuditEventsAsync(
        DateTimeOffset archiveBefore,
        string? archiveId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores archived audit events by their archive ID.
    /// </summary>
    /// <param name="archiveId"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<AuditRestoreResult>
        RestoreArchivedEventsAsync(string archiveId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a list of all archived audit events with their metadata.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<List<ArchiveMetadata>> GetArchivesAsync(CancellationToken cancellationToken = default);

    /// <summary>Gets archive metadata belonging to the specified tenant.</summary>
    Task<List<ArchiveMetadata>> GetTenantArchivesAsync(Guid tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Checks an owned archive without changing its status; returns null when it is unavailable to the tenant.</summary>
    Task<bool?> ValidateTenantArchiveAsync(Guid tenantId, string archiveId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates the integrity of an archived audit event by its archive ID.
    /// </summary>
    /// <param name="archiveId"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<bool> ValidateArchiveIntegrityAsync(string archiveId, CancellationToken cancellationToken = default);
}
