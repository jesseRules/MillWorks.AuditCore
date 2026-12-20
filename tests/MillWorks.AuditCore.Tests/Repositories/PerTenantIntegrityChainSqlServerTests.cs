using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using MillWorks.AuditCore.Abstractions.Canonicalization;
using MillWorks.AuditCore.Abstractions.Dto;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Repositories;
using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;
using MillWorks.AuditCore.Services.TamperDetection.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.Services.Interfaces;
using MillWorks.AuditCore.Services.TamperDetection;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Repositories;

/// <summary>
/// Per-tenant integrity chains on real SQL Server, on the opt-in disposable server at port 1435 in a
/// catalog this fixture creates and drops: the ChainId migration applied over rows written by the
/// previous version (and reverted), independent per-chain append locks, serialized appends within one
/// chain, and concurrent mixed-tenant batches. Never the application server on 1433.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("SqlServer")]
public sealed class PerTenantIntegrityChainSqlServerTests
{
    private const string PreviousMigration = "20261217020657_CoverAuditIntegrityScanTimestamp";
    private const string ChainMigration = "20261219191559_AddAuditIntegrityChainId";
    private const string HmacKeyId = "per-tenant-chain-sqlserver-key";
    private static readonly byte[] HmacKey = "per-tenant-chain-sqlserver-hmac-key-0123456789"u8.ToArray();

    private readonly string _database = $"AuditCoreChains_{Guid.NewGuid():N}";
    private string _masterConnection = null!;
    private string _testConnection = null!;
    private bool _created;
    private int _retryLogCount;

    [OneTimeSetUp]
    public async Task CreateDatabaseAsync()
    {
        if (Environment.GetEnvironmentVariable("MILLWORKS_SQL_TESTS_ENABLED") != "1")
            Assert.Ignore("Enable isolated SQL fixtures with MILLWORKS_SQL_TESTS_ENABLED=1.");

        var builder = new SqlConnectionStringBuilder
        {
            DataSource = "127.0.0.1,1435",
            InitialCatalog = "master",
            UserID = "sa",
            Password = Environment.GetEnvironmentVariable("MILLWORKS_SQL_TEST_PASSWORD") ?? "Dev@12345678",
            TrustServerCertificate = true,
            ConnectTimeout = 5
        };
        _masterConnection = builder.ConnectionString;
        await ExecuteAsync(_masterConnection, $"CREATE DATABASE [{_database}];");
        _created = true;
        builder.InitialCatalog = _database;
        _testConnection = builder.ConnectionString;

        // Start every test from the released schema: all migrations, including the ChainId one.
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        TestContext.Out.WriteLine($"Fixture database: {_database}");
    }

