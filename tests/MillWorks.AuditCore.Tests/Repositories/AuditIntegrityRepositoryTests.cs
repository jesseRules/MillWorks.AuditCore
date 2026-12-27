using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.Tests.Helpers;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories;

namespace MillWorks.AuditCore.Tests.Repositories;

/// <summary>
/// Tests for AuditIntegrityRepository query and validation methods.
/// </summary>
[TestFixture]
public class AuditIntegrityRepositoryTests
{
    private DbContextOptions<AuditDbContext> _options;
    private AuditDbContext _context;
    private AuditIntegrityRepository _repository;

    [SetUp]
    public void Setup()
    {
        _options = TestDbContextFactory.CreateInMemoryOptions();

        _context = new AuditDbContext(_options);
        _repository = new AuditIntegrityRepository(_context);
    }

    [TearDown]
    public void TearDown()
    {
        _repository.Dispose();
        _context.Dispose();
    }

    [Test]
    public async Task VerificationPagePreservesMissingEventsAndExclusiveCursor()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedIntegrity(Guid.NewGuid(), 1, "first", null, trustedTimestamp: now);
        var missing = Guid.NewGuid();
        _context.AuditIntegrity.Add(new AuditIntegrityEntity
        {
            EventId = missing, SequenceNumber = 2, TrustedTimestamp = now,
            EventHash = "second", PreviousEventHash = "first", Checksum = "fixture"
        });
        await _context.SaveChangesAsync();
        await SeedIntegrity(Guid.NewGuid(), 3, "third", "second", trustedTimestamp: now);
        _context.ChangeTracker.Clear();

