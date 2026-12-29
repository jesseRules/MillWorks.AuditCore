using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MillWorks.AuditCore.Abstractions.Exceptions;

namespace MillWorks.AuditCore.Services.Sinks.Recovery;

/// <summary>Bind only opted-in business contexts. Guard identity lookups while staging
/// and every EF save batch, including the implicit transaction after staging returns.</summary>
internal sealed class ProducerTargetInterceptor(AuditInspectionTarget target) : DbCommandInterceptor
{
    private readonly DeliveryTargetInterceptor _guard = new(target);
    private readonly ConditionalWeakTable<DbContext, Staging> _active = new();

    internal IDisposable BeginStaging(DbContext db)
    {
        var interceptors = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors;
        if (!db.Database.IsSqlServer() || interceptors?.Contains(this) != true)
            throw new AuditOutboxAtomicityException("Split staging requires the configured business SQL target guard.");
        var scope = new Staging(db, _active);
        _active.Add(db, scope);
        return scope;
    }

    internal void GuardRaw(DbCommand command) => _guard.Guard(command);

    public override DbCommand CommandInitialized(CommandEndEventData eventData, DbCommand result) =>
        eventData.CommandSource == CommandSource.SaveChanges ||
        (eventData.Context is { } db && _active.TryGetValue(db, out _))
            ? _guard.Guard(result) : result;

    private sealed class Staging(DbContext db, ConditionalWeakTable<DbContext, Staging> active) : IDisposable
    {
        public void Dispose() => active.Remove(db);
    }
}
