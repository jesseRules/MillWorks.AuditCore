using System.Diagnostics;
using System.Text.Json;
using MillWorks.AuditCore.Abstractions.Diagnostics;
using MillWorks.AuditCore.Abstractions.Models;

namespace MillWorks.AuditCore.Services.Sinks;

internal static class ExecutionOrigin
{
    internal static AuditEnvelope Bind(AuditEnvelope envelope, IAuditExecutionContextSource? source)
    {
        var origin = envelope.GovernanceIdentity?.TenantId is Guid tenant && tenant != Guid.Empty
            ? source?.GetCurrent(tenant) : null;
        return origin == envelope.Execution ? envelope : envelope with { Execution = origin };
    }

    internal static string Serialize(AuditEnvelope envelope, JsonSerializerOptions options)
    {
        if (envelope.Execution is null) return JsonSerializer.Serialize(envelope, options);
        var payload = JsonSerializer.SerializeToNode(envelope, options)!.AsObject();
        payload["execution"] = JsonSerializer.SerializeToNode(envelope.Execution, options);
        return payload.ToJsonString(options);
    }

    internal static AuditEnvelope Restore(AuditEnvelope envelope, JsonElement payload)
    {
        if (envelope.GovernanceIdentity == null || !payload.TryGetProperty("execution", out var raw) ||
            raw.ValueKind != JsonValueKind.Object ||
            !raw.TryGetProperty("executionId", out var id) || id.ValueKind != JsonValueKind.String ||
            !id.TryGetGuid(out var executionId) ||
            !raw.TryGetProperty("attemptId", out var attempt) || attempt.ValueKind != JsonValueKind.String ||
            !attempt.TryGetGuid(out var attemptId) ||
            !raw.TryGetProperty("operationKey", out var key) || key.ValueKind != JsonValueKind.String)
            return envelope;
        if (raw.TryGetProperty("traceParent", out var parent) &&
            parent.ValueKind is not (JsonValueKind.Null or JsonValueKind.String)) return envelope;
        var origin = AuditExecutionContext.TryCreate(executionId, attemptId, key.GetString(),
            parent.ValueKind == JsonValueKind.String ? parent.GetString() : null);
        return envelope with { Execution = origin };
    }

    internal static Activity? StartDrain(IEnumerable<AuditEnvelope> envelopes)
    {
        if (!AuditActivitySource.Source.HasListeners()) return null;
        var links = new List<ActivityLink>();
        foreach (var parent in envelopes.Select(e => e.Execution?.TraceParent).OfType<string>().Distinct())
            if (ActivityContext.TryParse(parent, null, out var context)) links.Add(new ActivityLink(context));
        return links.Count == 0 ? null : AuditActivitySource.Source.StartActivity(
            AuditActivitySource.Operations.OutboxDrain, ActivityKind.Consumer, default(ActivityContext), links: links);
    }
}