        var page = await _repository.GetVerificationPageAsync(Guid.Empty, now, now, 1, 1);
        Assert.That(page.Single().EventId, Is.EqualTo(missing));
        Assert.That(page.Single().AuditEvent, Is.Null);
        Assert.That(_context.ChangeTracker.Entries(), Is.Empty);
    }

    [Test]
    public async Task VerificationPageKeepsSignedInputsAndInclusiveBoundsWithinOneChain()
    {
        var chain = Guid.NewGuid();
        var user = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow;
        var end = start.AddHours(1);
        var links = new List<AuditIntegrityEntity>();
        foreach (var (owner, sequence, timestamp) in new[]
                 {
                     (chain, 1, start.AddTicks(-1)), (chain, 2, start), (chain, 3, end),
                     (chain, 4, end.AddTicks(1)), (Guid.NewGuid(), 2, start)
                 })
        {
            var ev = new AuditEventEntity
            {
                TenantId = owner, UserId = user, User = "actor", EventType = "Update",
                InsertedDate = timestamp, JsonData = "{}"
            };
            var link = new AuditIntegrityEntity
            {
                EventId = ev.EventId, AuditEvent = ev, ChainId = owner, SequenceNumber = sequence,
                TrustedTimestamp = timestamp, AlgorithmVersion = 4, EventHash = "hash",
                PreviousEventHash = "previous", Checksum = "checksum", HmacKeyId = "h-key",
                HmacSignature = "hmac", DigitalSignatureKeyId = "d-key", DigitalSignature = "signature",
                Parameters = "unused"
            };
            links.Add(link);
            _context.AuditIntegrity.Add(link);
        }
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        var page = await _repository.GetVerificationPageAsync(chain, start, end, 0, 10);
        static object Inputs(AuditIntegrityEntity i) => new
        {
            i.Id, i.ChainId, i.SequenceNumber, i.TrustedTimestamp, i.EventId, i.EventHash, i.PreviousEventHash,
            i.Checksum, i.AlgorithmVersion, i.HmacKeyId, i.HmacSignature, i.DigitalSignatureKeyId, i.DigitalSignature,
            Event = new { i.AuditEvent!.EventId, i.AuditEvent.TenantId, i.AuditEvent.UserId, i.AuditEvent.User,
                i.AuditEvent.EventType, i.AuditEvent.InsertedDate, i.AuditEvent.JsonData }
        };
        Assert.That(page.Select(Inputs), Is.EqualTo(links.Skip(1).Take(2).Select(Inputs)));
        Assert.That(page.All(i => i.Parameters is null), Is.True);
        Assert.That(await _repository.GetVerificationPageAsync(chain, start, end, 3, 10), Is.Empty);
    }

    [Test]
    public async Task VerificationWindowUsesLowestMatchingSequenceEvenWhenTimestampsRegress()
    {
        var start = DateTimeOffset.UtcNow;
        var end = start.AddHours(1);
        await SeedIntegrity(Guid.NewGuid(), 1, "old", null, trustedTimestamp: start.AddTicks(-1));
        await SeedIntegrity(Guid.NewGuid(), 90001, "first", "old", trustedTimestamp: end);
        await SeedIntegrity(Guid.NewGuid(), 90002, "later", "first", trustedTimestamp: end.AddTicks(1));
        await SeedIntegrity(Guid.NewGuid(), 90003, "last", "later", trustedTimestamp: start);

        var window = await _repository.GetVerificationWindowAsync(Guid.Empty, start, end);
        Assert.That(window, Is.EqualTo((2, 90001L)));
        var first = await _repository.GetVerificationPageAsync(Guid.Empty, start, end, window.FirstSequence - 1, 1);
        var second = await _repository.GetVerificationPageAsync(Guid.Empty, start, end, first.Single().SequenceNumber, 1);
        Assert.That(first.Single().SequenceNumber, Is.EqualTo(90001));
        Assert.That(second.Single().SequenceNumber, Is.EqualTo(90003));
        Assert.That((await _repository.GetVerificationWindowAsync(Guid.NewGuid(), start, end)).Count, Is.Zero);
        Assert.That(await _repository.GetVerificationWindowAsync(Guid.Empty, start), Is.EqualTo((3, 90001L)));
        Assert.That(await _repository.GetVerificationWindowAsync(Guid.Empty, null, end), Is.EqualTo((3, 1L)));
        Assert.That(await _repository.GetVerificationWindowAsync(Guid.Empty), Is.EqualTo((4, 1L)));
    }

    #region GetByEventIdAsync

    /// <summary>
    /// Verifies retrieval of integrity record by event ID.
    /// </summary>
    [Test]
    public async Task GetByEventIdAsync_WithExistingEvent_ReturnsRecord()
    {
        // Arrange
        var eventId = Guid.NewGuid();
        await SeedIntegrity(eventId, 1, "hash1", null);

        // Act
        var result = await _repository.GetByEventIdAsync(eventId);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.EventId, Is.EqualTo(eventId));
    }

    /// <summary>
    /// Verifies null return for non-existent event ID.
    /// </summary>
    [Test]
    public async Task GetByEventIdAsync_WithNonExistentEvent_ReturnsNull()
    {
        // Act
        var result = await _repository.GetByEventIdAsync(Guid.NewGuid());

        // Assert
        Assert.That(result, Is.Null);
    }

    #endregion

    #region GetLatestBySequenceAsync

    /// <summary>
    /// Verifies the latest record by sequence number is returned.
    /// </summary>
    [Test]
    public async Task GetLatestBySequenceAsync_ReturnsHighestSequence()
    {
        // Arrange
        await SeedIntegrity(Guid.NewGuid(), 1, "h1", null);
        await SeedIntegrity(Guid.NewGuid(), 3, "h3", "h2");
        await SeedIntegrity(Guid.NewGuid(), 2, "h2", "h1");

        // Act
        var latest = await _repository.GetLatestBySequenceAsync(AuditChainScope.SystemChainId);

        // Assert
        Assert.That(latest, Is.Not.Null);
        Assert.That(latest!.SequenceNumber, Is.EqualTo(3));
    }

    /// <summary>
    /// Verifies null is returned when no records exist.
    /// </summary>
    [Test]
    public async Task GetLatestBySequenceAsync_EmptyTable_ReturnsNull()
    {
        // Act
        var latest = await _repository.GetLatestBySequenceAsync(AuditChainScope.SystemChainId);

        // Assert
        Assert.That(latest, Is.Null);
    }

    #endregion

    #region GetBySequenceRangeAsync

    /// <summary>
    /// Verifies sequence range query returns records in order.
    /// </summary>
    [Test]
    public async Task GetBySequenceRangeAsync_ReturnsOrderedRecordsInRange()
    {
        // Arrange
        await SeedIntegrity(Guid.NewGuid(), 1, "h1", null);
        await SeedIntegrity(Guid.NewGuid(), 2, "h2", "h1");
        await SeedIntegrity(Guid.NewGuid(), 3, "h3", "h2");
        await SeedIntegrity(Guid.NewGuid(), 4, "h4", "h3");

        // Act
        var results = (await _repository.GetBySequenceRangeAsync(AuditChainScope.SystemChainId, 2, 3)).ToList();

        // Assert
        Assert.That(results, Has.Count.EqualTo(2));
        Assert.That(results[0].SequenceNumber, Is.EqualTo(2));
        Assert.That(results[1].SequenceNumber, Is.EqualTo(3));
    }

    #endregion

    #region ValidateIntegrityChainAsync

    /// <summary>
    /// Verifies a valid chain returns true.
    /// </summary>
    [Test]
    public async Task ValidateIntegrityChainAsync_ValidChain_ReturnsTrue()
    {
        // Arrange
        await SeedIntegrity(Guid.NewGuid(), 1, "hash1", null);
        await SeedIntegrity(Guid.NewGuid(), 2, "hash2", "hash1");
        await SeedIntegrity(Guid.NewGuid(), 3, "hash3", "hash2");

        // Act
        var isValid = await _repository.ValidateIntegrityChainAsync(AuditChainScope.SystemChainId, 1, 3);

        // Assert
        Assert.That(isValid, Is.True);
    }

    /// <summary>
    /// Verifies a broken hash chain returns false.
    /// </summary>
    [Test]
    public async Task ValidateIntegrityChainAsync_BrokenHash_ReturnsFalse()
    {
        // Arrange
        await SeedIntegrity(Guid.NewGuid(), 1, "hash1", null);
        await SeedIntegrity(Guid.NewGuid(), 2, "hash2", "WRONG_HASH");

        // Act
        var isValid = await _repository.ValidateIntegrityChainAsync(AuditChainScope.SystemChainId, 1, 2);

        // Assert
        Assert.That(isValid, Is.False);
    }

    /// <summary>
    /// Verifies a gap in sequence numbers returns false.
    /// </summary>
    [Test]
    public async Task ValidateIntegrityChainAsync_SequenceGap_ReturnsFalse()
    {
        // Arrange
        await SeedIntegrity(Guid.NewGuid(), 1, "hash1", null);
        await SeedIntegrity(Guid.NewGuid(), 3, "hash3", "hash1"); // gap: seq 2 missing

        // Act
        var isValid = await _repository.ValidateIntegrityChainAsync(AuditChainScope.SystemChainId, 1, 3);

        // Assert
        Assert.That(isValid, Is.False);
    }

    /// <summary>
    /// Verifies an empty range is considered valid.
    /// </summary>
    [Test]
    public async Task ValidateIntegrityChainAsync_EmptyRange_ReturnsTrue()
    {
        // Act
        var isValid = await _repository.ValidateIntegrityChainAsync(AuditChainScope.SystemChainId, 100, 200);

        // Assert
        Assert.That(isValid, Is.True);
    }

    #endregion

    #region GetByAlgorithmVersionAsync

    /// <summary>
    /// Verifies filtering by algorithm version.
    /// </summary>
    [Test]
    public async Task GetByAlgorithmVersionAsync_ReturnsMatchingRecords()
    {
        // Arrange
        await SeedIntegrity(Guid.NewGuid(), 1, "h1", null, algorithmVersion: 1);
        await SeedIntegrity(Guid.NewGuid(), 2, "h2", "h1", algorithmVersion: 2);
        await SeedIntegrity(Guid.NewGuid(), 3, "h3", "h2", algorithmVersion: 1);

        // Act
        var results = (await _repository.GetByAlgorithmVersionAsync(1)).ToList();

        // Assert
        Assert.That(results, Has.Count.EqualTo(2));
        Assert.That(results.All(static r => r.AlgorithmVersion == 1), Is.True);
    }

    #endregion

    [TestCase(new long[] { }, true)]
    [TestCase(new long[] { 42 }, true)]
    [TestCase(new long[] { 3, 1, 2 }, true)]
    [TestCase(new long[] { 41, 42, 43 }, true)]
    [TestCase(new long[] { 1, 2, 4 }, false)]
    [TestCase(new long[] { 1, 1, 3 }, false)]
    [TestCase(new long[] { 1, 1, 2 }, false)]
    [TestCase(new long[] { long.MaxValue - 1, long.MaxValue }, true)]
    [TestCase(new long[] { long.MinValue, long.MinValue + 1 }, true)]
    [TestCase(new long[] { long.MinValue, long.MaxValue }, false)]
    public async Task IsSequenceContiguousAsync_ValidatesRangeAndUniqueness(long[] sequences, bool expected)
    {
        foreach (var sequence in sequences)
        {
            await SeedIntegrity(Guid.NewGuid(), sequence, "hash", null);
        }

        Assert.That(await _repository.IsSequenceContiguousAsync(AuditChainScope.SystemChainId), Is.EqualTo(expected));
    }

    #region GetByTrustedTimestampRangeAsync

    /// <summary>
    /// Verifies records within the trusted timestamp range are returned.
    /// </summary>
    [Test]
    public async Task GetByTrustedTimestampRangeAsync_ReturnsRecordsInRange()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        await SeedIntegrity(Guid.NewGuid(), 1, "h1", null, trustedTimestamp: now.AddDays(-10));
        await SeedIntegrity(Guid.NewGuid(), 2, "h2", "h1", trustedTimestamp: now.AddDays(-3));
        await SeedIntegrity(Guid.NewGuid(), 3, "h3", "h2", trustedTimestamp: now);

        // Act
        var results = (await _repository.GetByTrustedTimestampRangeAsync(now.AddDays(-5), now.AddDays(-1))).ToList();

        // Assert
        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(results[0].SequenceNumber, Is.EqualTo(2));
    }

    /// <summary>
    /// Verifies empty result when no records are in range.
    /// </summary>
    [Test]
    public async Task GetByTrustedTimestampRangeAsync_NoRecordsInRange_ReturnsEmpty()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        await SeedIntegrity(Guid.NewGuid(), 1, "h1", null, trustedTimestamp: now.AddDays(-30));

        // Act
        var results = (await _repository.GetByTrustedTimestampRangeAsync(now.AddDays(-5), now)).ToList();

        // Assert
        Assert.That(results, Is.Empty);
    }

    #endregion

    #region GetWithAuditEventsAsync

    /// <summary>
    /// Verifies records are returned with included audit events.
    /// </summary>
    [Test]
    public async Task GetWithAuditEventsAsync_IncludesRelatedEvents()
    {
        // Arrange
        var eventId = Guid.NewGuid();
        await SeedIntegrity(eventId, 1, "h1", null);

        // Act
        var results = (await _repository.GetWithAuditEventsAsync(AuditChainScope.SystemChainId)).ToList();

        // Assert
        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(results[0].AuditEvent, Is.Not.Null);
        Assert.That(results[0].AuditEvent!.EventId, Is.EqualTo(eventId));
    }

    /// <summary>
    /// Verifies date filters are respected.
    /// </summary>
    [Test]
    public async Task GetWithAuditEventsAsync_WithDateFilters_RespectsRange()
    {
        // Arrange
        var now = DateTimeOffset.UtcNow;
        await SeedIntegrity(Guid.NewGuid(), 1, "h1", null, trustedTimestamp: now.AddDays(-10));
        await SeedIntegrity(Guid.NewGuid(), 2, "h2", "h1", trustedTimestamp: now.AddDays(-3));
        await SeedIntegrity(Guid.NewGuid(), 3, "h3", "h2", trustedTimestamp: now);

        // Act
        var results = (await _repository.GetWithAuditEventsAsync(AuditChainScope.SystemChainId, now.AddDays(-5), now.AddDays(-1))).ToList();

        // Assert
        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(results[0].SequenceNumber, Is.EqualTo(2));
    }

    /// <summary>
    /// Verifies no date filters returns all records.
    /// </summary>
    [Test]
    public async Task GetWithAuditEventsAsync_NoDateFilters_ReturnsAll()
    {
        // Arrange
        await SeedIntegrity(Guid.NewGuid(), 1, "h1", null);
        await SeedIntegrity(Guid.NewGuid(), 2, "h2", "h1");

        // Act
        var results = (await _repository.GetWithAuditEventsAsync(AuditChainScope.SystemChainId)).ToList();

        // Assert
        Assert.That(results, Has.Count.EqualTo(2));
    }

    #endregion

    #region Helpers

    private async Task SeedIntegrity(Guid eventId, long sequenceNumber, string eventHash, string? previousHash,
        int algorithmVersion = 1, DateTimeOffset? trustedTimestamp = null)
    {
        // First seed an AuditEvent entity (FK requirement)
        var auditEvent = new AuditEventEntity
        {
            EventId = eventId,
            EventType = "Test",
            InsertedDate = DateTimeOffset.UtcNow
        };
        await _context.AuditEvents.AddAsync(auditEvent);

        var entity = new AuditIntegrityEntity
        {
            EventId = eventId,
            SequenceNumber = sequenceNumber,
            EventHash = eventHash,
            PreviousEventHash = previousHash,
            TrustedTimestamp = trustedTimestamp ?? DateTimeOffset.UtcNow,
            Checksum = "checksum",
            AlgorithmVersion = algorithmVersion
        };
        await _context.AuditIntegrity.AddAsync(entity);
        await _context.SaveChangesAsync();
    }

    #endregion
}
