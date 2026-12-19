namespace MillWorks.AuditCore.Abstractions.Models;

/// <summary>
/// Identifies one audit integrity chain. Every tenant has its own chain, and events that belong
/// to no tenant are kept in the single system chain. Sequence numbers, hash links and append
/// locks are all per chain.
/// </summary>
/// <remarks>
/// This is a reference type on purpose: an unset scope is <c>null</c> and is rejected, so a caller
/// can never reach the system chain (which holds tenantless events) by leaving a value at its default.
/// </remarks>
public sealed class AuditChainScope : IEquatable<AuditChainScope>
{
    /// <summary>
    /// The persisted <c>ChainId</c> of the system chain. A tenant chain's <c>ChainId</c> is the tenant id,
    /// so this value can never be a tenant.
    /// </summary>
    public static readonly Guid SystemChainId = Guid.Empty;

    /// <summary>The system chain: events with no tenant.</summary>
    public static AuditChainScope System { get; } = new(SystemChainId);

    private AuditChainScope(Guid chainId) => ChainId = chainId;

    /// <summary>The value persisted on each integrity record of this chain.</summary>
    public Guid ChainId { get; }

    /// <summary>True for the system chain.</summary>
    public bool IsSystem => ChainId == SystemChainId;

    /// <summary>The tenant that owns this chain, or <c>null</c> for the system chain.</summary>
    public Guid? TenantId => IsSystem ? null : ChainId;

    /// <summary>The chain of one tenant.</summary>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is <see cref="Guid.Empty"/>.</exception>
    public static AuditChainScope ForTenant(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException(
                "A tenant chain needs a tenant id. Use AuditChainScope.System for the system chain.",
                nameof(tenantId));

        return new AuditChainScope(tenantId);
    }

    /// <summary>
    /// The chain an audit event belongs to, derived from the event's tenant: a tenant id gives that
    /// tenant's chain; <c>null</c> or <see cref="Guid.Empty"/> gives the system chain.
    /// </summary>
    public static AuditChainScope ForEvent(Guid? eventTenantId) =>
        eventTenantId is { } tenantId && tenantId != Guid.Empty ? new AuditChainScope(tenantId) : System;

    /// <summary>The chain with the given persisted <c>ChainId</c>.</summary>
    public static AuditChainScope FromChainId(Guid chainId) =>
        chainId == SystemChainId ? System : new AuditChainScope(chainId);

    /// <inheritdoc />
    public bool Equals(AuditChainScope? other) => other is not null && ChainId == other.ChainId;

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as AuditChainScope);

    /// <inheritdoc />
    public override int GetHashCode() => ChainId.GetHashCode();

    /// <inheritdoc />
    public override string ToString() => IsSystem ? "system" : $"tenant:{ChainId:D}";
}
