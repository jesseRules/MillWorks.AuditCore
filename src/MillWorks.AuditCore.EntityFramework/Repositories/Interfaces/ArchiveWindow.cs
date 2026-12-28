namespace MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;

/// <summary>System retention statistics. Dependency counts may overlap.</summary>
public sealed record ArchiveWindow(long Events, DateTimeOffset? Oldest, DateTimeOffset? Newest,
    long MissingLinks, long WorkReferences, long SecurityReferences, int Chains, int BlockedChains);
