using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.Services.Sinks.Processing;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

/// <summary>Explicit composition for a provisioned, reconciled SQL pair. Does not start a worker,
/// provision either database or configure authentication. Register the destination first.</summary>
public static class AuditDeliveryExtensions
{
    /// <summary>The host must authenticate both endpoints and supply a trusted, stable grant snapshot
    /// or null on every check. Candidate tenants alone never grant dispatch. Use a distinct principal
    /// for business staging. Omit producerPrincipal for a delivery-only process.</summary>
    public static IServiceCollection AddSplitAuditDelivery(this IServiceCollection services, string sourceConnection,
        AuditDeliveryEndpoint source, AuditDeliveryEndpoint destination, IEnumerable<Guid> candidates,
        Func<IServiceProvider, AuditDeliveryGrant?> currentGrant, string? producerPrincipal = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(currentGrant);
        if (producerPrincipal is not null &&
            string.Equals(producerPrincipal, source.Principal, StringComparison.OrdinalIgnoreCase))
            throw new AuditPublicationAuthorizationException();
        var route = new AuditDeliveryRoute(source.DeploymentId, destination.DeploymentId);
        OutboxStorage.BindDelivery(services, sourceConnection, source.Target, destination.Target, route,
            candidates, producerPrincipal, sp => new GrantDeliveryAuthorization(source, destination,
                () => currentGrant(sp), sp.GetRequiredService<TimeProvider>()));
        return services;
    }

    /// <summary>Attach the same placement guard to each mapped business context before it is used.</summary>
    public static DbContextOptionsBuilder UseSplitAuditProducer(this DbContextOptionsBuilder options,
        IServiceProvider services) =>
        options.AddInterceptors(services.GetRequiredService<OutboxStorage>().Producer);
}
