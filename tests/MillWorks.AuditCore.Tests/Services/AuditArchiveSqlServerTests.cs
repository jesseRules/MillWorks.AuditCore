using System.Security.Cryptography;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.Services.Interfaces;
using MillWorks.AuditCore.Services.TamperDetection;
using MillWorks.AuditCore.Tests.Helpers;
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

    [Test]
    public async Task SignedPrefixRoundTripsThroughAzuriteAndSurvivesAnotherAppend()
    {
        if (Environment.GetEnvironmentVariable("MILLWORKS_AZURITE_TESTS_ENABLED") != "1")
            Assert.Ignore("Requires an existing local Azurite on port 10000.");

        var tenant = Guid.NewGuid();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-1);
        var storage = new BlobServiceClient("UseDevelopmentStorage=true",
            new BlobClientOptions(BlobClientOptions.ServiceVersion.V2023_11_03));
        var container = storage.GetBlobContainerClient($"audit-fixture-{Guid.NewGuid():N}");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audit:Archive:ContainerName"] = container.Name
        }).Build();
        using var rsa = RSA.Create(2048);
        var key = RandomNumberGenerator.GetBytes(32);
        var options = new DbContextOptionsBuilder<AuditDbContext>().UseSqlServer(_connection).Options;
        TamperDetectionService Integrity(AuditDbContext context) => new(
            new AuditEventRepository(context), new AuditIntegrityRepository(context),
            Mock.Of<IAuditSecurityEventService>(), NullLogger<TamperDetectionService>.Instance,
            IntegrityTestCrypto.Hasher, IntegrityTestCrypto.CreateHmacSigner(key, "fixture-hmac"),
            IntegrityTestCrypto.CreateRsaSigner(rsa, "fixture-rsa"));
        AuditArchivalService Archive(AuditDbContext context) => new(
            new AuditEventRepository(context), new AuditIntegrityRepository(context),
            new ArchiveRecordRepository(context), NullLogger<AuditArchivalService>.Instance,
            config, Integrity(context), storage);

        async Task<Guid> Append(DateTimeOffset time)
        {
            await using var db = new AuditDbContext(options);
            var row = new AuditEventEntity
            {
                TenantId = tenant, EventType = "Archive.Fixture", InsertedDate = time,
                User = "fixture", UserId = Guid.NewGuid(), JsonData = "{}"
            };
            db.AuditEvents.Add(row);
            await db.SaveChangesAsync();
            await Integrity(db).CreateIntegrityRecordAsync(new AuditIntegrityDto
            {
                EventId = row.EventId, TenantId = tenant, InsertedDate = time,
                EventType = row.EventType, User = row.User, UserId = row.UserId, JsonData = row.JsonData
            });
            return row.EventId;
        }

        async Task Verify(int count)
        {
            await using var db = new AuditDbContext(options);
            var result = await Integrity(db).VerifyChainIntegrityAsync(AuditChainScope.ForTenant(tenant));
            Assert.That(result.EventsChecked, Is.EqualTo(count));
            Assert.That(result.IsValid, Is.True);
            Assert.That(result.ChainBroken, Is.False);
        }

        await using var writer = new AuditDbContext(options);
        await writer.Database.EnsureCreatedAsync();
        var previewer = Archive(writer);
        var empty = await previewer.PreviewAsync(DateTimeOffset.MinValue);
        Assert.That(empty.EventCount, Is.Zero);
        Assert.That(empty.CanAttempt, Is.False);
        var first = await Append(cutoff.AddDays(-1));
        await Append(cutoff);
        await Verify(2);
        await container.CreateAsync();
        try
        {
            var saved = await Archive(writer).ArchiveTenantEventsAsync(tenant, Guid.NewGuid(), cutoff);
            Assert.That(saved.Success, Is.True, saved.Message);
            Assert.That(saved.EventCount, Is.EqualTo(1));
            var receipt = await writer.ArchiveRecords.AsNoTracking().SingleAsync(r => r.ArchiveId == saved.ArchiveId);
            Assert.That(receipt.LastVerifiedAt, Is.Not.Null);
            Assert.That(receipt.Metadata, Does.Contain("blob_etag"));
            await Verify(1);
            await Append(cutoff.AddHours(1));
            await Verify(2);

            await using var reader = new AuditDbContext(options);
            var archive = Archive(reader);
            Assert.That(await archive.ValidateArchiveIntegrityAsync(saved.ArchiveId), Is.True);
            var restored = await archive.RestoreTenantEventsAsync(tenant, saved.ArchiveId);
            Assert.That(restored.Success, Is.True, restored.Message);
            Assert.That(restored.RestoredEventCount, Is.EqualTo(1));
            await Verify(3);
            var link = await reader.Set<AuditIntegrityEntity>().AsNoTracking().SingleAsync(i => i.EventId == first);
            Assert.That(link.HmacKeyId, Is.EqualTo("fixture-hmac"));
            Assert.That(link.DigitalSignatureKeyId, Is.EqualTo("fixture-rsa"));
            Assert.That(await Integrity(reader).VerifyIntegrityAsync(first), Is.True);
        }
        finally
        {
            await container.DeleteAsync();
        }
    }

    [Test]
    public async Task PreviewUsesStrictCutoffAndReportsDependenciesWithoutWrites()
    {
        await using var db = new AuditDbContext(new DbContextOptionsBuilder<AuditDbContext>()
            .UseSqlServer(_connection).Options);
        await db.Database.EnsureCreatedAsync();
        var cutoff = new DateTimeOffset(2001, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var tenant = Guid.NewGuid();
        var old = new AuditEventEntity { TenantId = tenant, InsertedDate = cutoff.AddDays(-1) };
        var tail = new AuditEventEntity { TenantId = tenant, InsertedDate = cutoff };
        db.AddRange(old, tail, new AuditIntegrityEntity
        {
            EventId = old.EventId, ChainId = tenant, SequenceNumber = 1, EventHash = "one", TrustedTimestamp = cutoff
        }, new AuditIntegrityEntity
        {
            EventId = tail.EventId, ChainId = tenant, SequenceNumber = 2, EventHash = "two",
            PreviousEventHash = "one", TrustedTimestamp = cutoff
        });
        await db.SaveChangesAsync();
        var service = new AuditArchivalService(new AuditEventRepository(db), new AuditIntegrityRepository(db),
            new ArchiveRecordRepository(db), NullLogger<AuditArchivalService>.Instance,
            new ConfigurationBuilder().Build());
        var before = await db.ArchiveRecords.CountAsync();
        var good = await service.PreviewAsync(cutoff);
        Assert.That(good.EventCount, Is.EqualTo(1));
        Assert.That(good.CanAttempt, Is.True);
        Assert.That((await service.PreviewAsync(cutoff.AddDays(1))).BlockedChains, Is.EqualTo(1));
        db.AddRange(new AuditIntegrityWorkItemEntity { EventId = old.EventId },
            new AuditSecurityEventEntity { RelatedAuditEventId = old.EventId, DetectedAt = cutoff, Message = "held" },
            new AuditEventEntity { TenantId = tenant, InsertedDate = old.InsertedDate });
        await db.SaveChangesAsync();
        var blocked = await service.PreviewAsync(cutoff);
        Assert.That(blocked.MissingLinks, Is.EqualTo(1));
        Assert.That(blocked.WorkReferences, Is.EqualTo(1));
        Assert.That(blocked.SecurityReferences, Is.EqualTo(1));
        Assert.That(blocked.CanAttempt, Is.False);
        Assert.That(await db.ArchiveRecords.CountAsync(), Is.EqualTo(before));
        Assert.That(await db.AuditEvents.CountAsync(e => e.TenantId == tenant), Is.EqualTo(3));
    }

    private sealed class LostAcknowledgement : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken ct = default)
        {
            if (!Armed) return Task.CompletedTask;
            Armed = false;
            throw new IOException("Simulated lost SQL commit acknowledgement");
        }
    }

    [TestCase("lost-commit")]
    [TestCase("restore")]
    [TestCase("work")]
    [TestCase("security")]
    [TestCase("pages")]
    [TestCase("head")]
    [TestCase("mutation")]
    [TestCase("digest")]
    [TestCase("readback")]
    public async Task ArchivePrefix(string scenario)
    {
        var acknowledgement = new LostAcknowledgement();
        await using var db = new AuditDbContext(new DbContextOptionsBuilder<AuditDbContext>()
            .AddInterceptors(acknowledgement)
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
                acknowledgement.Armed = scenario == "lost-commit";
                if (scenario == "readback") payload.WriteByte(1);
                return ArchiveBlobFixture.Uploaded();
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
        if (scenario is "readback" or "head" or "work" or "security" or "mutation")
        {
            Assert.That(result.Success, Is.False);
            Assert.That(await events.AnyAsync(e => e.EventId == old.EventId), Is.True);
            Assert.That(await links.CountAsync(i => i.ChainId == tenant), Is.EqualTo(2));
            Assert.That(result.Message, Does.Contain(scenario switch
            {
                "readback" => "Stored archive digest",
                "head" => "linked successor",
                "mutation" => "changed during upload",
                _ => "REFERENCE"
            }));
            return;
        }

        Assert.That(result.Success, Is.True, result.Message);
        if (scenario == "lost-commit")
        {
            Assert.That(result.Message, Does.Contain("confirmed after transaction error"));
            blob.Verify(x => x.DeleteIfExistsAsync(It.IsAny<DeleteSnapshotsOption>(),
                It.IsAny<BlobRequestConditions>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.That(await db.ArchiveRecords.CountAsync(x => x.ArchiveId == result.ArchiveId), Is.EqualTo(1));
        }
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
