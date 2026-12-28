using System.Text.Json.Serialization;

namespace MillWorks.AuditCore.Abstractions.Dto;

/// <summary>Aggregate system preview. No event content, identities or storage credentials.</summary>
public sealed record AuditArchivePreview(
    [property: JsonPropertyName("cutoff")] DateTimeOffset Cutoff,
    [property: JsonPropertyName("event_count")] long EventCount,
    [property: JsonPropertyName("oldest")] DateTimeOffset? Oldest,
    [property: JsonPropertyName("newest")] DateTimeOffset? Newest,
    [property: JsonPropertyName("missing_links")] long MissingLinks,
    [property: JsonPropertyName("work_references")] long WorkReferences,
    [property: JsonPropertyName("security_references")] long SecurityReferences,
    [property: JsonPropertyName("chains")] int Chains,
    [property: JsonPropertyName("blocked_chains")] int BlockedChains)
{
    /// <summary>Structural eligibility only. The archive transaction still verifies live evidence.</summary>
    [JsonPropertyName("can_attempt")]
    public bool CanAttempt => EventCount > 0 && MissingLinks == 0 && WorkReferences == 0 &&
        SecurityReferences == 0 && BlockedChains == 0 && Chains > 0;
}
