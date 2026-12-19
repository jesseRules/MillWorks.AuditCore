using System.Text.Json.Serialization;

namespace MillWorks.AuditCore.Abstractions.Dto;

/// <summary>
/// Outcome of rebuilding the integrity chains from the stored audit events.
/// </summary>
public sealed class IntegrityChainRebuildResult
{
    /// <summary>
    /// Integrity records written under an older algorithm version that were removed.
    /// </summary>
    [JsonPropertyName("legacy_records_removed")]
    public long LegacyRecordsRemoved { get; set; }

    /// <summary>
    /// Events that received a new integrity record in the chain their tenant owns.
    /// </summary>
    [JsonPropertyName("events_rechained")]
    public long EventsRechained { get; set; }

    /// <summary>
    /// Number of distinct chains the new records were written to.
    /// </summary>
    [JsonPropertyName("chains_written")]
    public int ChainsWritten { get; set; }
}
