using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.Json.Serialization;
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

    // Private, write-only queue contract. The normal serializer and validator must
    // keep ignoring caller-supplied execution metadata. Restore validates it separately.
    private static readonly JsonSerializerOptions OutboxJson = CreateOutboxJson();

    private static JsonSerializerOptions CreateOutboxJson()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(static type =>
        {
            if (type.Type != typeof(AuditEnvelope)) return;
            type.Properties.Single(p => p.Name == "occurredAt").CustomConverter = new QueueTimestamp();
            var ignored = type.Properties.SingleOrDefault(p => p.Name == "execution");
            if (ignored != null) type.Properties.Remove(ignored);
            var execution = type.CreateJsonPropertyInfo(typeof(AuditExecutionContext), "execution");
            execution.Get = static instance => ((AuditEnvelope)instance).Execution;
            execution.ShouldSerialize = static (_, value) => value != null;
            type.Properties.Add(execution);
        });
        return new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, TypeInfoResolver = resolver };
    }

    // Version 2 with an origin re-emitted the timestamp as JSON text, including
    // escaping the positive offset sign. Keep the framework's exact time precision.
    private sealed class QueueTimestamp : JsonConverter<DateTimeOffset>
    {
        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            JsonSerializer.SerializeToElement(value).WriteTo(writer);

        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.GetDateTimeOffset();
    }

    internal static string Serialize(AuditEnvelope envelope) => JsonSerializer.Serialize(envelope,
        envelope.Execution is null ? Recovery.QueuedEnvelopeValidator.Json : OutboxJson);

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
