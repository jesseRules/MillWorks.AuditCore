using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace MillWorks.AuditCore.Abstractions.Diagnostics;

/// <summary>Opt-in EventPipe boundaries for successful audit preparation stages, correlated to the current request.</summary>
[EventSource(Name = "MillWorks-AuditCore-Preparation")]
internal sealed class AuditPreparationEventSource : EventSource
{
    internal static readonly AuditPreparationEventSource Log = new();

    [NonEvent]
    internal void Mark(string phase)
    {
        if (IsEnabled() && Activity.Current is { } activity)
            Boundary(activity.TraceId.ToHexString(), phase);
    }

    [Event(1, Level = EventLevel.Informational)]
    public void Boundary(string traceId, string phase) => WriteEvent(1, traceId, phase);
}
