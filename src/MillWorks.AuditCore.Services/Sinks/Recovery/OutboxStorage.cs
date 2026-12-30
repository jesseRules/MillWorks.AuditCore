using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.Services.Sinks.Processing;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

/// <summary>Separate custody is an explicit host choice. A missing source must never select the destination.</summary>
internal sealed class OutboxStorage
{
    private readonly ProducerTargetInterceptor? _producer;

    internal OutboxStorage(AuditInspectionTarget source, string? producerPrincipal)
    {
        if (producerPrincipal is not null)
            _producer = new ProducerTargetInterceptor(source with { Principal = producerPrincipal });
    }

    internal ProducerTargetInterceptor Producer => _producer ?? throw new AuditPublicationAuthorizationException();

    // Producer access requires its own explicit principal. No worker or migration registration.
    internal static void BindDelivery(IServiceCollection services, string sourceConnection,
        AuditInspectionTarget source, AuditInspectionTarget destination, AuditDeliveryRoute route,
        IEnumerable<Guid> tenants, string? producerPrincipal = null,
        Func<IServiceProvider, IAuditDeliveryAuthorization>? authority = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceConnection);
        ArgumentNullException.ThrowIfNull(route);
        var allowed = tenants.ToFrozenSet();
        if (allowed.Count == 0 || allowed.Contains(Guid.Empty) ||
            (string.Equals(source.Server, destination.Server, StringComparison.OrdinalIgnoreCase) &&
             string.Equals(source.Catalog, destination.Catalog, StringComparison.OrdinalIgnoreCase)))
            throw new AuditPublicationAuthorizationException();

        var destinations = services.Where(d => d.ServiceType == typeof(AuditDbContext)).ToArray();
        if (services.Any(d => d.ServiceType == typeof(OutboxStorage) || d.ServiceType == typeof(AuditSourceDbContext)) ||
            destinations.Length != 1 || destinations[0].ImplementationType != typeof(AuditDbContext) ||
            destinations[0].Lifetime != ServiceLifetime.Scoped ||
            services.Count(d => d.ServiceType == typeof(IAuditDeliveryAuthorization)) != (authority is null ? 1 : 0))
            throw new InvalidOperationException("Split delivery needs one destination and one explicit delivery authority.");

        var localGuard = new DeliveryTargetInterceptor(source);
        var remoteGuard = new DeliveryTargetInterceptor(destination);
        var options = new DbContextOptionsBuilder<AuditSourceDbContext>(AuditSourceDbContext.SqlServerOptions(sourceConnection))
            .AddInterceptors(localGuard).Options;
        var placement = new OutboxStorage(source, producerPrincipal);
        if (authority is not null) services.AddScoped(authority);
        services.AddSingleton(placement);
        services.AddScoped(_ => new AuditSourceDbContext(options));
        services.ConfigureDbContext<AuditDbContext>(builder => builder.AddInterceptors(remoteGuard));
        services.RemoveAll<IAuditBatchProcessor>();
        services.AddScoped<AuditBatchProcessor>();
        services.AddScoped<IAuditBatchProcessor>(sp => new SplitDeliveryProcessor(
            new DeliveryEvidenceRepository(sp.GetRequiredService<AuditSourceDbContext>()),
            sp.GetRequiredService<AuditBatchProcessor>(), allowed, route, sp.GetRequiredService<IAuditDeliveryAuthorization>()));
    }

    internal static bool Separate(IServiceProvider provider)
    {
        var registrations = provider.GetRequiredService<IServiceProviderIsService>();
        var split = registrations.IsService(typeof(OutboxStorage));
        if (split != registrations.IsService(typeof(AuditSourceDbContext)))
            throw new InvalidOperationException("Separate audit custody requires an explicit source registration and placement.");
        return split;
    }

    internal static AuditCustodyDbContext Resolve(IServiceProvider provider) =>
        Separate(provider) ? provider.GetRequiredService<AuditSourceDbContext>() : provider.GetRequiredService<AuditDbContext>();

    internal static SplitDeliveryProcessor? SelectSplitProcessor(IServiceProvider provider)
    {
        if (!Separate(provider)) return null;
        return provider.GetRequiredService<IAuditBatchProcessor>() as SplitDeliveryProcessor ??
            throw new InvalidOperationException("Separate audit custody requires authorized split delivery.");
    }
}
