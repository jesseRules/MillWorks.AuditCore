using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.Abstractions.Canonicalization;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;
using MillWorks.AuditCore.Services.Interfaces;
using MillWorks.AuditCore.Services.TamperDetection.Interfaces;
using MillWorks.Cryptography;
using MillWorks.Cryptography.Hashing;
using MillWorks.Cryptography.KeyManagement;
using MillWorks.Cryptography.Signing;

namespace MillWorks.AuditCore.Services.TamperDetection;

/// <summary>
/// Tamper detection service for audit events. There is one hash chain per tenant plus one system
/// chain for events with no tenant (see <see cref="AuditChainScope"/>); an event's chain is derived
/// from its tenant id. Cross-process serialization of each chain's append happens via a per-chain
/// SQL Server <c>sp_getapplock</c> bound to the write transaction
/// (see <see cref="IAuditIntegrityRepository.AcquireAppendLockAsync"/>).
/// </summary>
/// <remarks>
/// The cryptographic primitives are delegated to <c>MillWorks.Cryptography</c>: SHA-256 event hash
/// and checksum via <see cref="IHasher"/>; the chain-binding HMAC via an HMAC <see cref="ISigner"/>;
/// the optional RSA-PSS digital signature via an RSA-PSS <see cref="ISigner"/>. Both signers resolve
/// their key material from an <see cref="ISigningKeyProvider"/> backend wired by the host composition —
/// the integrity keys never come from configuration and never cross-route through an encryption-key
/// provider. The hash-chain orchestration (append-lock, sequence allocation, previous-hash linkage,
/// atomic persistence, retry/DLQ) stays here unchanged; only the primitive implementations moved out.
/// The length-prefixed field projection that binds each event to its chain position is audit-domain
/// logic and likewise stays here.
/// </remarks>
public sealed class TamperDetectionService : ITamperDetectionService, IAuditEventIntegrityReadService
{
    /// <summary>
    /// The key scope for integrity signing keys. Chains are per tenant, but every chain is signed with
    /// the same global integrity keys; a record is tied to its chain by the chain id in the signed input.
    /// </summary>
    private static readonly KeyScope IntegrityKeyScope = KeyScope.Global;

    /// <summary>Domain-separation label that starts the signed input of chain-bound records.</summary>
    private const string ChainBoundInputLabel = "audit-integrity-chain-v4";

    /// <summary>Reason reported when an integrity record is not in the chain its event belongs to.</summary>
    public const string ChainMismatchReason = "Integrity record is not in the chain its event belongs to";

    /// <summary>Alert type reported by <see cref="DetectTamperingAsync"/> for <see cref="ChainMismatchReason"/>.</summary>
    public const string ChainMismatchAlertType = "Chain Mismatch";

    /// <summary>
    /// Audit event repository
    /// </summary>
    private readonly IAuditEventRepository _auditEventRepository;

    /// <summary>
    /// Audit integrity repository
    /// </summary>
    private readonly IAuditIntegrityRepository _auditIntegrityRepository;

    /// <summary>
    /// Security event service
    /// </summary>
    private readonly IAuditSecurityEventService _securityEventService;

    /// <summary>
    /// Logger
    /// </summary>
    private readonly ILogger<TamperDetectionService> _logger;

    /// <summary>
    /// Raw SHA-256 hashing for the event hash and checksum.
    /// </summary>
    private readonly IHasher _hasher;

    /// <summary>
    /// HMAC-SHA-256 signer/verifier for the chain-binding integrity MAC. Resolves its symmetric key via
    /// <see cref="ISigningKeyProvider"/>; the resolved key id is persisted per row so verification
    /// reselects the exact key (rotation-safe).
    /// </summary>
    private readonly HmacSha256Signer _hmacSigner;

    /// <summary>
    /// RSA-PSS signer/verifier for the optional digital signature, or <c>null</c> when digital signatures
    /// are disabled. When non-null it resolves an RSA private key via its own <see cref="ISigningKeyProvider"/>
    /// — a key space disjoint from the HMAC key. Its presence is the single source of truth for whether
    /// digital signatures are enabled.
    /// </summary>
    private readonly RsaPssSigner? _signatureSigner;

    /// <summary>
    /// Time provider for testable timestamps
    /// </summary>
    private readonly TimeProvider _timeProvider;

    /// <summary>True when digital signatures are enabled (an RSA-PSS signer was supplied).</summary>
    private bool DigitalSignaturesEnabled => _signatureSigner is not null;

    /// <summary>
    /// Process-local serializer used only when the active EF provider does not support
    /// <c>sp_getapplock</c> (e.g. SQLite in tests). On SQL Server the cross-process
    /// applock is the sole serializer — holding this semaphore there would make the
    /// applock look correct in single-process tests even when the applock itself was
    /// removed or broken, turning the regression test into a false positive. It stays one
    /// semaphore for all chains: these providers have a single writer anyway, so a per-chain
    /// semaphore would only trade waiting for busy-database errors. Static
    /// because TamperDetectionService is Scoped — an instance lock would be private to
    /// each request and provide zero mutual exclusion across concurrent saves.
    /// </summary>
    private static readonly SemaphoreSlim _localAppendLock = new(1, 1);

