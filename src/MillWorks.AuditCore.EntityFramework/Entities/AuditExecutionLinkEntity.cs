using System.ComponentModel.DataAnnotations;
using MillWorks.AuditCore.Abstractions.Interfaces;

namespace MillWorks.AuditCore.EntityFramework.Entities;

/// <summary>Operational association. Never substitute for a receipt, resource grant or chain proof.</summary>
public sealed class AuditExecutionLinkEntity : IAppendOnlyEntity
{
    [MaxLength(16)] public required string Channel { get; init; }
    public Guid LogicalId { get; init; }
    public Guid TenantId { get; init; }
    public Guid EnvelopeId { get; init; }
    public Guid? EventId { get; init; }
    public Guid ExecutionId { get; init; }
    public Guid AttemptId { get; init; }
    [MaxLength(128)] public required string OperationKey { get; init; }
    [MaxLength(32)] public string? TraceId { get; init; }
    [MaxLength(16)] public string? ServerSpanId { get; init; }
    public byte? TraceFlags { get; init; }
    public DateTimeOffset AcceptedAt { get; init; }
}
