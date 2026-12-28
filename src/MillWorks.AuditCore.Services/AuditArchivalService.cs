using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Linq.Expressions;
using MillWorks.AuditCore.Services.Administration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Diagnostics;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.EntityFramework.Dto;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;
using MillWorks.AuditCore.Services.Database.Options;
using MillWorks.AuditCore.Services.Interfaces;
using MillWorks.AuditCore.Services.Mapping;
using MillWorks.AuditCore.Services.TamperDetection.Interfaces;

namespace MillWorks.AuditCore.Services.Core;

/// <summary>
/// A service for archiving and restoring audit events using the complete repository system.
/// Archival streams events from the database into a gzip-compressed JSON document that is
/// uploaded directly to blob storage, so peak memory is bounded by the block-upload buffer
/// rather than the total archive size.
/// </summary>
public sealed class AuditArchivalService(
    IAuditEventRepository auditEventRepository,
    IAuditIntegrityRepository auditIntegrityRepository,
    IArchiveRecordRepository archiveRecordRepository,
    ILogger<AuditArchivalService> logger,
    IConfiguration configuration,
    ITamperDetectionService? tamperDetectionService = null,
    [Microsoft.Extensions.DependencyInjection.FromKeyedServices(typeof(ArchivalOptions))]
    BlobServiceClient? blobServiceClient = null,
    IOptions<SecurityOptions>? securityOptions = null,
    IOptions<ArchivalOptions>? archivalOptions = null)
    : IAuditArchivalService
{
    // EnableTamperDetection drives integrity verification routing. Nullness of tamperDetectionService
    // is a defensive fallback — if the service isn't available, verification is skipped even when
    // the option is true.
    private readonly SecurityOptions _securityOptions = securityOptions?.Value ?? new SecurityOptions();

    /// <summary>
    /// Pipe back-pressure threshold. Once this many unconsumed bytes are buffered in the
    /// producer → consumer pipe, the producer pauses until the uploader drains the buffer.
    /// Bounds peak memory of the streaming pipeline independent of archive size.
    /// </summary>
    private const int _pipePauseBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Timeout for awaiting the upload task in the failure cleanup path. If the upload
    /// hasn't completed or failed within this window, proceed with blob cleanup anyway.
    /// </summary>
    private static readonly TimeSpan _uploadCleanupTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often the JSON writer's internal buffer is flushed to the gzip stream during
    /// event streaming. Keeps the writer's own buffer bounded independent of event count.
    /// </summary>
    private const int _jsonFlushEveryNEvents = 500;

    /// <summary>
    /// Blob download buffer for the restore pipeline. 4 MiB matches the upload block size
    /// and is the unit of I/O for streaming decompression.
    /// </summary>
    private const int _downloadBufferBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Initial JSON parse buffer on the restore path. Grows on demand if a single event
    /// serializes larger than this; 64 KiB comfortably covers typical audit events.
    /// </summary>
    private const int _restoreParseBufferBytes = 64 * 1024;

    /// <summary>
    /// Hard cap on the JSON parse buffer. Any single element larger than this aborts the
    /// restore — 32 MiB is already well beyond any realistic single audit event.
    /// </summary>
    private const int _restoreParseBufferMaxBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Number of events / integrity records inserted per DB round-trip during restore.
    /// Clears the EF change tracker between batches so tracked-entity memory is bounded.
    /// </summary>
    private const int _restoreBatchSize = 500;

    private static readonly JsonSerializerOptions _streamJsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly byte[] _eventsHashSeparator = "|"u8.ToArray();

    /// <summary>
    /// Container name for storing audit archives
    /// </summary>
    private readonly string _containerName = archivalOptions?.Value.ContainerName ?? configuration["Audit:Archive:ContainerName"] ?? "audit-archives";

    /// <inheritdoc />
    public async Task<AuditArchivePreview> PreviewAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        var window = await auditEventRepository.ReadArchiveWindowAsync(cutoff, cancellationToken);
        return new(cutoff, window.Events, window.Oldest, window.Newest, window.MissingLinks,
            window.WorkReferences, window.SecurityReferences, window.Chains, window.BlockedChains);
    }

    /// <summary>
    /// Archives audit events older than the specified date by streaming them into a gzip
    /// payload uploaded to blob storage. Integrity verification (if configured) happens
    /// inline as each event is streamed.
    /// </summary>
    public Task<AuditArchivalResult> ArchiveAuditEventsAsync(
        DateTimeOffset archiveBefore, string? archiveId = null, CancellationToken cancellationToken = default) =>
        archivalOptions?.Value.EnableBackgroundPreview == true
            ? Task.FromResult(new AuditArchivalResult { Message = "System archival is in preview mode." })
            : ArchiveCoreAsync(archiveBefore, archiveId, null, null, cancellationToken);

    /// <inheritdoc />
    public Task<AuditArchivalResult> ArchiveTenantEventsAsync(Guid tenantId, Guid actorId,
        DateTimeOffset archiveBefore, CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty || actorId == Guid.Empty) throw new ArgumentException("Tenant and actor are required.");
        return ArchiveCoreAsync(archiveBefore, null, tenantId, actorId, cancellationToken);
    }

    private async Task<AuditArchivalResult> ArchiveCoreAsync(DateTimeOffset archiveBefore, string? archiveId,
        Guid? tenantId, Guid? actorId, CancellationToken cancellationToken)
    {
        Expression<Func<AuditEventEntity, bool>> selection = tenantId.HasValue
            ? e => e.InsertedDate < archiveBefore && e.TenantId == tenantId
            : e => e.InsertedDate < archiveBefore;
        using var activity = AuditActivitySource.Source.StartActivity(
            AuditActivitySource.Operations.AuditArchive,
            ActivityKind.Internal);

        if (archiveId != null)
        {
            var existing = await archiveRecordRepository.GetByArchiveIdAsync(archiveId, cancellationToken);

            if (existing is not null && existing.Status != MillWorksArchiveStatus.Completed)
                return new AuditArchivalResult { ArchiveId = archiveId, Success = false,
                    Message = "Archive ID already reserved. Reconcile the existing attempt before retrying." };
            if (existing?.Status == MillWorksArchiveStatus.Completed)
            {
                if (existing.ArchiveVersion == "2.0")
                {
                    using var metadata = JsonDocument.Parse(existing.Metadata ?? "{}");
                    var root = metadata.RootElement;
                    if (!root.TryGetProperty("TenantId", out var owner) || owner.ValueKind != JsonValueKind.Null ||
                        !root.TryGetProperty("cutoff", out var cutoff) || cutoff.GetDateTimeOffset() != archiveBefore)
                        return new AuditArchivalResult { ArchiveId = archiveId,
                            Message = "Archive ID belongs to another scope or cutoff." };
                }
                activity?.SetTag(AuditActivitySource.Tags.ArchiveId, archiveId);
                activity?.SetTag(AuditActivitySource.Tags.Outcome, "already_exists");
                return new AuditArchivalResult
                {
                    ArchiveId = archiveId,
                    Success = true,
                    EventCount = existing.EventCount,
                    ArchiveSize = existing.SizeBytes,
                    Message = "Archive already exists"
                };
            }
        }

        var result = new AuditArchivalResult
        {
            ArchiveId = archiveId ?? Guid.NewGuid().ToString(),
            StartTime = DateTimeOffset.UtcNow
        };

        activity?.SetTag(AuditActivitySource.Tags.ArchiveId, result.ArchiveId);

        if (blobServiceClient is null)
        {
            logger.LogError("Blob storage client is not configured — cannot archive events");
            result.Message =
                "Blob storage client is not configured. Archive storage requires UseArchival() with ArchivalProvider.AzureBlob and a connection string.";
            return result;
        }

        AuditArchiveRecordEntity? archiveRecord = null;
        BlobClient? blobClient = null;
        Task<Azure.Response<BlobContentInfo>>? uploadTask = null;
        var ownsRecord = false;
        var blobWriteStarted = false;

        try
        {
            archiveRecord = new AuditArchiveRecordEntity
            {
                ArchiveId = result.ArchiveId,
                BlobName = $"audit-archive-{result.ArchiveId}.gz",
                ContainerName = _containerName,
                Status = MillWorksArchiveStatus.InProgress,
                CreatedByUserId = actorId?.ToString(),
                Metadata = tenantId.HasValue ? JsonSerializer.Serialize(new { TenantId = tenantId.Value }) : null
            };

            await archiveRecordRepository.AddAsync(archiveRecord, cancellationToken);
            await archiveRecordRepository.SaveChangesAsync(cancellationToken);

            ownsRecord = true;
            var eventCount = await auditEventRepository.CountAsync(
                selection, cancellationToken);

            if (eventCount == 0)
            {
                result.Success = true;
                result.Message = "No events to archive";
                await archiveRecordRepository.UpdateStatusAsync(result.ArchiveId,
                    MillWorksArchiveStatus.Completed, "No events found to archive", cancellationToken);
                return result;
            }

            result.EventCount = eventCount;

            if (!_securityOptions.EnableTamperDetection || tamperDetectionService is null)
            {
                logger.LogWarning(
                    "Tamper detection is not configured — archiving {Count} events without integrity verification",
                    eventCount);
            }
            else
            {
                logger.LogInformation(
                    "Streaming {Count} events for archive {ArchiveId} with integrity verification",
                    eventCount, result.ArchiveId);
            }

            var containerClient = blobServiceClient.GetBlobContainerClient(_containerName);
            await containerClient.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            blobClient = containerClient.GetBlobClient(archiveRecord.BlobName);

            using var fileHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var eventsHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            var eventIds = new List<Guid>(eventCount);
            var versions = new List<byte[]>(eventCount);
            var linkIds = new List<Guid>();
            var boundaries = new Dictionary<Guid, (long Sequence, string Hash)>();
            DateTimeOffset? minDate = null;
            DateTimeOffset? maxDate = null;

            // Pipe connects the producing compressor to the blob uploader. Back-pressure
            // keeps the in-flight buffer small regardless of total archive size.
            var pipe = new Pipe(new PipeOptions(
                pauseWriterThreshold: _pipePauseBytes,
                resumeWriterThreshold: _pipePauseBytes / 2));

            blobWriteStarted = true;
            long uploadSize = 0;

            // Start upload consumer first so the producer has somewhere to drain into.
            await using var readerStream = pipe.Reader.AsStream();
            uploadTask = blobClient.UploadAsync(readerStream, overwrite: false, cancellationToken);

            try
            {
                await using (var writerStream = pipe.Writer.AsStream())
                {
                    var countingStream = new CountingHashingStream(writerStream, fileHasher);
                    await using (var gzip = new GZipStream(countingStream, CompressionLevel.Optimal, leaveOpen: true))
                    await using (var jsonWriter = new Utf8JsonWriter(gzip, new JsonWriterOptions { Indented = false }))
                    {
                        jsonWriter.WriteStartObject();

                        jsonWriter.WritePropertyName("events");
                        jsonWriter.WriteStartArray();

                        var eventsWritten = 0;
                        var isFirstForHash = true;

                        await foreach (var entity in auditEventRepository.StreamByDateAsync(
                                               selection, cancellationToken)
                                           .ConfigureAwait(false))
                        {
                            if (entity.EventId == Guid.Empty)
                            {
                                throw new InvalidOperationException(
                                    "Cannot archive - event with empty EventId found");
                            }

                            if (_securityOptions.EnableTamperDetection && tamperDetectionService is not null)
                            {
                                var isValid = await tamperDetectionService
                                    .VerifyIntegrityAsync(entity.EventId, cancellationToken)
                                    .ConfigureAwait(false);

                                if (!isValid)
                                {
                                    throw new InvalidOperationException(
                                        $"Cannot archive - event {entity.EventId} integrity check failed");
                                }
                            }

                            eventIds.Add(entity.EventId);
                            versions.Add(entity.RowVersion);
                            if (entity.InsertedDate is { } inserted)
                            {
                                if (minDate is null || inserted < minDate) minDate = inserted;
                                if (maxDate is null || inserted > maxDate) maxDate = inserted;
                            }

                            // InsertedDate is DateTimeOffset? — format with InvariantCulture +
                            // the round-trip "O" specifier so archive hashes are stable across
                            // server locales and never drift between create and verify.
                            var insertedRepr = entity.InsertedDate?.ToString("O", CultureInfo.InvariantCulture) ?? "";
                            var repr = string.Create(CultureInfo.InvariantCulture,
                                $"{entity.EventId}:{entity.EventType}:{insertedRepr}");
                            if (!isFirstForHash) eventsHasher.AppendData(_eventsHashSeparator);
                            eventsHasher.AppendData(Encoding.UTF8.GetBytes(repr));
                            isFirstForHash = false;

                            var dto = AuditArchivedEvent.From(entity);
                            JsonSerializer.Serialize(jsonWriter, dto, _streamJsonOptions);

                            eventsWritten++;
                            if (eventsWritten % _jsonFlushEveryNEvents == 0)
                            {
                                await jsonWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
                            }
                        }

                        jsonWriter.WriteEndArray();

                        jsonWriter.WritePropertyName("integrity_records");
                        jsonWriter.WriteStartArray();

                        var integrityWritten = 0;
                        await foreach (var integrity in auditIntegrityRepository
                                           .StreamByEventIdsAsync(eventIds, cancellationToken)
                                           .ConfigureAwait(false))
                        {
                            linkIds.Add(integrity.Id);
                            if (!boundaries.TryGetValue(integrity.ChainId, out var last) ||
                                integrity.SequenceNumber > last.Sequence)
                                boundaries[integrity.ChainId] = (integrity.SequenceNumber, integrity.EventHash);
                            var integrityDto = AuditArchivedIntegrity.From(integrity);
                            JsonSerializer.Serialize(jsonWriter, integrityDto, _streamJsonOptions);

                            integrityWritten++;
                            if (integrityWritten % _jsonFlushEveryNEvents == 0)
                            {
                                await jsonWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
                            }
                        }

                        jsonWriter.WriteEndArray();

                        var eventsArchiveHash = Convert.ToBase64String(eventsHasher.GetHashAndReset());
                        var createdAt = DateTimeOffset.UtcNow;
                        var effectiveMin = minDate ?? DateTimeOffset.MinValue;
                        var effectiveMax = maxDate ?? DateTimeOffset.MaxValue;

                        jsonWriter.WriteString("archive_id", result.ArchiveId);
                        jsonWriter.WriteString("created_at", createdAt);
                        jsonWriter.WriteString("date_range_start", effectiveMin);
                        jsonWriter.WriteString("date_range_end", effectiveMax);
                        jsonWriter.WriteNumber("event_count", eventIds.Count);

                        jsonWriter.WritePropertyName("metadata");
                        jsonWriter.WriteStartObject();
                        jsonWriter.WriteString("archive_id", result.ArchiveId);
                        jsonWriter.WriteString("archive_version", "1.0");
                        jsonWriter.WriteString("compression_type", "gzip");
                        jsonWriter.WriteString("archive_hash", eventsArchiveHash);
                        jsonWriter.WriteString("created_at", createdAt);
                        jsonWriter.WriteNumber("event_count", eventIds.Count);
                        jsonWriter.WriteString("date_range_start", effectiveMin);
                        jsonWriter.WriteString("date_range_end", effectiveMax);
                        jsonWriter.WriteNumber("size_bytes", 0);
                        jsonWriter.WriteString("status", "InProgress");
                        jsonWriter.WriteEndObject();

                        jsonWriter.WriteEndObject();
                        await jsonWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }

                    // gzip + jsonWriter disposed; the gzip footer has flushed through countingStream
                    // into the pipe writer.
                    uploadSize = countingStream.BytesWritten;
                }
                // writerStream disposed → pipe writer completed → reader sees EOF.
            }
            catch
            {
                // Fault the reader so the upload task unblocks promptly instead of
                // hanging on a drained pipe waiting for more bytes.
                await pipe.Reader.CompleteAsync().ConfigureAwait(false);
                throw;
            }

            var uploaded = (await uploadTask.ConfigureAwait(false)).Value;
            if (uploaded.ETag == default)
                throw new InvalidOperationException("Storage did not identify the uploaded archive.");

            var fileHashBase64 = Convert.ToBase64String(fileHasher.GetHashAndReset());

            if (eventIds.Count != eventCount)
                throw new InvalidOperationException("Archive selection changed during upload.");
            archiveRecord.EventCount = eventIds.Count;
            archiveRecord.DateRangeStart = minDate ?? DateTimeOffset.MinValue;
            archiveRecord.DateRangeEnd = maxDate ?? DateTimeOffset.MaxValue;
            archiveRecord.SizeBytes = uploadSize;
            archiveRecord.Hash = fileHashBase64;
            // Read the exact stored bytes before entering the destructive transaction.
            // Versioned accounts support immutable version selection. Azurite uses If-Match.
            var stored = string.IsNullOrEmpty(uploaded.VersionId) ? blobClient : blobClient.WithVersion(uploaded.VersionId);
            await using (var stream = await stored.OpenReadAsync(ReadOptions(uploaded.ETag), cancellationToken))
            {
                var actual = Convert.ToBase64String(await SHA256.HashDataAsync(stream, cancellationToken));
                if (!string.Equals(actual, fileHashBase64, StringComparison.Ordinal))
                    throw new InvalidOperationException("Stored archive digest differs from the uploaded evidence.");
            }
            archiveRecord.ArchiveVersion = "2.0";
            archiveRecord.LastVerifiedAt = DateTimeOffset.UtcNow;
            archiveRecord.Metadata = JsonSerializer.Serialize(new
            {
                TenantId = tenantId,
                blob_etag = uploaded.ETag.ToString(),
                blob_version = uploaded.VersionId,
                verified_at = archiveRecord.LastVerifiedAt,
                cutoff = archiveBefore
            });
            archiveRecord.Status = MillWorksArchiveStatus.Completed;

            await auditEventRepository.ExecuteInTransactionAsync(async () =>
            {
                await archiveRecordRepository.UpdateAsync(archiveRecord, cancellationToken);

                // ExecuteDelete runs immediately. Delete only the links actually uploaded.
                foreach (var ids in linkIds.Chunk(500))
                {
                    if (await auditIntegrityRepository.ExecuteDeleteWhereAsync(
                            i => ids.Contains(i.Id), cancellationToken) != ids.Length)
                        throw new InvalidOperationException("Archive links changed during upload.");
                }

                // A date cutoff must leave a suffix, including a head for the next append.
                foreach (var (chain, last) in boundaries)
                {
                    var first = await auditIntegrityRepository.GetFirstBySequenceAsync(chain, cancellationToken);
                    if (first is null || first.SequenceNumber != checked(last.Sequence + 1) ||
                        first.PreviousEventHash != last.Hash)
                        throw new InvalidOperationException("Archive must leave a linked successor in each chain.");
                }

                for (var offset = 0; offset < eventIds.Count; offset += 500)
                {
                    var size = Math.Min(500, eventIds.Count - offset);
                    var ids = eventIds.GetRange(offset, size);
                    var tokens = versions.GetRange(offset, size);
                    if (await auditEventRepository.ExecuteDeleteWhereAsync(
                            e => ids.Contains(e.EventId) && tokens.Contains(e.RowVersion) &&
                                 e.InsertedDate < archiveBefore && (!tenantId.HasValue || e.TenantId == tenantId),
                            cancellationToken) != size)
                        throw new InvalidOperationException("Archive events changed during upload.");
                }

                await archiveRecordRepository.SaveChangesAsync(cancellationToken);
            }, cancellationToken);

            result.Success = true;
            result.EndTime = DateTimeOffset.UtcNow;
            result.Message = $"Successfully archived {eventIds.Count} events";
            result.ArchiveSize = uploadSize;

            activity?.SetTag(AuditActivitySource.Tags.ProcessedCount, eventIds.Count);
            activity?.SetTag(AuditActivitySource.Tags.Outcome, "success");

            logger.LogInformation("Archive completed: {ArchiveId} with {Count} events",
                result.ArchiveId, result.EventCount);

            // STIG AU-9(2): emit an audit event for the completed archive. Wrapped in its
            // own try/catch so a failure here doesn't mark the already-committed archive as
            // failed.
            try
            {
                var archiveAuditEvent = new AuditEventEntity
                {
                    EventType = "Audit.Archived",
                    Action = "Added",
                    InsertedDate = DateTimeOffset.UtcNow,
                    User = actorId?.ToString() ?? "system",
                    UserId = actorId,
                    TenantId = tenantId,
                    EntityType = "AuditArchiveRecord",
                    EntityId = result.ArchiveId,
                    AdditionalData = JsonSerializer.Serialize(new
                    {
                        result.ArchiveId,
                        result.EventCount,
                        result.ArchiveSize,
                        archiveRecord.DateRangeStart,
                        archiveRecord.DateRangeEnd,
                        archiveRecord.ContainerName,
                        archiveRecord.BlobName
                    })
                };

                await auditEventRepository.AddAsync(archiveAuditEvent, cancellationToken);
                await auditEventRepository.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Failed to emit audit event for archive {ArchiveId} — archive itself completed successfully",
                    result.ArchiveId);
            }

            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Archive operation failed");

            // A lost commit acknowledgement must never cause deletion of the durable archive.
            if (archiveRecord?.Status == MillWorksArchiveStatus.Completed)
            {
                await auditEventRepository.ClearChangeTrackerAsync(CancellationToken.None);
                var persisted = await archiveRecordRepository.GetByArchiveIdAsync(result.ArchiveId, CancellationToken.None);
                if (persisted?.Status == MillWorksArchiveStatus.Completed)
                {
                    result.Success = true;
                    result.Message = "Archive completion confirmed after transaction error.";
                    result.ArchiveSize = persisted.SizeBytes;
                    result.EndTime = DateTimeOffset.UtcNow;
                    return result;
                }
            }

            // Wait for the upload result before conditional cleanup. A lost storage acknowledgement
            // leaves an unconfirmed object for reconciliation, never an unconditional delete.
            if (blobWriteStarted && blobClient is not null)
            {
                if (uploadTask is not null)
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(_uploadCleanupTimeout);
                        await uploadTask.WaitAsync(cts.Token);
                    }
                    catch
                    {
                        // Without a confirmed ETag, leave storage untouched.
                    }
                }

                try
                {
                    // Never clean up an earlier run's blob or a concurrent replacement.
                    if (uploadTask is { IsCompletedSuccessfully: true } &&
                        (await uploadTask).Value is { } written && written.ETag != default)
                        await blobClient.DeleteIfExistsAsync(conditions: new BlobRequestConditions { IfMatch = written.ETag },
                            cancellationToken: CancellationToken.None);
                }
                catch (Exception cleanupEx)
                {
                    logger.LogWarning(cleanupEx,
                        "Failed to clean up partial blob for failed archive {ArchiveId}",
                        result.ArchiveId);
                }
            }

            if (!ownsRecord && archiveRecord != null)
            {
                // A concurrent insert can win the unique archive ID. Never mark that winner failed.
                await auditEventRepository.ClearChangeTrackerAsync(CancellationToken.None);
            }
            if (ownsRecord && archiveRecord != null)
            {
                await archiveRecordRepository.UpdateStatusAsync(result.ArchiveId,
                    MillWorksArchiveStatus.Failed, ex.Message, CancellationToken.None);
            }

            activity?.SetTag(AuditActivitySource.Tags.Outcome, "failure");
            result.Success = false;
            result.Message = $"Archive failed: {ex.Message}";
            return result;
        }
    }

    private static BlobOpenReadOptions ReadOptions(Azure.ETag? etag) => new(allowModifications: false)
    {
        BufferSize = _downloadBufferBytes,
        Conditions = etag.HasValue ? new BlobRequestConditions { IfMatch = etag.Value } : null
    };

    private static (BlobClient, BlobOpenReadOptions) StoredCopy(BlobClient client, AuditArchiveRecordEntity record)
    {
        if (record.ArchiveVersion != "2.0") return (client, ReadOptions(null));
        using var json = JsonDocument.Parse(record.Metadata ?? throw new InvalidDataException("Missing archive receipt."));
        var tag = json.RootElement.GetProperty("blob_etag").GetString();
        if (string.IsNullOrWhiteSpace(tag)) throw new InvalidDataException("Missing archive ETag.");
        var version = json.RootElement.GetProperty("blob_version").GetString();
        return (string.IsNullOrEmpty(version) ? client : client.WithVersion(version), ReadOptions(new Azure.ETag(tag)));
    }

    /// <summary>
    /// Restores archived audit events by their archive ID. Streams the compressed blob
    /// through gzip decompression and a <see cref="Utf8JsonReader"/> state machine so
    /// peak memory is bounded by the parse buffer plus a single restore batch, regardless
    /// of archive size. Hash verification is performed incrementally on the compressed
    /// bytes as they are read; a mismatch rolls back the restore transaction.
    /// </summary>
    public Task<AuditRestoreResult> RestoreArchivedEventsAsync(string archiveId,
        CancellationToken cancellationToken = default) => RestoreCoreAsync(archiveId, null, cancellationToken);

    /// <inheritdoc />
    public Task<AuditRestoreResult> RestoreTenantEventsAsync(Guid tenantId, string archiveId,
        CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty) throw new ArgumentException("Tenant is required.", nameof(tenantId));
        return RestoreCoreAsync(archiveId, tenantId, cancellationToken);
    }

    private async Task<AuditRestoreResult> RestoreCoreAsync(string archiveId, Guid? tenantId,
        CancellationToken cancellationToken)
    {
        using var activity = AuditActivitySource.Source.StartActivity(
            AuditActivitySource.Operations.AuditRestore,
            ActivityKind.Internal);

        activity?.SetTag(AuditActivitySource.Tags.ArchiveId, archiveId);

        var result = new AuditRestoreResult { ArchiveId = archiveId };

        var archiveRecord = tenantId is { } owner
            ? await archiveRecordRepository.GetTenantArchiveAsync(owner, archiveId, cancellationToken)
            : await archiveRecordRepository.GetByArchiveIdAsync(archiveId, cancellationToken);

        if (tenantId.HasValue && archiveRecord is null)
            throw new UnauthorizedAccessException("Archive is unavailable in the authorized tenant.");

        if (archiveRecord == null)
        {
            result.Message = "Archive not found";
            return result;
        }

        if (archiveRecord.Status != MillWorksArchiveStatus.Completed)
        {
            result.Message = $"Archive is not in completed state. Current status: {archiveRecord.Status}";
            return result;
        }

        if (blobServiceClient is null)
        {
            result.Message =
                "Blob storage client is not configured. Restore requires UseArchival() with ArchivalProvider.AzureBlob.";
            return result;
        }

        var containerClient = blobServiceClient.GetBlobContainerClient(archiveRecord.ContainerName);
        var (blobClient, readOptions) = StoredCopy(containerClient.GetBlobClient(archiveRecord.BlobName), archiveRecord);

        if (!await blobClient.ExistsAsync(cancellationToken))
        {
            result.Message = "Archive blob not found";
            await archiveRecordRepository.UpdateStatusAsync(archiveId, MillWorksArchiveStatus.Corrupted,
                "Blob file missing", cancellationToken);
            return result;
        }

        try
        {
            var restoredEvents = 0;

            await auditEventRepository.ExecuteInTransactionAsync(async () =>
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                await using var blobStream = await blobClient.OpenReadAsync(
                    readOptions,
                    cancellationToken).ConfigureAwait(false);

                await using var hashingStream = new HashingReadStream(blobStream, hasher, leaveOpen: true);
                await using var gzip = new GZipStream(hashingStream, CompressionMode.Decompress, leaveOpen: true);

                restoredEvents = await StreamRestoreAsync(gzip, cancellationToken, tenantId).ConfigureAwait(false);

                // Drain any bytes GZipStream didn't consume (normally zero for a well-formed
                // archive), so the hash covers the entire blob payload.
                var drainBuffer = new byte[8 * 1024];
                while (await hashingStream.ReadAsync(drainBuffer.AsMemory(), cancellationToken)
                           .ConfigureAwait(false) > 0)
                {
                }

                var computedHash = Convert.ToBase64String(hasher.GetHashAndReset());
                if (!string.Equals(computedHash, archiveRecord.Hash, StringComparison.Ordinal))
                {
                    throw new ArchiveIntegrityException(computedHash, archiveRecord.Hash);
                }
            }, cancellationToken);

            result.Success = true;
            result.RestoredEventCount = restoredEvents;
            result.Message = $"Successfully restored {restoredEvents} events";

            activity?.SetTag(AuditActivitySource.Tags.ProcessedCount, restoredEvents);
            activity?.SetTag(AuditActivitySource.Tags.Outcome, "success");

            logger.LogInformation("Restore completed: {ArchiveId} with {Count} events",
                archiveId, restoredEvents);

            return result;
        }
        catch (ArchiveIntegrityException ex)
        {
            logger.LogError(
                "Archive {ArchiveId} integrity check failed. Expected: {Expected}, Actual: {Actual}",
                archiveId, ex.ExpectedHash, ex.ComputedHash);

            activity?.SetTag(AuditActivitySource.Tags.Outcome, "integrity_failed");
            activity?.AddEvent(new ActivityEvent(AuditActivitySource.Events.IntegrityFailed));

            try
            {
                await archiveRecordRepository.UpdateStatusAsync(archiveId,
                    MillWorksArchiveStatus.Corrupted, "Hash verification failed", CancellationToken.None);
            }
            catch (Exception statusEx)
            {
                logger.LogWarning(statusEx,
                    "Failed to mark archive {ArchiveId} as corrupted after integrity failure",
                    archiveId);
            }

            result.Message = "Archive integrity check failed";
            return result;
        }
        catch (Exception ex)
        {
            activity?.SetTag(AuditActivitySource.Tags.Outcome, "failure");
            // A failed insert (including a replay) must not be retried by the next SaveChanges.
            await auditEventRepository.ClearChangeTrackerAsync(CancellationToken.None);
            logger.LogError(ex, "Restore operation failed for archive {ArchiveId}", archiveId);
            result.Message = $"Restore failed: {ex.Message}";
            return result;
        }
    }

    /// <summary>
    /// Streams the decompressed archive JSON through a <see cref="Utf8JsonReader"/> state
    /// machine, materializing one event / integrity record at a time and persisting them
    /// in batches via the repository. The EF change tracker is cleared between batches so
    /// tracked-entity memory stays bounded by <see cref="_restoreBatchSize"/>.
    /// </summary>
    private async Task<int> StreamRestoreAsync(Stream jsonStream, CancellationToken cancellationToken, Guid? tenantId = null)
    {
        var pool = ArrayPool<byte>.Shared;
        var buffer = pool.Rent(_restoreParseBufferBytes);
        var eventBatch = new List<AuditEventEntity>(_restoreBatchSize);
        var integrityBatch = new List<AuditIntegrityEntity>(_restoreBatchSize);
        var pendingEvents = new Queue<AuditArchivedEvent>();
        var pendingIntegrity = new Queue<AuditArchivedIntegrity>();

        try
        {
            var state = new JsonReaderState();
            var bytesInBuffer = 0;
            var endOfStream = false;
            var ctx = new ParseContext();
            var totalEvents = 0;

            while (true)
            {
                if (!endOfStream && bytesInBuffer < buffer.Length)
                {
                    var read = await jsonStream.ReadAsync(
                        buffer.AsMemory(bytesInBuffer, buffer.Length - bytesInBuffer),
                        cancellationToken).ConfigureAwait(false);

                    if (read == 0) endOfStream = true;
                    else bytesInBuffer += read;
                }

                ParseChunk(
                    buffer.AsSpan(0, bytesInBuffer),
                    isFinalBlock: endOfStream,
                    ref state,
                    ref ctx,
                    pendingEvents,
                    pendingIntegrity,
                    out var consumed);

                // Drain pending elements into batched DB inserts. Doing it out here keeps
                // the synchronous ParseChunk free of I/O and gives us the await point
                // for cancellation.
                while (pendingEvents.Count > 0)
                {
                    var dto = pendingEvents.Dequeue();
                    if (tenantId.HasValue && dto.TenantId != tenantId)
                        throw new AuditAdministrationConflictException("Archive content does not match the authorized tenant.");
                    var entity = dto.ToEntity();
                    entity.AuditIntegrity = null;
                    eventBatch.Add(entity);
                    totalEvents++;

                    if (eventBatch.Count >= _restoreBatchSize)
                    {
                        await FlushEventBatchAsync(eventBatch, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (pendingIntegrity.Count > 0 && eventBatch.Count > 0)
                    await FlushEventBatchAsync(eventBatch, cancellationToken).ConfigureAwait(false);
                while (pendingIntegrity.Count > 0)
                {
                    var dto = pendingIntegrity.Dequeue();
                    if (tenantId.HasValue && !await auditEventRepository.ExistsAsync(
                            e => e.EventId == dto.EventId && e.TenantId == tenantId, cancellationToken))
                        throw new AuditAdministrationConflictException("Archive integrity evidence has no event in the authorized tenant.");
                    var entity = dto.ToEntity();
                    entity.AuditEvent = null;
                    integrityBatch.Add(entity);

                    if (integrityBatch.Count >= _restoreBatchSize)
                    {
                        await FlushIntegrityBatchAsync(integrityBatch, cancellationToken).ConfigureAwait(false);
                    }
                }

                // Compact the buffer: drop consumed bytes, keep the remainder at the head.
                if (consumed > 0)
                {
                    var remaining = bytesInBuffer - consumed;
                    if (remaining > 0)
                    {
                        Buffer.BlockCopy(buffer, consumed, buffer, 0, remaining);
                    }

                    bytesInBuffer = remaining;
                }
                else if (!endOfStream && bytesInBuffer == buffer.Length)
                {
                    // No progress possible on this buffer; the current element is larger
                    // than our parse window. Grow up to the cap.
                    if (buffer.Length >= _restoreParseBufferMaxBytes)
                    {
                        throw new JsonException(
                            $"A single archived element exceeds the {_restoreParseBufferMaxBytes:N0}-byte restore parse buffer cap.");
                    }

                    var newSize = Math.Min(buffer.Length * 2, _restoreParseBufferMaxBytes);
                    var bigger = pool.Rent(newSize);
                    Buffer.BlockCopy(buffer, 0, bigger, 0, bytesInBuffer);
                    pool.Return(buffer);
                    buffer = bigger;
                }

                if (endOfStream && bytesInBuffer == 0)
                {
                    break;
                }

                if (endOfStream && consumed == 0 && bytesInBuffer > 0)
                {
                    throw new JsonException("Incomplete JSON at end of archive stream.");
                }
            }

            if (eventBatch.Count > 0)
            {
                await FlushEventBatchAsync(eventBatch, cancellationToken).ConfigureAwait(false);
            }

            if (integrityBatch.Count > 0)
            {
                await FlushIntegrityBatchAsync(integrityBatch, cancellationToken).ConfigureAwait(false);
            }

            if (!ctx.RootEntered)
            {
                throw new JsonException(
                    "Archive payload is not a JSON object — expected an object at top level.");
            }

            return totalEvents;
        }
        finally
        {
            pool.Return(buffer);
        }
    }

    private async Task FlushEventBatchAsync(List<AuditEventEntity> batch, CancellationToken cancellationToken)
    {
        await auditEventRepository.AddRangeAsync(batch, cancellationToken).ConfigureAwait(false);
        await auditEventRepository.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await auditEventRepository.ClearChangeTrackerAsync(cancellationToken).ConfigureAwait(false);
        batch.Clear();
    }

    private async Task FlushIntegrityBatchAsync(List<AuditIntegrityEntity> batch, CancellationToken cancellationToken)
    {
        await auditIntegrityRepository.AddRangeAsync(batch, cancellationToken).ConfigureAwait(false);
        await auditIntegrityRepository.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await auditIntegrityRepository.ClearChangeTrackerAsync(cancellationToken).ConfigureAwait(false);
        batch.Clear();
    }

    private enum ArrayMode
    {
        None,
        Events,
        Integrity
    }

    /// <summary>
    /// Rolling state carried between <see cref="ParseChunk"/> invocations. Tracks depth
    /// within the outer archive object, the most recent property name, and whether we are
    /// inside the <c>events</c> or <c>integrity_records</c> array.
    /// </summary>
    private struct ParseContext
    {
        public int Depth;
        public string? PendingProperty;
        public ArrayMode Array;

        /// <summary>
        /// True once the parser has observed a <c>StartObject</c> at the root (depth 0→1).
        /// Used to reject top-level JSON that isn't an object (null, array, scalar) — those
        /// are corrupt archives and must fail restore rather than silently restoring zero
        /// events.
        /// </summary>
        public bool RootEntered;
    }

    /// <summary>
    /// Parses as much of the archive JSON as fits in <paramref name="span"/>. Events and
    /// integrity records are enqueued into the pending queues; top-level scalars and
    /// nested metadata objects are skipped. On a partial-element buffer (e.g. a single
    /// event whose bytes span this chunk and the next), the reader state is rewound so
    /// the outer loop can refill and retry.
    /// </summary>
    private static void ParseChunk(
        ReadOnlySpan<byte> span,
        bool isFinalBlock,
        ref JsonReaderState state,
        ref ParseContext ctx,
        Queue<AuditArchivedEvent> pendingEvents,
        Queue<AuditArchivedIntegrity> pendingIntegrity,
        out int consumed)
    {
        var reader = new Utf8JsonReader(span, isFinalBlock, state);

        while (true)
        {
            var stateBeforeRead = reader.CurrentState;
            var consumedBeforeRead = reader.BytesConsumed;

            if (!reader.Read())
            {
                // Insufficient data in buffer for the next token. Outer loop will refill.
                state = reader.CurrentState;
                consumed = (int)reader.BytesConsumed;
                return;
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    ctx.PendingProperty = reader.GetString();
                    break;

                case JsonTokenType.StartObject:
                {
                    // Depth semantics: ctx.Depth counts open structures at the current
                    // token. Root object → 1, events array → 2, element object → 3.
                    var objectStart = (int)reader.TokenStartIndex;
                    var enteredDepth = ctx.Depth + 1;

                    if (enteredDepth == 3 && ctx.Array == ArrayMode.Events)
                    {
                        if (!reader.TrySkip())
                        {
                            state = stateBeforeRead;
                            consumed = (int)consumedBeforeRead;
                            return;
                        }

                        var objectBytes = span.Slice(objectStart, (int)reader.BytesConsumed - objectStart);
                        var dto = JsonSerializer.Deserialize<AuditArchivedEvent>(objectBytes);
                        if (dto is not null)
                        {
                            pendingEvents.Enqueue(dto);
                        }
                        // TrySkip consumed Start + matching End — depth net-zero.
                    }
                    else if (enteredDepth == 3 && ctx.Array == ArrayMode.Integrity)
                    {
                        if (!reader.TrySkip())
                        {
                            state = stateBeforeRead;
                            consumed = (int)consumedBeforeRead;
                            return;
                        }

                        var objectBytes = span.Slice(objectStart, (int)reader.BytesConsumed - objectStart);
                        var dto = JsonSerializer.Deserialize<AuditArchivedIntegrity>(objectBytes);
                        if (dto is not null)
                        {
                            pendingIntegrity.Enqueue(dto);
                        }
                    }
                    else if (enteredDepth == 2 && ctx.Array == ArrayMode.None)
                    {
                        // Nested object at root (e.g. `metadata`) — skip contents entirely.
                        if (!reader.TrySkip())
                        {
                            state = stateBeforeRead;
                            consumed = (int)consumedBeforeRead;
                            return;
                        }
                    }
                    else
                    {
                        if (enteredDepth == 1) ctx.RootEntered = true;
                        ctx.Depth = enteredDepth;
                    }

                    break;
                }

                case JsonTokenType.EndObject:
                    ctx.Depth--;
                    break;

                case JsonTokenType.StartArray:
                {
                    var enteredDepth = ctx.Depth + 1;

                    // Top-level arrays ("events" / "integrity_records") live at depth 2
                    // (inside the root object). Anything else — including an unknown array
                    // at depth 2 — is skipped wholesale.
                    if (enteredDepth == 2)
                    {
                        ctx.Array = ctx.PendingProperty switch
                        {
                            "events" => ArrayMode.Events,
                            "integrity_records" => ArrayMode.Integrity,
                            _ => ArrayMode.None
                        };
                        ctx.PendingProperty = null;

                        if (ctx.Array == ArrayMode.None)
                        {
                            if (!reader.TrySkip())
                            {
                                state = stateBeforeRead;
                                consumed = (int)consumedBeforeRead;
                                return;
                            }
                        }
                        else
                        {
                            ctx.Depth = enteredDepth;
                        }
                    }
                    else
                    {
                        ctx.Depth = enteredDepth;
                    }

                    break;
                }

                case JsonTokenType.EndArray:
                    ctx.Depth--;
                    if (ctx.Depth == 1)
                    {
                        ctx.Array = ArrayMode.None;
                    }

                    break;

                // All other tokens (scalars, nulls) at depth >= 1 are top-level archive
                // metadata fields (archive_id, created_at, …) that restore doesn't act on.
                default:
                    break;
            }
        }
    }

    /// <summary>
    /// Internal sentinel so the restore transaction rolls back when hash verification fails
    /// after the streamed inserts have been issued. Caught and translated to a normal
    /// failure result by <see cref="RestoreArchivedEventsAsync"/>.
    /// </summary>
    private sealed class ArchiveIntegrityException(string computedHash, string expectedHash)
        : Exception("Archive integrity check failed")
    {
        public string ComputedHash { get; } = computedHash;
        public string ExpectedHash { get; } = expectedHash;
    }

    /// <summary>
    /// Gets a list of all archived audit events with their metadata.
    /// </summary>
    public async Task<List<ArchiveMetadata>> GetArchivesAsync(CancellationToken cancellationToken = default)
    {
        var archiveRecords = await archiveRecordRepository.GetAllOrderedAsync(cancellationToken);
        return archiveRecords.Select(static x => x.ToMetadata()).ToList();
    }

    /// <inheritdoc />
    public async Task<List<ArchiveMetadata>> GetTenantArchivesAsync(Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        var archiveRecords = await archiveRecordRepository.GetTenantArchivesAsync(tenantId, cancellationToken);
        return archiveRecords.Select(static record => record.ToMetadata()).ToList();
    }

    /// <inheritdoc />
    public async Task<bool?> ValidateTenantArchiveAsync(Guid tenantId, string archiveId,
        CancellationToken cancellationToken = default)
    {
        var archive = await archiveRecordRepository.GetTenantArchiveAsync(tenantId, archiveId, cancellationToken);
        return archive is null ? null : await ValidateArchiveRecordAsync(archive, recordResult: false, cancellationToken);
    }

    /// <summary>Validates an archive and records the outcome for maintenance callers.</summary>
    public async Task<bool> ValidateArchiveIntegrityAsync(string archiveId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var archive = await archiveRecordRepository.GetByArchiveIdAsync(archiveId, cancellationToken);
            if (archive is not null)
                return await ValidateArchiveRecordAsync(archive, recordResult: true, cancellationToken);

            logger.LogWarning("Archive record {ArchiveId} not found", archiveId);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to validate archive {ArchiveId}", archiveId);
            return false;
        }
    }

    private async Task<bool> ValidateArchiveRecordAsync(AuditArchiveRecordEntity archive, bool recordResult,
        CancellationToken cancellationToken)
    {
        var archiveId = archive.ArchiveId;
        try
        {
            if (archive.Status != MillWorksArchiveStatus.Completed)
            {
                logger.LogWarning("Archive {ArchiveId} is not in completed state: {Status}", archiveId, archive.Status);
                return false;
            }

            if (blobServiceClient is null)
            {
                logger.LogError("Blob storage client is not configured — cannot validate archive {ArchiveId}", archiveId);
                return false;
            }

            var container = blobServiceClient.GetBlobContainerClient(archive.ContainerName);
            var (blob, readOptions) = StoredCopy(container.GetBlobClient(archive.BlobName), archive);
            if (!await blob.ExistsAsync(cancellationToken))
            {
                logger.LogError("Archive blob missing for {ArchiveId}", archiveId);
                if (recordResult)
                    await archiveRecordRepository.UpdateStatusAsync(archiveId, MillWorksArchiveStatus.Corrupted,
                        "Blob file missing", cancellationToken);
                return false;
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var blobStream = await blob.OpenReadAsync(
                readOptions,
                cancellationToken).ConfigureAwait(false);
            await using var hashingStream = new HashingReadStream(blobStream, hasher, leaveOpen: true);
            var buffer = new byte[_downloadBufferBytes];
            while (await hashingStream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) > 0)
            {
            }

            var computedHash = Convert.ToBase64String(hasher.GetHashAndReset());
            var isValid = string.Equals(computedHash, archive.Hash, StringComparison.Ordinal);
            if (isValid)
            {
                if (recordResult)
                    await archiveRecordRepository.UpdateVerificationTimestampAsync(
                        archiveId, DateTimeOffset.UtcNow, cancellationToken);
                logger.LogDebug("Archive {ArchiveId} integrity verification passed", archiveId);
            }
            else
            {
                logger.LogError("Archive {ArchiveId} integrity verification failed", archiveId);
                if (recordResult)
                    await archiveRecordRepository.UpdateStatusAsync(archiveId, MillWorksArchiveStatus.Corrupted,
                        "Hash verification failed", cancellationToken);
            }

            return isValid;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to validate archive {ArchiveId}", archiveId);
            return false;
        }
    }
}