    /// <summary>
    /// Tamper detection service for audit events. Serializes hash-chain appends cross-process
    /// via a SQL Server <c>sp_getapplock</c> bound to the write transaction. The cryptographic
    /// primitives are delegated: SHA-256 via <paramref name="hasher"/>, the chain-binding HMAC via
    /// <paramref name="hmacSigner"/>, and the optional RSA-PSS digital signature via
    /// <paramref name="signatureSigner"/> (pass <c>null</c> to disable digital signatures). Both signers
    /// own their key material through <see cref="ISigningKeyProvider"/>; no key material is read from
    /// configuration here.
    /// </summary>
    public TamperDetectionService(
        IAuditEventRepository auditEventRepository,
        IAuditIntegrityRepository auditIntegrityRepository,
        IAuditSecurityEventService securityEventService,
        ILogger<TamperDetectionService> logger,
        IHasher hasher,
        HmacSha256Signer hmacSigner,
        RsaPssSigner? signatureSigner = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(auditEventRepository);
        ArgumentNullException.ThrowIfNull(auditIntegrityRepository);
        ArgumentNullException.ThrowIfNull(securityEventService);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(hasher);
        ArgumentNullException.ThrowIfNull(hmacSigner);

        _auditEventRepository = auditEventRepository;
        _auditIntegrityRepository = auditIntegrityRepository;
        _securityEventService = securityEventService;
        _logger = logger;
        _hasher = hasher;
        _hmacSigner = hmacSigner;
        _signatureSigner = signatureSigner;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Creates an integrity record for a given audit event in the chain derived from the event's
    /// tenant. The read-modify-write of that chain is serialized cross-process by a per-chain
    /// <c>sp_getapplock</c> bound to the write transaction
    /// (see <see cref="IAuditIntegrityRepository.AcquireAppendLockAsync"/>).
    /// </summary>
    public async Task<AuditIntegrityDto> CreateIntegrityRecordAsync(
        AuditIntegrityDto auditEvent,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Pre-compute event hash and checksum OUTSIDE the append lock — these depend only
        // on event data, not on chain state. HMAC and digital signature are computed INSIDE
        // the lock because they now include chain metadata (previousHash, sequenceNumber,
        // trustedTimestamp) that isn't known until after we read the chain head.
        ArgumentNullException.ThrowIfNull(auditEvent);

        // The chain is derived from the event's tenant, never chosen by the caller.
        var chainId = AuditChainScope.ForEvent(auditEvent.TenantId).ChainId;
        var eventHash = ComputeEventHash(auditEvent);
        var checksum = ComputeChecksum(auditEvent);
        var algorithmVersion = AuditCanonicalizer.CurrentVersion;
        var enableDigitalSignatures = DigitalSignaturesEnabled;

        const int maxRetries = 10;
        var baseDelay = TimeSpan.FromMilliseconds(100);

        // On SQL Server the transaction-scoped sp_getapplock is the sole serializer —
        // taking a process-local semaphore on top would mask a broken applock in
        // single-process tests. On providers without applock support (SQLite in tests)
        // the semaphore is what serializes the read-modify-write.
        var useLocalFallback = !_auditIntegrityRepository.SupportsCrossProcessAppendLock;

        // The retry loop is defense-in-depth. Under sp_getapplock the read-modify-write
        // is strictly serialized, so duplicate-key and deadlock on SequenceNumber should
        // essentially never fire here.
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            // Captured by AppendCore and read by the retry/catch below so we can detach
            // ONLY the integrity entity we just added, not clear the whole change tracker.
            // Clearing would also detach entities AuditLogger has tracked in the outer
            // transaction (e.g. the AuditEventEntity it just saved), silently decoupling
            // them from EF even though their rows still live inside the same SQL transaction.
            AuditIntegrityEntity? pendingIntegrity = null;

            try
            {
                AuditIntegrityEntity? committed = null;

                if (useLocalFallback)
                {
                    await _localAppendLock.WaitAsync(cancellationToken);
                }

                try
                {
                    // Body of the append critical section — takes the applock, reads the
                    // chain head, inserts the new row. Shared by the two entry paths
                    // below (join-outer-transaction vs open-our-own).
                    async Task AppendCore()
                    {
                        // sp_getapplock @LockOwner='Transaction' — cross-process serializer.
                        // No-op on non-SQL-Server providers; the outer semaphore covers them.
                        await _auditIntegrityRepository.AcquireAppendLockAsync(chainId, cancellationToken);

                        var previousIntegrity =
                            await _auditIntegrityRepository.GetLatestBySequenceAsync(chainId, cancellationToken);
                        var previousHash = previousIntegrity?.EventHash;
                        var nextSequence = (previousIntegrity?.SequenceNumber ?? 0) + 1;

                        // Capture timestamp inside the lock to ensure monotonic ordering
                        // with sequence numbers (#8: prevents spurious chain discontinuity
                        // alerts when two concurrent appends commit in opposite timestamp order).
                        var timestamp = _timeProvider.GetUtcNow();

                        // HMAC and digital signature are computed inside the lock because
                        // they now bind the event to its chain position. Each carries the id of the
                        // signing key that produced it so verification reselects the exact key.
                        var bindingInput = BuildChainBindingInput(
                            algorithmVersion, chainId, eventHash, previousHash, nextSequence, timestamp);
                        var hmac = await ComputeHmacAsync(bindingInput, cancellationToken);
                        var signature = enableDigitalSignatures
                            ? await CreateDigitalSignatureAsync(bindingInput, cancellationToken)
                            : (Signature: (string?)null, KeyId: (string?)null);

                        pendingIntegrity = new AuditIntegrityEntity
                        {
                            EventId = auditEvent.EventId,
                            ChainId = chainId,
                            EventHash = eventHash,
                            PreviousEventHash = previousHash,
                            TrustedTimestamp = timestamp,
                            SequenceNumber = nextSequence,
                            HmacSignature = hmac.Signature,
                            HmacKeyId = hmac.KeyId,
                            Checksum = checksum,
                            AlgorithmVersion = algorithmVersion,
                            DigitalSignature = signature.Signature,
                            DigitalSignatureKeyId = signature.KeyId
                        };

                        await _auditIntegrityRepository.AddAsync(pendingIntegrity, cancellationToken);
                        await _auditIntegrityRepository.SaveChangesAsync(cancellationToken);
                        committed = pendingIntegrity;
                    }

                    // When AuditLogger wraps event+integrity in one atomic transaction, the
                    // context already owns a transaction on this DbContext. Opening a nested
                    // one would throw "connection already in a transaction", corrupting EF's
                    // change tracker and breaking ResilientAuditLogger retries. Join the
                    // existing transaction instead; the applock still binds to it.
                    if (_auditIntegrityRepository.CurrentTransaction is not null)
                    {
                        await AppendCore();
                    }
                    else
                    {
                        await _auditIntegrityRepository.ExecuteInTransactionAsync(
                            AppendCore, cancellationToken);
                    }
                }
                finally
                {
                    if (useLocalFallback)
                    {
                        try
                        {
                            _localAppendLock.Release();
                        }
                        catch (SemaphoreFullException ex)
                        {
                            _logger.LogWarning(ex, "Attempted to release local append lock that was not held");
                        }
                    }
                }

                _logger.LogDebug(
                    "Created integrity record for event {EventId} in chain {ChainId} with sequence {SequenceNumber} (attempt {Attempt})",
                    auditEvent.EventId, chainId, committed!.SequenceNumber, attempt);

                return new AuditIntegrityDto { EventId = committed.EventId, ChainId = committed.ChainId };
            }
            catch (DbUpdateException ex)
                when (DuplicateKeyDetector.IsDuplicateKey(ex) || DeadlockDetector.IsDeadlock(ex))
            {
                var conflictKind = DuplicateKeyDetector.IsDuplicateKey(ex) ? "duplicate-key" : "deadlock";

                if (attempt >= maxRetries)
                {
                    _logger.LogError(ex,
                        "Failed to create integrity record for event {EventId} after {MaxRetries} attempts ({ConflictKind})",
                        auditEvent.EventId, maxRetries, conflictKind);
                    throw new InvalidOperationException(
                        $"Failed to create integrity record for event {auditEvent.EventId} after {maxRetries} attempts. " +
                        "This may indicate high concurrency or a systemic issue.", ex);
                }

                // Detach only the integrity entity this attempt added. Leaves any entities
                // tracked by an outer transaction (e.g. AuditLogger's AuditEventEntity)
                // attached so the outer commit still persists them.
                if (pendingIntegrity is not null)
                {
                    await _auditIntegrityRepository.DetachAsync(pendingIntegrity, cancellationToken);
                }

                var exponentialDelay = baseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt - 1, 5));
                var jitterAmount = Random.Shared.Next(0, (int)(exponentialDelay * 0.3));
                var delay = TimeSpan.FromMilliseconds(exponentialDelay + jitterAmount);

                _logger.LogWarning(
                    "Retryable write conflict ({ConflictKind}) for event {EventId}. Retry {RetryCount}/{MaxRetries} after {DelayMs}ms",
                    conflictKind, auditEvent.EventId, attempt, maxRetries, delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken);
            }
        }

        throw new InvalidOperationException(
            $"Failed to create integrity record for event {auditEvent.EventId} after {maxRetries} retries");
    }


    /// <summary>
    /// Creates integrity records for a batch of audit events atomically.
    /// Pre-computes per-event hashes outside the append locks, groups the events by chain, then takes
    /// every affected chain's lock in one fixed order, reads each chain head and builds each chain's new
    /// links in memory before a single bulk write. Within a chain the input order is kept.
    /// HMAC and digital signature are computed inside the locks because they include chain metadata.
    /// </summary>
    public async Task<IReadOnlyList<AuditIntegrityDto>> CreateIntegrityRecordBatchAsync(
        IReadOnlyList<AuditIntegrityDto> auditEvents,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (auditEvents.Count == 0)
            return [];

        // Single event: delegate to existing method to avoid regression risk
        if (auditEvents.Count == 1)
        {
            var single = await CreateIntegrityRecordAsync(auditEvents[0], cancellationToken);
            return [single];
        }

        const int maxRetries = 10;
        var baseDelay = TimeSpan.FromMilliseconds(100);
        var algorithmVersion = AuditCanonicalizer.CurrentVersion;
        var enableDigitalSignatures = DigitalSignaturesEnabled;

        // Pre-compute event hashes and checksums OUTSIDE the lock — these depend only on
        // event data. HMAC and digital signature are computed INSIDE the lock because they
        // now include chain metadata (previousHash, sequenceNumber, trustedTimestamp).
        var precomputed = new (string EventHash, string Checksum)[auditEvents.Count];
        var indexesByChain = new Dictionary<Guid, List<int>>();
        for (int i = 0; i < auditEvents.Count; i++)
        {
            var evt = auditEvents[i];
            precomputed[i] = (ComputeEventHash(evt), ComputeChecksum(evt));

            var eventChainId = AuditChainScope.ForEvent(evt.TenantId).ChainId;
            if (!indexesByChain.TryGetValue(eventChainId, out var indexes))
            {
                indexesByChain[eventChainId] = indexes = [];
            }

            indexes.Add(i);
        }

        // One fixed lock order for every writer (ordinal order of the lock resource name), so two
        // batches that share chains can never hold each other's locks in opposite order and deadlock.
        var chainGroups = indexesByChain
            .OrderBy(static group => group.Key.ToString("N"), StringComparer.Ordinal)
            .ToList();

        // Semaphore is a fallback for providers without applock support — see the
        // per-event method for the rationale.
        var useLocalFallback = !_auditIntegrityRepository.SupportsCrossProcessAppendLock;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            // Captured by AppendBatchCore and read by the retry/catch below so we can detach
            // ONLY the integrity entities we added in this attempt, not clear the whole change
            // tracker. See the per-event method for the rationale — clearing would also strip
            // AuditLogger's tracked AuditEventEntity rows out of the outer transaction's view.
            List<AuditIntegrityEntity>? pendingEntities = null;

            try
            {
                if (useLocalFallback)
                {
                    await _localAppendLock.WaitAsync(cancellationToken);
                }

                try
                {
                    async Task AppendBatchCore()
                    {
                        // sp_getapplock @LockOwner='Transaction' — cross-process serializer.
                        // No-op on non-SQL-Server providers; the outer semaphore covers them.
                        foreach (var (lockChainId, _) in chainGroups)
                        {
                            await _auditIntegrityRepository.AcquireAppendLockAsync(lockChainId, cancellationToken);
                        }

                        // Capture timestamp inside the locks to ensure monotonic ordering
                        // with sequence numbers in every affected chain (#8).
                        var timestamp = _timeProvider.GetUtcNow();

                        var entities = new List<AuditIntegrityEntity>(auditEvents.Count);
                        foreach (var (chainId, indexes) in chainGroups)
                        {
                            var previousIntegrity =
                                await _auditIntegrityRepository.GetLatestBySequenceAsync(chainId, cancellationToken);
                            string? previousHash = previousIntegrity?.EventHash;
                            long sequenceNumber = previousIntegrity?.SequenceNumber ?? 0;

                            foreach (var i in indexes)
                            {
                                sequenceNumber++;

                                // HMAC and digital signature bind the event to its chain and position; each
                                // carries the id of the signing key that produced it.
                                var bindingInput = BuildChainBindingInput(
                                    algorithmVersion, chainId, precomputed[i].EventHash, previousHash,
                                    sequenceNumber, timestamp);
                                var hmac = await ComputeHmacAsync(bindingInput, cancellationToken);
                                var signature = enableDigitalSignatures
                                    ? await CreateDigitalSignatureAsync(bindingInput, cancellationToken)
                                    : (Signature: (string?)null, KeyId: (string?)null);

                                var entity = new AuditIntegrityEntity
                                {
                                    EventId = auditEvents[i].EventId,
                                    ChainId = chainId,
                                    EventHash = precomputed[i].EventHash,
                                    PreviousEventHash = previousHash,
                                    TrustedTimestamp = timestamp,
                                    SequenceNumber = sequenceNumber,
                                    HmacSignature = hmac.Signature,
                                    HmacKeyId = hmac.KeyId,
                                    Checksum = precomputed[i].Checksum,
                                    AlgorithmVersion = algorithmVersion,
                                    DigitalSignature = signature.Signature,
                                    DigitalSignatureKeyId = signature.KeyId
                                };
                                entities.Add(entity);

                                // Chain: the next event in this chain links to this event's hash
                                previousHash = entity.EventHash;
                            }
                        }

                        pendingEntities = entities;
                        await _auditIntegrityRepository.AddRangeAsync(entities, cancellationToken);
                        await _auditIntegrityRepository.SaveChangesAsync(cancellationToken);
                    }

                    // Join an outer transaction if one is already active (e.g. AuditLogger's
                    // atomic event+integrity path); otherwise open our own. Nesting via
                    // ExecuteInTransactionAsync would call BeginTransactionAsync on a context
                    // that already has a transaction and throw, corrupting EF's change
                    // tracker and breaking ResilientAuditLogger's retry.
                    if (_auditIntegrityRepository.CurrentTransaction is not null)
                    {
                        await AppendBatchCore();
                    }
                    else
                    {
                        await _auditIntegrityRepository.ExecuteInTransactionAsync(
                            AppendBatchCore, cancellationToken);
                    }
                }
                finally
                {
                    if (useLocalFallback)
                    {
                        try
                        {
                            _localAppendLock.Release();
                        }
                        catch (SemaphoreFullException ex)
                        {
                            _logger.LogWarning(ex, "Attempted to release local append lock that was not held");
                        }
                    }
                }

                _logger.LogDebug(
                    "Created {Count} integrity records in {ChainCount} chain(s) in batch (attempt {Attempt})",
                    auditEvents.Count, chainGroups.Count, attempt);

                return auditEvents.Select(static e => new AuditIntegrityDto
                {
                    EventId = e.EventId,
                    ChainId = AuditChainScope.ForEvent(e.TenantId).ChainId
                }).ToList();
            }
            catch (DbUpdateException ex)
                when (DuplicateKeyDetector.IsDuplicateKey(ex) || DeadlockDetector.IsDeadlock(ex))
            {
                var conflictKind = DuplicateKeyDetector.IsDuplicateKey(ex) ? "duplicate-key" : "deadlock";

                if (attempt >= maxRetries)
                {
                    _logger.LogError(ex,
                        "Failed to create batch integrity records after {MaxRetries} attempts ({ConflictKind})",
                        maxRetries, conflictKind);
                    throw new InvalidOperationException(
                        $"Failed to create batch integrity records after {maxRetries} attempts. " +
                        "This may indicate high concurrency or a systemic issue.", ex);
                }

                // Detach only the integrity entities this attempt added. Leaves any entities
                // tracked by an outer transaction (e.g. AuditLogger's AuditEventEntity rows)
                // attached so the outer commit still persists them.
                if (pendingEntities is { Count: > 0 })
                {
                    await _auditIntegrityRepository.DetachRangeAsync(pendingEntities, cancellationToken);
                }

                var exponentialDelay = baseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt - 1, 5));
                var jitterAmount = Random.Shared.Next(0, (int)(exponentialDelay * 0.3));
                var delay = TimeSpan.FromMilliseconds(exponentialDelay + jitterAmount);

                _logger.LogWarning(
                    "Retryable write conflict ({ConflictKind}) in batch. Retry {RetryCount}/{MaxRetries} after {DelayMs}ms",
                    conflictKind, attempt, maxRetries, delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken);
            }
        }

        throw new InvalidOperationException(
            $"Failed to create batch integrity records after {maxRetries} retries");
    }

    /// <summary>
    /// Verifies the integrity of a specific audit event by its ID.
    /// </summary>
    public async Task<bool> VerifyIntegrityAsync(Guid eventId, CancellationToken cancellationToken = default)
    {
        var auditEvent = await _auditEventRepository.GetByIdAsync(eventId, cancellationToken);

        if (auditEvent == null)
        {
            _logger.LogWarning("Audit event {EventId} not found", eventId);
            return false;
        }

        return await VerifyStoredIntegrityAsync(auditEvent, recordAlert: true, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool?> VerifyAsync(AuditEventIntegrityTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.TenantId == Guid.Empty || target.EventId == Guid.Empty ||
            ((target.EntityType is not null || target.EntityId is not null) &&
             (string.IsNullOrWhiteSpace(target.EntityType) || string.IsNullOrWhiteSpace(target.EntityId))))
            return null;

        var auditEvent = await _auditEventRepository.FirstOrDefaultAsync(
            e => e.EventId == target.EventId && e.TenantId == target.TenantId && e.EntityType == target.EntityType &&
                 e.EntityId == target.EntityId && e.EventType == target.EventType && e.InsertedDate != null,
            cancellationToken);

        // SQL collations can compare stored values differently from the caller's resource policy.
        if (auditEvent is null || auditEvent.EntityType != target.EntityType || auditEvent.EntityId != target.EntityId ||
            auditEvent.EventType != target.EventType)
            return null;

        return await VerifyStoredIntegrityAsync(auditEvent, recordAlert: false, cancellationToken);
    }

    /// <summary>
    /// Verify a tenant link already loaded under the caller's transaction, without another
    /// repository read or alert write. Requires chain-bound authentication. The caller is
    /// responsible for authorizing the tenant and checking ordering between adjacent links.
    /// </summary>
    public async Task<bool> VerifyLoadedTenantLinkAsync(Guid tenantId, AuditEventEntity auditEvent,
        AuditIntegrityEntity integrity, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (tenantId == Guid.Empty || auditEvent.TenantId != tenantId || integrity.ChainId != tenantId ||
            auditEvent.EventId == Guid.Empty || integrity.EventId != auditEvent.EventId ||
            auditEvent.InsertedDate == null || integrity.SequenceNumber < 1 ||
            integrity.AlgorithmVersion < AuditCanonicalizer.ChainBoundVersion ||
            integrity.AlgorithmVersion > AuditCanonicalizer.CurrentVersion ||
            string.IsNullOrWhiteSpace(integrity.HmacSignature) || string.IsNullOrWhiteSpace(integrity.HmacKeyId))
            return false;
        return await VerifyIntegrityAsync(auditEvent, integrity, recordAlert: false, cancellationToken) is null;
    }

    private async Task<bool> VerifyStoredIntegrityAsync(AuditEventEntity auditEvent, bool recordAlert,
        CancellationToken cancellationToken)
    {
        var integrity = await _auditIntegrityRepository.GetByEventIdAsync(auditEvent.EventId, cancellationToken);
        if (integrity is null)
        {
            _logger.LogWarning("Integrity record for event {EventId} not found", auditEvent.EventId);
            return false;
        }

        return await VerifyIntegrityAsync(auditEvent, integrity, recordAlert, cancellationToken) is null;
    }

    /// <summary>
    /// Verifies the integrity of an audit event using already-loaded entities.
    /// Avoids re-fetching from the database when the caller already has the data.
    /// Uses constant-time comparison for cryptographic values to prevent timing attacks (#10).
    /// </summary>
    /// <returns><c>null</c> when the record is valid; otherwise the reason it is not.</returns>
    private async Task<string?> VerifyIntegrityAsync(
        AuditEventEntity auditEvent,
        AuditIntegrityEntity integrity,
        bool recordAlert,
        CancellationToken cancellationToken)
    {
        var eventId = auditEvent.EventId;

        // The version before chain binding is still verified under its own input; anything else is unexpected.
        if (integrity.AlgorithmVersion > AuditCanonicalizer.CurrentVersion ||
            integrity.AlgorithmVersion < AuditCanonicalizer.ChainBoundVersion - 1)
        {
            _logger.LogWarning(
                "Integrity record for event {EventId} has unexpected AlgorithmVersion {Version} (expected {Expected})",
                eventId, integrity.AlgorithmVersion, AuditCanonicalizer.CurrentVersion);
        }

        // A chain-bound record must be in the chain derived from its event's tenant. A record written
        // before chain binding is not signed over a chain id, so it is valid only in the system chain,
        // where the migration put every such record; otherwise it could be moved between chains unnoticed.
        var expectedChainId = integrity.AlgorithmVersion >= AuditCanonicalizer.ChainBoundVersion
            ? AuditChainScope.ForEvent(auditEvent.TenantId).ChainId
            : AuditChainScope.SystemChainId;
        if (integrity.ChainId != expectedChainId)
        {
            _logger.LogError(
                "Chain mismatch for event {EventId}: integrity record is in chain {ActualChainId}, expected {ExpectedChainId}",
                eventId, integrity.ChainId, expectedChainId);
            return await InvalidAsync(ChainMismatchReason);
        }

        // Verify event hash (use constant-time comparison to prevent timing attacks)
        string currentHash;
        try
        {
            currentHash = ComputeEventHash(
                auditEvent.EventId, auditEvent.EventType, auditEvent.User,
                auditEvent.InsertedDate, auditEvent.JsonData);
        }
        catch (JsonException ex)
        {
            // Malformed JsonData is itself evidence of tampering (#7)
            _logger.LogError(ex, "Failed to parse JsonData for event {EventId} — treating as tamper", eventId);
            return await InvalidAsync("JsonData is malformed (unparseable JSON)");
        }

        // Constant-time Base64 comparison via MillWorks.Cryptography (consolidated FixedTimeEquals).
        if (!ConstantTime.EqualsBase64(currentHash, integrity.EventHash))
        {
            _logger.LogError("Hash mismatch for event {EventId}. Expected: {Expected}, Actual: {Actual}",
                eventId, integrity.EventHash, currentHash);
            return await InvalidAsync("Hash mismatch detected");
        }

        // Verify HMAC (binds chain-position metadata; verified via the HMAC ISigner over the
        // signing key reselected by the persisted key id).
        if (!string.IsNullOrEmpty(integrity.HmacSignature))
        {
            var hmacValid = await VerifyHmacAsync(integrity, cancellationToken);
            if (!hmacValid)
            {
                _logger.LogError("HMAC mismatch for event {EventId}", eventId);
                return await InvalidAsync("HMAC verification failed");
            }
        }

        // Verify checksum (version-independent — uses only immutable fields)
        var currentChecksum = ComputeChecksum(auditEvent.EventId, auditEvent.EventType, auditEvent.UserId);
        if (!ConstantTime.EqualsBase64(currentChecksum, integrity.Checksum))
        {
            _logger.LogError("Checksum mismatch for event {EventId}", eventId);
            return await InvalidAsync("Checksum verification failed");
        }

        // Verify digital signature if present (now includes chain position metadata)
        if (string.IsNullOrEmpty(integrity.DigitalSignature)) return null;
        var signatureValid = await VerifyDigitalSignatureAsync(integrity, cancellationToken);

        if (signatureValid) return null;
        _logger.LogError("Digital signature verification failed for event {EventId}", eventId);
        return await InvalidAsync("Digital signature invalid");

        async Task<string> InvalidAsync(string reason)
        {
            if (recordAlert)
                await LogTamperAlertAsync(eventId, integrity.ChainId, reason, cancellationToken);
            return reason;
        }
    }

    /// <summary>
    /// Verifies the integrity of one audit chain within a specified date range.
    /// Processes records in pages to avoid loading the entire chain into memory.
    /// </summary>
    public async Task<TamperDetectionResult> VerifyChainIntegrityAsync(
        AuditChainScope scope,
        DateTimeOffset? startDate = null,
        DateTimeOffset? endDate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        const int pageSize = 1000;
        var chainId = scope.ChainId;

        var result = new TamperDetectionResult
        {
            ChainId = chainId,
            StartDate = startDate ?? DateTimeOffset.MinValue,
            EndDate = endDate ?? _timeProvider.GetUtcNow(),
            VerificationTime = _timeProvider.GetUtcNow()
        };

        var window = await _auditIntegrityRepository.GetVerificationWindowAsync(
            chainId, startDate, endDate, cancellationToken);
        result.TotalEvents = window.Count;
        if (window.Count == 0)
        {
            result.IsValid = true;
            return result;
        }

        // Start immediately before the first matching link in this append-only chain.
        // The page still checks both timestamps and chain membership on every read.
        long? afterSequence = window.FirstSequence == long.MinValue ? null : window.FirstSequence - 1;
        string? previousHash = null;

        while (true)
        {
            var page = await _auditIntegrityRepository.GetVerificationPageAsync(
                chainId, startDate, endDate, afterSequence, pageSize, cancellationToken);

            if (page.Count == 0)
                break;

            foreach (var integrity in page)
            {
                result.EventsChecked++;

                // Verify chain continuity
                if (previousHash != null && integrity.PreviousEventHash != previousHash)
                {
                    result.ChainBroken = true;
                    result.TamperedEvents.Add(new TamperedEvent
                    {
                        EventId = integrity.EventId,
                        Reason = "Chain discontinuity detected",
                        DetectedAt = _timeProvider.GetUtcNow()
                    });
                    _logger.LogError("Chain {ChainId} broken at event {EventId}", chainId, integrity.EventId);
                }

                // Verify individual event integrity using already-loaded entities (avoids N+1 re-fetches)
                if (integrity.AuditEvent != null)
                {
                    var failure = await VerifyIntegrityAsync(integrity.AuditEvent, integrity, recordAlert: true, cancellationToken);
                    if (failure is not null)
                    {
                        result.TamperedEvents.Add(new TamperedEvent
                        {
                            EventId = integrity.EventId,
                            // A record in the wrong chain is its own finding; other failures keep
                            // the general reason (the specific one is in the security event).
                            Reason = failure == ChainMismatchReason
                                ? ChainMismatchReason
                                : "Integrity verification failed",
                            DetectedAt = _timeProvider.GetUtcNow()
                        });
                    }
                }
                else
                {
                    // #4: Missing AuditEvent row is itself a tamper finding — the integrity record
                    // exists but the actual audit event was deleted without deleting the chain link.
                    result.TamperedEvents.Add(new TamperedEvent
                    {
                        EventId = integrity.EventId,
                        Reason = "Audit event missing for integrity record",
                        DetectedAt = _timeProvider.GetUtcNow()
                    });
                    _logger.LogError(
                        "Audit event {EventId} missing (integrity record exists but event row was deleted)",
                        integrity.EventId);
                    await LogTamperAlertAsync(integrity.EventId, chainId, "Audit event missing for integrity record", cancellationToken);
                }

                previousHash = integrity.EventHash;
            }

            if (page.Count < pageSize)
                break;

            afterSequence = page[^1].SequenceNumber;
        }

        result.IsValid = result is { ChainBroken: false, TamperedEvents.Count: 0 };
        return result;
    }

    /// <summary>
    /// Verifies the integrity of the sequence numbers in one chain.
    /// </summary>
    public async Task<bool> VerifySequenceIntegrityAsync(AuditChainScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var isValid = await _auditIntegrityRepository.IsSequenceContiguousAsync(scope.ChainId, cancellationToken);
        if (!isValid)
        {
            _logger.LogError("Sequence gap or duplicate detected in audit integrity chain {ChainId}", scope.ChainId);
        }

        return isValid;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditChainScope>> ListChainsAsync(AuditChainScope? after, int take,
        CancellationToken cancellationToken = default)
    {
        var chainIds = await _auditIntegrityRepository.GetChainIdsAsync(after?.ChainId, take, cancellationToken);
        return chainIds.ConvertAll(AuditChainScope.FromChainId);
    }

    /// <summary>
    /// Detects tampering in one chain within a specified time frame.
    /// </summary>
    public async Task<List<TamperAlert>> DetectTamperingAsync(
        AuditChainScope scope,
        int hoursBack = 24,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var alerts = new List<TamperAlert>();
        var checkTime = _timeProvider.GetUtcNow().AddHours(-hoursBack);

        // Check for sequence gaps
        var sequenceValid = await VerifySequenceIntegrityAsync(scope, cancellationToken);
        if (!sequenceValid)
        {
            alerts.Add(new TamperAlert
            {
                ChainId = scope.ChainId,
                AlertType = "Sequence Gap",
                Description = "Audit sequence numbers have gaps",
                DetectedAt = _timeProvider.GetUtcNow(),
                Severity = TamperSeverity.High
            });
        }

        // Check chain integrity — this also verifies individual event integrity,
        // so there's no need for a separate per-event loop
        var chainResult = await VerifyChainIntegrityAsync(scope, checkTime, null, cancellationToken);
        if (chainResult.ChainBroken)
        {
            alerts.Add(new TamperAlert
            {
                ChainId = scope.ChainId,
                AlertType = "Chain Broken",
                Description = "Audit chain integrity compromised",
                DetectedAt = _timeProvider.GetUtcNow(),
                Severity = TamperSeverity.Critical
            });
        }

        foreach (var tamperedEvent in chainResult.TamperedEvents)
        {
            alerts.Add(new TamperAlert
            {
                ChainId = scope.ChainId,
                EventId = tamperedEvent.EventId,
                AlertType = tamperedEvent.Reason == ChainMismatchReason
                    ? ChainMismatchAlertType
                    : "Integrity Violation",
                Description = tamperedEvent.Reason,
                DetectedAt = tamperedEvent.DetectedAt,
                Severity = TamperSeverity.Critical
            });
        }

        return alerts;
    }

    /// <summary>
    /// Exports the integrity proof for a specific audit event as a byte array.
    /// </summary>
    public async Task<byte[]> ExportIntegrityProofAsync(
        Guid eventId,
        CancellationToken cancellationToken = default)
    {
        var integrity = await _auditIntegrityRepository.GetByEventIdAsync(eventId, cancellationToken);

        if (integrity == null)
        {
            throw new InvalidOperationException($"No integrity record found for event {eventId}");
        }

        var proof = new
        {
            EventId = eventId,
            integrity.ChainId,
            integrity.EventHash,
            PreviousHash = integrity.PreviousEventHash,
            Timestamp = integrity.TrustedTimestamp,
            Sequence = integrity.SequenceNumber,
            Signature = integrity.DigitalSignature,
            Algorithm = integrity.AlgorithmVersion,
            VerificationInstructions = "Use SHA-256 to hash the event data and compare with EventHash"
        };

        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(proof);
    }

    // Private helper methods
    /// <summary>
    /// Computes the SHA-256 event hash over the canonical <c>'|'</c>-delimited field projection
    /// (eventId, eventType, user, normalized inserted date, canonicalized JSON). Which fields are
    /// hashed and how they are framed is audit-domain logic and stays here; the raw SHA-256 is
    /// delegated to <see cref="IHasher"/>.
    /// </summary>
    private string ComputeEventHash(Guid eventId, string? eventType, string? user,
        DateTimeOffset? insertedDate, string? jsonData)
    {
        var writer = new ArrayBufferWriter<byte>();
        AppendUtf8(writer, eventId.ToString());
        AppendUtf8(writer, "|");
        AppendUtf8(writer, eventType ?? string.Empty);
        AppendUtf8(writer, "|");
        AppendUtf8(writer, user ?? string.Empty);
        AppendUtf8(writer, "|");
        AppendUtf8(writer, AuditCanonicalizer.NormalizeDate(insertedDate));
        AppendUtf8(writer, "|");
        AppendUtf8(writer, AuditCanonicalizer.Canonicalize(jsonData));

        return CryptoEncoding.ToBase64(_hasher.Sha256(writer.WrittenSpan));
    }

    /// <summary>
    /// Overload that computes the event hash directly from an <see cref="AuditIntegrityDto"/>.
    /// </summary>
    private string ComputeEventHash(AuditIntegrityDto e) =>
        ComputeEventHash(e.EventId, e.EventType, e.User, e.InsertedDate, e.JsonData);

    /// <summary>
    /// Computes a checksum for the immutable fields of the audit event using SHA-256.
    /// Uses length-prefixing to avoid ambiguous hash inputs; the raw SHA-256 is delegated to
    /// <see cref="IHasher"/>.
    /// </summary>
    private string ComputeChecksum(Guid eventId, string? eventType, Guid? userId)
    {
        var writer = new ArrayBufferWriter<byte>();
        AppendLengthPrefixed(writer, eventId.ToString());
        AppendLengthPrefixed(writer, eventType ?? string.Empty);
        AppendLengthPrefixed(writer, userId?.ToString() ?? string.Empty);

        return CryptoEncoding.ToBase64(_hasher.Sha256(writer.WrittenSpan));
    }

    /// <summary>
    /// Overload that computes the checksum directly from an <see cref="AuditIntegrityDto"/>.
    /// </summary>
    private string ComputeChecksum(AuditIntegrityDto e) =>
        ComputeChecksum(e.EventId, e.EventType, e.UserId);

    /// <summary>
    /// Computes the chain-binding HMAC via the HMAC <see cref="ISigner"/>, returning the Base64
    /// signature and the id of the signing key that produced it. The signer resolves the active
    /// symmetric key from <see cref="ISigningKeyProvider"/>; the key id is persisted so verification
    /// can reselect the exact key (rotation-safe).
    /// </summary>
    private async Task<(string Signature, string KeyId)> ComputeHmacAsync(
        byte[] input,
        CancellationToken cancellationToken)
    {
        var envelope = await _hmacSigner.SignAsync(input, IntegrityKeyScope, cancellationToken);
        return (envelope.ValueBase64, envelope.KeyId);
    }

    /// <summary>
    /// Verifies the chain-binding HMAC via the HMAC <see cref="IVerifier"/>, reselecting the signing
    /// key by the id persisted on the row. A row with an HMAC but no recorded key id, or a non-Base64
    /// HMAC, fails closed (treated as tamper).
    /// </summary>
    private async Task<bool> VerifyHmacAsync(AuditIntegrityEntity integrity, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(integrity.HmacKeyId) || string.IsNullOrEmpty(integrity.HmacSignature))
        {
            return false;
        }

        SignatureEnvelope envelope;
        try
        {
            envelope = SignatureEnvelope.FromBase64(
                SignatureAlgorithm.HmacSha256, integrity.HmacKeyId, integrity.HmacSignature);
        }
        catch (FormatException)
        {
            return false;
        }

        var input = BuildChainBindingInput(integrity);
        return await _hmacSigner.VerifyAsync(input, envelope, IntegrityKeyScope, cancellationToken);
    }

    /// <summary>
    /// Creates the RSA-PSS digital signature binding the event hash to its chain position via the
    /// RSA-PSS <see cref="ISigner"/>, returning the Base64 signature and the id of the signing key.
    /// Returns <c>(null, null)</c> when digital signatures are disabled.
    /// </summary>
    private async Task<(string? Signature, string? KeyId)> CreateDigitalSignatureAsync(
        byte[] input,
        CancellationToken cancellationToken)
    {
        if (_signatureSigner is null)
        {
            return (null, null);
        }

        var envelope = await _signatureSigner.SignAsync(input, IntegrityKeyScope, cancellationToken);
        return (envelope.ValueBase64, envelope.KeyId);
    }

    /// <summary>
    /// Verifies the RSA-PSS digital signature via the RSA-PSS <see cref="IVerifier"/>, reselecting the
    /// signing key by the id persisted on the row. When digital signatures are disabled there is no
    /// verifier to re-check a previously-written signature, so it is skipped (returns <c>true</c>),
    /// matching the pre-extraction behaviour. A signature with no recorded key id, or a non-Base64
    /// signature, fails closed.
    /// </summary>
    private async Task<bool> VerifyDigitalSignatureAsync(AuditIntegrityEntity integrity, CancellationToken cancellationToken)
    {
        if (_signatureSigner is null || string.IsNullOrEmpty(integrity.DigitalSignature))
        {
            return true;
        }

        if (string.IsNullOrEmpty(integrity.DigitalSignatureKeyId))
        {
            return false;
        }

        SignatureEnvelope envelope;
        try
        {
            envelope = SignatureEnvelope.FromBase64(
                SignatureAlgorithm.RsaPssSha256, integrity.DigitalSignatureKeyId, integrity.DigitalSignature);
        }
        catch (FormatException)
        {
            return false;
        }

        var input = BuildChainBindingInput(integrity);
        return await _signatureSigner.VerifyAsync(input, envelope, IntegrityKeyScope, cancellationToken);
    }

    /// <summary>
    /// Builds the length-prefixed byte buffer that binds an event to its chain and position.
    /// From <see cref="AuditCanonicalizer.ChainBoundVersion"/> on, the input is a version label, the
    /// chain id, then eventHash, previousEventHash, sequenceNumber and the normalized trusted timestamp,
    /// so a record cannot be verified in another chain or under another version's framing. Earlier
    /// versions sign only the last four fields and are reproduced exactly so their records keep
    /// verifying. This framing is audit-domain logic; the signers compute the HMAC / RSA-PSS over the
    /// buffer. Length-prefixing prevents concatenation ambiguity (e.g. "A|B|C" vs "A|B" + "|C").
    /// </summary>
    private static byte[] BuildChainBindingInput(
        int algorithmVersion,
        Guid chainId,
        string eventHash,
        string? previousEventHash,
        long sequenceNumber,
        DateTimeOffset trustedTimestamp)
    {
        var timestampString = AuditCanonicalizer.NormalizeDate(trustedTimestamp);
        var previous = previousEventHash ?? string.Empty;

        var writer = new ArrayBufferWriter<byte>();
        if (algorithmVersion >= AuditCanonicalizer.ChainBoundVersion)
        {
            AppendLengthPrefixed(writer, ChainBoundInputLabel);
            AppendLengthPrefixed(writer, chainId.ToString("N"));
        }

        AppendLengthPrefixed(writer, eventHash);
        AppendLengthPrefixed(writer, previous);
        AppendLengthPrefixed(writer, sequenceNumber.ToString(CultureInfo.InvariantCulture));
        AppendLengthPrefixed(writer, timestampString);
        return writer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Rebuilds the signed input of a stored record under the algorithm version recorded on it.
    /// </summary>
    private static byte[] BuildChainBindingInput(AuditIntegrityEntity integrity) =>
        BuildChainBindingInput(
            integrity.AlgorithmVersion, integrity.ChainId, integrity.EventHash, integrity.PreviousEventHash,
            integrity.SequenceNumber, integrity.TrustedTimestamp);

    /// <summary>
    /// Appends the UTF-8 bytes of <paramref name="value"/> to <paramref name="writer"/>.
    /// </summary>
    private static void AppendUtf8(ArrayBufferWriter<byte> writer, string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        if (byteCount == 0)
        {
            return;
        }

        var span = writer.GetSpan(byteCount);
        var written = Encoding.UTF8.GetBytes(value, span);
        writer.Advance(written);
    }

    /// <summary>
    /// Appends a length-prefixed string to <paramref name="writer"/>.
    /// Format: 4-byte big-endian length + UTF-8 bytes. Prevents concatenation ambiguity.
    /// </summary>
    private static void AppendLengthPrefixed(ArrayBufferWriter<byte> writer, string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lengthBytes, byteCount);
        writer.Write(lengthBytes);

        if (byteCount == 0)
        {
            return;
        }

        var span = writer.GetSpan(byteCount);
        var written = Encoding.UTF8.GetBytes(value, span);
        writer.Advance(written);
    }

    /// <summary>
    /// Logs a tamper alert to the security event system
    /// </summary>
    /// <param name="eventId"></param>
    /// <param name="chainId">The chain of the integrity record the alert is about.</param>
    /// <param name="reason"></param>
    /// <param name="cancellationToken"></param>
    private async Task LogTamperAlertAsync(
        Guid eventId,
        Guid chainId,
        string reason,
        CancellationToken cancellationToken)
    {
        try
        {
            var securityEvent = new SecurityEventDto
            {
                EventType = SecurityEventType.AuditTamperAlert,
                Severity = SecurityEventSeverity.Critical,
                RelatedAuditEventId = eventId,
                Message = $"Tamper detected for audit event {eventId}: {reason}",
                Details = new Dictionary<string, object?>
                {
                    ["EventId"] = eventId,
                    ["ChainId"] = chainId,
                    ["Reason"] = reason,
                    ["DetectionMethod"] = "Integrity Verification",
                    ["Timestamp"] = _timeProvider.GetUtcNow()
                }
            };

            await _securityEventService.RecordEventAsync(securityEvent, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to log security event for tamper alert");
            // Don't throw - security event logging failure shouldn't break tamper detection
        }
    }
}