    [OneTimeTearDown]
    public async Task DropOwnedDatabaseAsync()
    {
        if (!_created) return;
        SqlConnection.ClearAllPools();
        await ExecuteAsync(_masterConnection,
            $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}];");
        TestContext.Out.WriteLine($"Dropped owned fixture database {_database}.");
    }

    [SetUp]
    public async Task ClearRowsAsync()
    {
        _retryLogCount = 0;
        await ExecuteAsync(_testConnection, "DELETE FROM audit.AuditIntegrity; DELETE FROM audit.AuditEvents;");
    }

    [Test]
    public async Task RecordlessVerificationMatchesExactEventTypeEvenWithCaseInsensitiveCollation()
    {
        var tenant = Guid.NewGuid();
        var evt = (await SeedEventsAsync(tenant)).Single();
        await using var context = CreateContext();
        var service = CreateService(context);
        var target = new AuditEventIntegrityTarget(tenant, evt.EventId, null, null, evt.EventType);
        Assert.That(await service.VerifyAsync(target), Is.False);
        await AppendOnOwnConnectionAsync(evt);
        Assert.That(await service.VerifyAsync(target), Is.True);
        Assert.That(await service.VerifyAsync(target with { EventType = "chain.sqlserver.test" }), Is.Null);
        Assert.That(await service.VerifyAsync(target with { EventType = null }), Is.Null);
        Assert.That(await service.VerifyAsync(target with { TenantId = Guid.NewGuid() }), Is.Null);
    }

    [Test]
    public async Task Migration_PutsExistingRowsInSystemChain_AndDownRestoresPreviousShape()
    {
        var tenant = Guid.NewGuid();
        await using (var context = CreateContext())
        {
            await context.GetService<IMigrator>().MigrateAsync(PreviousMigration);
        }

        try
        {
            Assert.That(await ColumnExistsAsync("ChainId"), Is.False, "previous schema has no ChainId");

            // Rows as the previous version wrote them: one global chain, v3 signatures, with and without a tenant.
            var events = await SeedEventsAsync(tenant, null, tenant, null, tenant);
            string? previousHash = null;
            for (var i = 0; i < events.Count; i++)
            {
                previousHash = await InsertPreviousVersionIntegrityRowAsync(events[i], i + 1, previousHash);
            }

            await using (var context = CreateContext())
            {
                await context.GetService<IMigrator>().MigrateAsync(ChainMigration);
            }

            await using (var context = CreateContext())
            {
                var rows = await context.AuditIntegrity.AsNoTracking().OrderBy(static r => r.SequenceNumber).ToListAsync();
                var service = CreateService(context);
                var system = await service.VerifyChainIntegrityAsync(AuditChainScope.System);

                await Assert.MultipleAsync(async () =>
                {
                    Assert.That(rows, Has.Count.EqualTo(5), "row count unchanged");
                    Assert.That(rows.Select(static r => r.ChainId), Is.All.EqualTo(AuditChainScope.SystemChainId));
                    Assert.That(rows.Select(static r => r.SequenceNumber), Is.EqualTo(new long[] { 1, 2, 3, 4, 5 }));
                    Assert.That(rows.Select(static r => r.AlgorithmVersion), Is.All.EqualTo(3));

                    Assert.That(system.IsValid, Is.True, "rows written before the migration still verify");
                    Assert.That(system.EventsChecked, Is.EqualTo(5));
                    Assert.That(await service.VerifySequenceIntegrityAsync(AuditChainScope.System), Is.True);
                    Assert.That((await service.ListChainsAsync(null, 10)).Select(static c => c.ChainId),
                        Is.EqualTo(new[] { AuditChainScope.SystemChainId }));
                    Assert.That(await IndexColumnsAsync("IX_AuditIntegrity_ChainId_SequenceNumber"),
                        Is.EqualTo("ChainId,SequenceNumber|TrustedTimestamp|unique"));
                    Assert.That(await IndexColumnsAsync("IX_AuditIntegrity_SequenceNumber"), Is.Null);
                });

                // New writes after the migration start the tenant's own chain at 1; the system chain continues at 6.
                var newEvents = await SeedEventsAsync(tenant, null);
                await service.CreateIntegrityRecordAsync(ToDto(newEvents[0]));
                await service.CreateIntegrityRecordAsync(ToDto(newEvents[1]));
            }

            await using (var context = CreateContext())
            {
                var tenantRow = await context.AuditIntegrity.AsNoTracking().SingleAsync(r => r.ChainId == tenant);
                var systemHead = await new AuditIntegrityRepository(context).GetLatestBySequenceAsync(AuditChainScope.SystemChainId);
                var service = CreateService(context);

                await Assert.MultipleAsync(async () =>
                {
                    Assert.That(tenantRow.SequenceNumber, Is.EqualTo(1));
                    Assert.That(tenantRow.PreviousEventHash, Is.Null);
                    Assert.That(systemHead!.SequenceNumber, Is.EqualTo(6));
                    Assert.That(systemHead.PreviousEventHash, Is.EqualTo(previousHash));
                    Assert.That((await service.VerifyChainIntegrityAsync(AuditChainScope.System)).IsValid, Is.True);
                    Assert.That((await service.VerifyChainIntegrityAsync(AuditChainScope.ForTenant(tenant))).IsValid, Is.True);
                });
            }

            // Down, on a database that holds only rows from the previous version.
            await ExecuteAsync(_testConnection, "DELETE FROM audit.AuditIntegrity WHERE AlgorithmVersion > 3;");
            await using (var context = CreateContext())
            {
                await context.GetService<IMigrator>().MigrateAsync(PreviousMigration);
            }

            await Assert.MultipleAsync(async () =>
            {
                Assert.That(await ColumnExistsAsync("ChainId"), Is.False);
                Assert.That(await IndexColumnsAsync("IX_AuditIntegrity_SequenceNumber"),
                    Is.EqualTo("SequenceNumber|TrustedTimestamp|unique"));
                Assert.That(await IndexColumnsAsync("IX_AuditIntegrity_ChainId_SequenceNumber"), Is.Null);
                Assert.That(await ScalarAsync<int>("SELECT COUNT(*) FROM audit.AuditIntegrity;"), Is.EqualTo(5));
            });
        }
        finally
        {
            // Leave the catalog on the current schema for the other tests in this fixture.
            await ExecuteAsync(_testConnection, "DELETE FROM audit.AuditIntegrity; DELETE FROM audit.AuditEvents;");
            await using var context = CreateContext();
            await context.Database.MigrateAsync();
        }
    }

    [Test]
    public async Task AppendLock_IsPerChain_AnotherTenantDoesNotWait_SameTenantDoes()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var events = await SeedEventsAsync(tenantA, tenantB, null);

        // Hold tenant A's append lock in an open transaction, as a slow writer would.
        await using var holder = CreateContext();
        await using var holderTransaction = await holder.Database.BeginTransactionAsync();
        await new AuditIntegrityRepository(holder).AcquireAppendLockAsync(tenantA);

        var timer = Stopwatch.StartNew();
        await AppendOnOwnConnectionAsync(events[1]);
        await AppendOnOwnConnectionAsync(events[2]);
        var otherChainsElapsed = timer.Elapsed;

        var blocked = AppendOnOwnConnectionAsync(events[0]);
        var finishedWhileLocked = await Task.WhenAny(blocked, Task.Delay(TimeSpan.FromSeconds(2))) == blocked;

        await holderTransaction.CommitAsync();
        await blocked.WaitAsync(TimeSpan.FromSeconds(15));

        TestContext.Out.WriteLine($"Appends to two other chains while chain A was locked: {otherChainsElapsed.TotalMilliseconds:F0} ms");
        await using var verify = CreateContext();
        var rows = await verify.AuditIntegrity.AsNoTracking().ToListAsync();

        Assert.Multiple(() =>
        {
            Assert.That(otherChainsElapsed, Is.LessThan(TimeSpan.FromSeconds(5)),
                "tenant B and the system chain must not wait on tenant A's lock (its timeout is 30 s)");
            Assert.That(finishedWhileLocked, Is.False, "an append to tenant A must wait for tenant A's lock");
            Assert.That(rows, Has.Count.EqualTo(3));
            Assert.That(rows.Select(static r => r.SequenceNumber), Is.All.EqualTo(1));
            Assert.That(rows.Select(static r => r.ChainId),
                Is.EquivalentTo(new[] { tenantA, tenantB, AuditChainScope.SystemChainId }));
        });
    }

    [Test]
    public async Task ConcurrentAppends_SameChain_AreSerialized_AndOtherChainsStayContiguous()
    {
        const int perChain = 24;
        var chains = new Guid?[] { Guid.NewGuid(), Guid.NewGuid(), null };
        var events = await SeedEventsAsync(chains.SelectMany(static c => Enumerable.Repeat(c, perChain)).ToArray());

        await Parallel.ForEachAsync(events.OrderBy(static _ => Random.Shared.Next()),
            new ParallelOptions { MaxDegreeOfParallelism = 24 },
            async (auditEvent, _) => await AppendOnOwnConnectionAsync(auditEvent));

        await AssertEveryChainIsContiguousAndValidAsync(chains.Length, perChain);
        Assert.That(_retryLogCount, Is.Zero, "the per-chain applock must prevent duplicate-key and deadlock retries");
    }

    [Test]
    public async Task ConcurrentMixedTenantBatches_SharingChains_DoNotDeadlock()
    {
        const int batches = 16;
        const int perChainPerBatch = 3;
        var chains = new Guid?[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null };

        // Every batch touches every chain, in a different input order, so lock ordering is what prevents deadlock.
        var batchEvents = new List<List<AuditEventEntity>>();
        for (var b = 0; b < batches; b++)
        {
            var order = chains.SelectMany(static c => Enumerable.Repeat(c, perChainPerBatch))
                .OrderBy(static _ => Random.Shared.Next()).ToArray();
            batchEvents.Add(await SeedEventsAsync(order));
        }

        await Parallel.ForEachAsync(batchEvents, new ParallelOptions { MaxDegreeOfParallelism = batches },
            async (batch, ct) =>
            {
                await using var context = CreateContext();
                await CreateService(context).CreateIntegrityRecordBatchAsync(batch.Select(ToDto).ToList(), ct);
            });

        await AssertEveryChainIsContiguousAndValidAsync(chains.Length, batches * perChainPerBatch);
        Assert.That(_retryLogCount, Is.Zero, "fixed lock order must leave no deadlock for the retry loop to absorb");
    }

    [Test]
    public async Task ListChains_PagesInDatabaseOrder_WithoutSkippingOrRepeating()
    {
        var tenants = Enumerable.Range(0, 7).Select(static _ => (Guid?)Guid.NewGuid()).ToArray();
        foreach (var auditEvent in await SeedEventsAsync([null, .. tenants, tenants[0], null]))
        {
            await AppendOnOwnConnectionAsync(auditEvent);
        }

        await using var context = CreateContext();
        var service = CreateService(context);
        var listed = new List<AuditChainScope>();
        AuditChainScope? after = null;
        while (true)
        {
            var page = await service.ListChainsAsync(after, take: 3);
            listed.AddRange(page);
            if (page.Count < 3) break;
            after = page[^1];
        }

        Assert.Multiple(() =>
        {
            Assert.That(listed, Is.Unique);
            Assert.That(listed.Select(static c => c.ChainId),
                Is.EquivalentTo(tenants.Select(static t => t!.Value).Append(AuditChainScope.SystemChainId)));
        });
    }

    [Test]
    public async Task Rebuild_ReplacesRecordsFromTheOldLayout_WithOneValidChainPerTenant()
    {
        // 2,400 events sharing one timestamp, so paging depends on the database's own GUID order.
        const int perChain = 800;
        Guid tenantA = Guid.NewGuid();
        Guid tenantB = Guid.NewGuid();
        Guid?[] tenants = Enumerable.Range(0, perChain * 3)
            .Select(i => (i % 3) switch { 0 => tenantA, 1 => tenantB, _ => (Guid?)null }).ToArray();
        var events = await SeedEventsAsync(tenants);
        await using (var seed = CreateContext())
        {
            await seed.AuditEvents.ExecuteUpdateAsync(static setters => setters.SetProperty(
                static e => e.IntegrityStatus, MillWorks.AuditCore.Abstractions.Enums.IntegrityStatus.Completed));
            seed.AuditIntegrity.AddRange(events.Select(static (e, i) => new AuditIntegrityEntity
            {
                EventId = e.EventId,
                ChainId = AuditChainScope.SystemChainId,
                SequenceNumber = i + 1,
                EventHash = $"old-{i + 1}",
                PreviousEventHash = i == 0 ? null : $"old-{i}",
                HmacSignature = "old",
                Checksum = "old",
                TrustedTimestamp = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero),
                AlgorithmVersion = 3
            }));
            await seed.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddScoped(_ => CreateContext());
        services.AddScoped<IAuditEventRepository>(sp => new AuditEventRepository(sp.GetRequiredService<AuditDbContext>()));
        services.AddScoped<IAuditIntegrityRepository>(sp => new AuditIntegrityRepository(sp.GetRequiredService<AuditDbContext>()));
        services.AddScoped<ITamperDetectionService>(sp => CreateService(sp.GetRequiredService<AuditDbContext>()));
        await using var provider = services.BuildServiceProvider();
        var rebuild = new AuditIntegrityRebuildService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(
                new MillWorks.AuditCore.Services.Database.Options.SecurityOptions { EnableTamperDetection = true }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AuditIntegrityRebuildService>.Instance);

        var stopwatch = Stopwatch.StartNew();
        var result = await rebuild.RebuildLegacyChainsAsync(batchSize: 500);
        stopwatch.Stop();
        var again = await rebuild.RebuildLegacyChainsAsync(batchSize: 500);
        TestContext.Out.WriteLine(
            $"Rebuilt {result.EventsRechained} events in {stopwatch.ElapsedMilliseconds} ms (batch 500)");

        Assert.Multiple(() =>
        {
            Assert.That(result.LegacyRecordsRemoved, Is.EqualTo(perChain * 3));
            Assert.That(result.EventsRechained, Is.EqualTo(perChain * 3));
            Assert.That(result.ChainsWritten, Is.EqualTo(3));
            Assert.That(again.LegacyRecordsRemoved + again.EventsRechained, Is.Zero);
            Assert.That(_retryLogCount, Is.Zero);
        });
        await AssertEveryChainIsContiguousAndValidAsync(expectedChains: 3, expectedPerChain: perChain);
    }

    private async Task AssertEveryChainIsContiguousAndValidAsync(int expectedChains, int expectedPerChain)
    {
        await using var context = CreateContext();
        var service = CreateService(context);
        var scopes = await service.ListChainsAsync(null, 100);
        Assert.That(scopes, Has.Count.EqualTo(expectedChains));

        foreach (var scope in scopes)
        {
            var rows = await context.AuditIntegrity.AsNoTracking()
                .Where(r => r.ChainId == scope.ChainId).OrderBy(static r => r.SequenceNumber).ToListAsync();
            var result = await service.VerifyChainIntegrityAsync(scope);

            await Assert.MultipleAsync(async () =>
            {
                Assert.That(rows.Select(static r => r.SequenceNumber),
                    Is.EqualTo(Enumerable.Range(1, expectedPerChain).Select(static n => (long)n)), $"chain {scope}");
                Assert.That(rows[0].PreviousEventHash, Is.Null, $"chain {scope}");
                for (var i = 1; i < rows.Count; i++)
                    Assert.That(rows[i].PreviousEventHash, Is.EqualTo(rows[i - 1].EventHash), $"chain {scope} row {i + 1}");
                Assert.That(result.IsValid, Is.True, $"chain {scope}");
                Assert.That(result.EventsChecked, Is.EqualTo(expectedPerChain), $"chain {scope}");
                Assert.That(await service.VerifySequenceIntegrityAsync(scope), Is.True, $"chain {scope}");
            });
        }
    }

    private async Task AppendOnOwnConnectionAsync(AuditEventEntity auditEvent)
    {
        await using var context = CreateContext();
        await CreateService(context).CreateIntegrityRecordAsync(ToDto(auditEvent));
    }

    private AuditDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AuditDbContext>()
            .UseSqlServer(_testConnection, static sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "audit"))
            .Options);

    private TamperDetectionService CreateService(AuditDbContext context) =>
        new(
            new AuditEventRepository(context),
            new AuditIntegrityRepository(context),
            new Mock<IAuditSecurityEventService>().Object,
            new RetryCountingLogger(() => Interlocked.Increment(ref _retryLogCount)),
            IntegrityTestCrypto.Hasher,
            IntegrityTestCrypto.CreateHmacSigner(HmacKey, HmacKeyId));

    private async Task<List<AuditEventEntity>> SeedEventsAsync(params Guid?[] tenantIds)
    {
        // One whole-millisecond timestamp so the hash input survives the datetimeoffset round trip.
        var insertedDate = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var events = tenantIds.Select(tenantId => new AuditEventEntity
        {
            EventId = Guid.NewGuid(),
            EventType = "Chain.SqlServer.Test",
            User = "chain-test",
            UserId = Guid.NewGuid(),
            TenantId = tenantId,
            JsonData = """{"action":"test"}""",
            InsertedDate = insertedDate
        }).ToList();

        await using var context = CreateContext();
        context.AuditEvents.AddRange(events);
        await context.SaveChangesAsync();
        return events;
    }

    private static AuditIntegrityDto ToDto(AuditEventEntity e) => new()
    {
        EventId = e.EventId,
        InsertedDate = e.InsertedDate,
        JsonData = e.JsonData,
        EventType = e.EventType,
        User = e.User,
        UserId = e.UserId,
        TenantId = e.TenantId
    };

    /// <summary>
    /// Writes an integrity row exactly as the version before chain binding did (algorithm version 3,
    /// no ChainId column), computing the hashes independently of the service. Returns the event hash.
    /// </summary>
    private async Task<string> InsertPreviousVersionIntegrityRowAsync(AuditEventEntity e, long sequence, string? previousHash)
    {
        string eventHash;
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(string.Join('|', e.EventId.ToString(), e.EventType ?? string.Empty,
                e.User ?? string.Empty, AuditCanonicalizer.NormalizeDate(e.InsertedDate), AuditCanonicalizer.Canonicalize(e.JsonData))));
            eventHash = Convert.ToBase64String(hash.GetHashAndReset());
        }

        var timestamp = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero).AddSeconds(sequence);
        var checksum = Convert.ToBase64String(SHA256.HashData(LengthPrefixed(
            e.EventId.ToString(), e.EventType ?? string.Empty, e.UserId?.ToString() ?? string.Empty)));
        var hmac = Convert.ToBase64String(HMACSHA256.HashData(HmacKey, LengthPrefixed(
            eventHash, previousHash ?? string.Empty, sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            AuditCanonicalizer.NormalizeDate(timestamp))));

        await using var connection = new SqlConnection(_testConnection);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO audit.AuditIntegrity (Id, EventId, EventHash, PreviousEventHash, TrustedTimestamp, SequenceNumber,
                HmacSignature, HmacKeyId, Checksum, AlgorithmVersion, CreatedAt, CreatedById)
            VALUES (@id, @eventId, @eventHash, @previousHash, @timestamp, @sequence, @hmac, @hmacKeyId, @checksum, 3, @timestamp, @createdBy);
            """;
        command.Parameters.AddWithValue("@id", Guid.NewGuid());
        command.Parameters.AddWithValue("@eventId", e.EventId);
        command.Parameters.AddWithValue("@eventHash", eventHash);
        command.Parameters.AddWithValue("@previousHash", (object?)previousHash ?? DBNull.Value);
        command.Parameters.AddWithValue("@timestamp", timestamp);
        command.Parameters.AddWithValue("@sequence", sequence);
        command.Parameters.AddWithValue("@hmac", hmac);
        command.Parameters.AddWithValue("@hmacKeyId", HmacKeyId);
        command.Parameters.AddWithValue("@checksum", checksum);
        command.Parameters.AddWithValue("@createdBy", Guid.Empty);
        await command.ExecuteNonQueryAsync();
        return eventHash;
    }

    private static byte[] LengthPrefixed(params string[] values)
    {
        using var stream = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var value in values)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            stream.Write(length);
            stream.Write(bytes);
        }

        return stream.ToArray();
    }

    private async Task<bool> ColumnExistsAsync(string column) =>
        await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('audit.AuditIntegrity') AND name = '{column}';") == 1;

    /// <summary>Key columns, included columns and uniqueness of an index, or null when it does not exist.</summary>
    private async Task<string?> IndexColumnsAsync(string index) =>
        await ScalarAsync<string?>($"""
            SELECT STRING_AGG(CASE WHEN ic.is_included_column = 0 THEN c.name END, ',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                   + '|' + ISNULL(STRING_AGG(CASE WHEN ic.is_included_column = 1 THEN c.name END, ','), '')
                   + '|' + CASE WHEN MAX(CAST(i.is_unique AS int)) = 1 THEN 'unique' ELSE 'not-unique' END
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID('audit.AuditIntegrity') AND i.name = '{index}';
            """);

    private async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var connection = new SqlConnection(_testConnection);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class RetryCountingLogger(Action onRetry) : ILogger<TamperDetectionService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("Retryable write conflict", StringComparison.Ordinal)) onRetry();
        }
    }
}
