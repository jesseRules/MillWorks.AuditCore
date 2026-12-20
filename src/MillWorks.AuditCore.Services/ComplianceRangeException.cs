namespace MillWorks.AuditCore.Services.Core;

/// <summary>The requested compliance window is inverted or exceeds the configured limit.</summary>
public sealed class ComplianceRangeException(int maximumDays) : ArgumentException(
    $"The start must not follow the end and the effective range must not exceed {maximumDays} days.");
