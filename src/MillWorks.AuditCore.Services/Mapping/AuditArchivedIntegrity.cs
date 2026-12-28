using System.Text.Json.Serialization;
using MillWorks.AuditCore.EntityFramework.Entities;

namespace MillWorks.AuditCore.Services.Mapping;

/// <summary>Private evidence including signing key identifiers omitted from query responses.</summary>
internal sealed class AuditArchivedIntegrity
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }
    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("created_by_id")]
    public Guid CreatedById { get; set; }
    [JsonPropertyName("event_id")]
    public Guid EventId { get; set; }
    [JsonPropertyName("chain_id")]
    public Guid ChainId { get; set; }
    [JsonPropertyName("event_hash")]
    public string EventHash { get; set; } = string.Empty;
    [JsonPropertyName("previous_event_hash")]
    public string? PreviousEventHash { get; set; }
    [JsonPropertyName("digital_signature")]
    public string? DigitalSignature { get; set; }
    [JsonPropertyName("digital_signature_key_id")]
    public string? DigitalSignatureKeyId { get; set; }
    [JsonPropertyName("trusted_timestamp")]
    public DateTimeOffset TrustedTimestamp { get; set; }
    [JsonPropertyName("sequence_number")]
    public long SequenceNumber { get; set; }
    [JsonPropertyName("hmac_signature")]
    public string? HmacSignature { get; set; }
    [JsonPropertyName("hmac_key_id")]
    public string? HmacKeyId { get; set; }
    [JsonPropertyName("checksum")]
    public string Checksum { get; set; } = string.Empty;
    [JsonPropertyName("algorithm_version")]
    public int AlgorithmVersion { get; set; }
    [JsonPropertyName("parameters")]
    public string? Parameters { get; set; }

    public static AuditArchivedIntegrity From(AuditIntegrityEntity entity) => new()
    {
        Id = entity.Id,
        CreatedAt = entity.CreatedAt,
        CreatedById = entity.CreatedById,
        EventId = entity.EventId,
        ChainId = entity.ChainId,
        EventHash = entity.EventHash,
        PreviousEventHash = entity.PreviousEventHash,
        DigitalSignature = entity.DigitalSignature,
        DigitalSignatureKeyId = entity.DigitalSignatureKeyId,
        TrustedTimestamp = entity.TrustedTimestamp,
        SequenceNumber = entity.SequenceNumber,
        HmacSignature = entity.HmacSignature,
        HmacKeyId = entity.HmacKeyId,
        Checksum = entity.Checksum,
        AlgorithmVersion = entity.AlgorithmVersion,
        Parameters = entity.Parameters,
    };

    public AuditIntegrityEntity ToEntity() => new()
    {
        Id = Id,
        CreatedAt = CreatedAt,
        CreatedById = CreatedById,
        EventId = EventId,
        ChainId = ChainId,
        EventHash = EventHash,
        PreviousEventHash = PreviousEventHash,
        DigitalSignature = DigitalSignature,
        DigitalSignatureKeyId = DigitalSignatureKeyId,
        TrustedTimestamp = TrustedTimestamp,
        SequenceNumber = SequenceNumber,
        HmacSignature = HmacSignature,
        HmacKeyId = HmacKeyId,
        Checksum = Checksum,
        AlgorithmVersion = AlgorithmVersion,
        Parameters = Parameters,
    };
}
