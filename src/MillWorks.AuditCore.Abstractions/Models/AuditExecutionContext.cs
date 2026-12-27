using System.Diagnostics;

namespace MillWorks.AuditCore.Abstractions.Models;

/// <summary>Operational provenance only. This is neither a grant nor part of signed audit content.</summary>
public sealed record AuditExecutionContext
{
    public Guid ExecutionId { get; }
    public Guid AttemptId { get; }
    public string OperationKey { get; }
    public string? TraceParent { get; }

    private AuditExecutionContext(Guid executionId, Guid attemptId, string operationKey, string? traceParent)
        => (ExecutionId, AttemptId, OperationKey, TraceParent) = (executionId, attemptId, operationKey, traceParent);

    /// <summary>Accept server-issued IDs and an optional canonical version-zero W3C server origin.
    /// Invalid metadata is omitted without suppressing mandatory audit publication.</summary>
    public static AuditExecutionContext? TryCreate(Guid executionId, Guid attemptId, string? operationKey,
        string? traceParent = null)
    {
        if (executionId == Guid.Empty || attemptId == Guid.Empty ||
            operationKey is not { Length: > 0 and <= 128 } ||
            !operationKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            return null;

        if (traceParent != null && (traceParent.Length != 55 ||
            !ActivityContext.TryParse(traceParent, null, out var parsed) ||
            parsed.TraceId == default || parsed.SpanId == default ||
            traceParent != $"00-{parsed.TraceId}-{parsed.SpanId}-{(int)parsed.TraceFlags:x2}"))
            return null;

        return new(executionId, attemptId, operationKey, traceParent);
    }
}

/// <summary>Optional scoped producer. Resolve from authenticated host state, never a client header,
/// request DTO or ambient drain activity. Return null outside the current trusted tenant.</summary>
public interface IAuditExecutionContextSource
{
    AuditExecutionContext? GetCurrent(Guid tenantId);
}
