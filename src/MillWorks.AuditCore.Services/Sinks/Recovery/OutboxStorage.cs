using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.Services.Sinks.Processing;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

/// <summary>Separate custody is an explicit host choice. A missing source must never select the destination.</summary>
internal sealed class OutboxStorage
{
    private static bool Separate(IServiceProvider provider)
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
