using Azure;
using MillWorks.AuditCore.Services.TamperDetection.Interfaces;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Core;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Repositories;

namespace MillWorks.AuditCore.Tests.Services;

[TestFixture, NonParallelizable]
public sealed class AuditArchiveSqlServerTests
{
    private readonly string _database = $"AuditArchive_{Guid.NewGuid():N}";
    private string _master = null!;
    private string _connection = null!;
    private bool _created;

    [OneTimeSetUp]
    public async Task CreateOwnedDatabase()
    {
        if (Environment.GetEnvironmentVariable("MILLWORKS_SQL_TESTS_ENABLED") != "1")
            Assert.Ignore("Enable isolated SQL fixtures with MILLWORKS_SQL_TESTS_ENABLED=1.");
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = "127.0.0.1,1435", InitialCatalog = "master", UserID = "sa",
            Password = Environment.GetEnvironmentVariable("MILLWORKS_SQL_TEST_PASSWORD") ?? "Dev@12345678",
            TrustServerCertificate = true, ConnectTimeout = 5, Pooling = false
        };
        _master = builder.ConnectionString;
        await Execute(_master, $"CREATE DATABASE [{_database}];");
        _created = true;
        builder.InitialCatalog = _database;
        _connection = builder.ConnectionString;
    }

    [OneTimeTearDown]
    public async Task DropOwnedDatabase()
    {
        if (!_created) return;
        await Execute(_master, $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}];");
        TestContext.Out.WriteLine($"Dropped owned fixture {_database}.");
    }

    private static async Task Execute(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync();
    }

    [TestCase("restore")]
    [TestCase("work")]
    [TestCase("security")]
    [TestCase("pages")]
    [TestCase("head")]
    [TestCase("mutation")]
    [TestCase("digest")]
    public async Task ArchivePrefix(string scenario)
    {
        await using var db = new AuditDbContext(new DbContextOptionsBuilder<AuditDbContext>()
            .UseSqlServer(_connection).Options);
        await db.Database.EnsureCreatedAsync();
        var tenant = Guid.NewGuid();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-10);
        var old = new AuditEventEntity { TenantId = tenant, InsertedDate = cutoff.AddDays(-1), EventType = "old" };
        var tail = new AuditEventEntity { TenantId = tenant, InsertedDate = cutoff, EventType = "tail" };
        var other = new AuditEventEntity { TenantId = Guid.NewGuid(), InsertedDate = old.InsertedDate };
        var link = new AuditIntegrityEntity
        {
            EventId = old.EventId, ChainId = tenant, SequenceNumber = 1, TrustedTimestamp = cutoff,
            EventHash = "first", Checksum = "check", HmacKeyId = "h1", DigitalSignatureKeyId = "d1",
            HmacSignature = "mac", DigitalSignature = "signature", AlgorithmVersion = 4
        };
        db.AddRange(old, tail, other, link, new AuditIntegrityEntity
        {
            EventId = tail.EventId, ChainId = tenant, SequenceNumber = 2, TrustedTimestamp = cutoff,
            EventHash = "second", PreviousEventHash = "first", Checksum = "check"
        });
        if (scenario == "pages")
            db.AddRange(Enumerable.Range(0, 500).Select(_ => new AuditEventEntity
                { TenantId = tenant, InsertedDate = old.InsertedDate, EventType = "equal date" }));
        if (scenario == "security")
            db.Add(new AuditSecurityEventEntity
                { RelatedAuditEventId = old.EventId, TenantId = tenant, DetectedAt = cutoff, Message = "held" });
        if (scenario == "work") db.Add(new AuditIntegrityWorkItemEntity { EventId = old.EventId });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var storage = new Mock<BlobServiceClient>();
        var container = new Mock<BlobContainerClient>();
        var blob = new Mock<BlobClient>();
        storage.Setup(x => x.GetBlobContainerClient(It.IsAny<string>())).Returns(container.Object);
        container.Setup(x => x.GetBlobClient(It.IsAny<string>())).Returns(blob.Object);
        using var payload = new MemoryStream();
        blob.Setup(x => x.UploadAsync(It.IsAny<Stream>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(async (Stream stream, bool _, CancellationToken ct) =>
            {
                await stream.CopyToAsync(payload, ct);
                if (scenario == "mutation")
                    await db.Set<AuditEventEntity>().Where(e => e.EventId == old.EventId)
                        .ExecuteUpdateAsync(s => s.SetProperty(e => e.EventType, "changed"), ct);
                return null! as Response<BlobContentInfo>;
            });
        blob.Setup(x => x.ExistsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Response.FromValue(true, null!));
        blob.Setup(x => x.OpenReadAsync(It.IsAny<BlobOpenReadOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(payload.ToArray()));
        // A same-connection read on a connection without MARS detects leaked archive readers.
        var verifier = new Mock<ITamperDetectionService>();
        verifier.Setup(x => x.VerifyIntegrityAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) =>
                db.Set<AuditEventEntity>().AnyAsync(e => e.EventId == id, ct));
        var service = new AuditArchivalService(new AuditEventRepository(db), new AuditIntegrityRepository(db),
            new ArchiveRecordRepository(db), NullLogger<AuditArchivalService>.Instance,
            new ConfigurationBuilder().Build(), verifier.Object, blobServiceClient: storage.Object);
        var result = await service.ArchiveTenantEventsAsync(tenant, Guid.NewGuid(),
            scenario == "head" ? cutoff.AddDays(1) : cutoff);
        db.ChangeTracker.Clear();
        var events = db.Set<AuditEventEntity>().AsNoTracking();
        var links = db.Set<AuditIntegrityEntity>().AsNoTracking();
        Assert.That(await events.AnyAsync(e => e.EventId == other.EventId), Is.True);
        Assert.That(await events.AnyAsync(e => e.EventId == tail.EventId), Is.True);
        verifier.Verify(x => x.VerifyIntegrityAsync(old.EventId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.That(payload.Length, Is.Positive, result.Message);
        if (scenario is "head" or "work" or "security" or "mutation")
        {
            Assert.That(result.Success, Is.False);
            Assert.That(await events.AnyAsync(e => e.EventId == old.EventId), Is.True);
            Assert.That(await links.CountAsync(i => i.ChainId == tenant), Is.EqualTo(2));
            Assert.That(result.Message, Does.Contain(scenario switch
            {
                "head" => "linked successor",
                "mutation" => "changed during upload",
                _ => "REFERENCE"
            }));
            return;
        }

        Assert.That(result.Success, Is.True, result.Message);
        Assert.That(result.EventCount, Is.EqualTo(scenario == "pages" ? 501 : 1));
        Assert.That(await events.CountAsync(e => e.TenantId == tenant && e.InsertedDate < cutoff), Is.Zero);
        Assert.That(await links.CountAsync(i => i.ChainId == tenant), Is.EqualTo(1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await service.RestoreTenantEventsAsync(Guid.NewGuid(), result.ArchiveId));
        if (scenario == "digest") payload.WriteByte(1);
        var restored = await service.RestoreTenantEventsAsync(tenant, result.ArchiveId);
        db.ChangeTracker.Clear();
        Assert.That(restored.Success, Is.EqualTo(scenario != "digest"), restored.Message);
        if (scenario == "digest") Assert.That(restored.Message, Is.EqualTo("Archive integrity check failed"));
        if (restored.Success)
        {
            var replay = await service.RestoreTenantEventsAsync(tenant, result.ArchiveId);
            Assert.That(replay.Success, Is.False);
            Assert.That(db.ChangeTracker.HasChanges(), Is.False);
            Assert.That(await events.CountAsync(e => e.TenantId == tenant && e.InsertedDate < cutoff),
                Is.EqualTo(result.EventCount));
        }
        Assert.That(await events.AnyAsync(e => e.Id == old.Id), Is.EqualTo(restored.Success));
        Assert.That(await links.AnyAsync(i => i.Id == link.Id && i.HmacKeyId == "h1" &&
            i.DigitalSignatureKeyId == "d1" && i.EventHash == "first"), Is.EqualTo(restored.Success));
    }
}
