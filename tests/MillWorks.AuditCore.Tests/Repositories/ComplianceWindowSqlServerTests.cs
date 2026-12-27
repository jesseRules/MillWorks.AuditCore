using MillWorks.AuditCore.EntityFramework.Repositories.Interfaces;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Repositories;

namespace MillWorks.AuditCore.Tests.Repositories;

/// <summary>Measures isolated compliance windows on an owned catalog on the existing test endpoint.</summary>
[TestFixture]
[NonParallelizable]
[Category("SqlServer")]
public sealed class ComplianceWindowSqlServerTests
{
    private readonly string _database = $"AuditCompliance_{Guid.NewGuid():N}";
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

    [Test]
    public async Task ScheduledAndRestartWindows_ReadOneProjectionPerTenant()
    {
        await using var connection = new SqlConnection(_connection);
        await connection.OpenAsync();
        await using var db = new AuditDbContext(new DbContextOptionsBuilder<AuditDbContext>()
            .UseSqlServer(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("""
            WITH digit(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS d(n)),
            numbers AS (SELECT TOP (42523) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n
                FROM digit a CROSS JOIN digit b CROSS JOIN digit c CROSS JOIN digit d CROSS JOIN digit e)
            INSERT audit.AuditEvents(Id, CreatedAt, CreatedById, IsDeleted, EventId, TenantId, InsertedDate, EventType, [User], JsonData)
            SELECT NEWID(), SYSDATETIMEOFFSET(), NEWID(), 0, NEWID(), CASE WHEN n <= 12 THEN CONVERT(uniqueidentifier,
                CONCAT('00000000-0000-0000-0000-00000000000', 1+(n-1)%7)) END,
                '2026-12-18T12:00:00Z', CASE WHEN n <= 12 THEN 'prefixuserUpdateSecurityDelete' ELSE 'Http.GET' END,
                'fixture', REPLICATE('x',256) FROM numbers;
            """);
        var repo = new AuditEventRepository(db);
        var end = new DateTimeOffset(2026, 12, 18, 13, 0, 0, TimeSpan.Zero);
        async Task<(long Executions, long Reads, long Cpu, long Elapsed)> Snapshot()
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT SUM(q.execution_count), SUM(q.total_logical_reads),
                       SUM(q.total_worker_time), SUM(q.total_elapsed_time)
                FROM sys.dm_exec_query_stats q
                CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) t
                CROSS APPLY sys.dm_exec_plan_attributes(q.plan_handle) a
                WHERE a.attribute = 'dbid' AND CONVERT(int,a.value) = DB_ID()
                  AND t.text LIKE '%AuditCore scoped compliance evidence%'
                  AND t.text NOT LIKE '%dm_exec_query_stats%';
                """;
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            return reader.IsDBNull(0) ? default :
                (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }

        var before = await Snapshot();
        foreach (var pass in new[] { "scheduled", "restart replay" })
        {
            var watch = Stopwatch.StartNew();
            var count = 0;
            for (int i = 1; i <= 7; i++)
            {
                var tenant = Guid.Parse($"00000000-0000-0000-0000-00000000000{i}");
                var evidence = await repo.ReadComplianceAsync(ComplianceScope.Tenant(tenant),
                    end.AddDays(-1), end, null, CancellationToken.None);
                Assert.That(evidence.Events.All(e => e.TenantId == tenant), Is.True);
                Assert.That(evidence.Users, Is.EqualTo(evidence.Events.Count));
                Assert.That(evidence.Unprotected, Is.EqualTo(evidence.Events.Count));
                count += evidence.Events.Count;
            }
            watch.Stop();
            Assert.That(count, Is.EqualTo(12));
            var after = await Snapshot();
            Assert.That(after.Executions - before.Executions, Is.EqualTo(7), "Missing SQL coverage or unexpected statement count");
            TestContext.Out.WriteLine($"{pass} reads={after.Reads - before.Reads} SQL CPU={after.Cpu - before.Cpu}us SQL elapsed={after.Elapsed - before.Elapsed}us wall={watch.ElapsedMilliseconds}ms statements={after.Executions - before.Executions}");
            before = after;
        }
        var platform = await repo.ReadComplianceAsync(ComplianceScope.Unattributed,
            end.AddDays(-1), end, null, CancellationToken.None);
        Assert.That(platform.Events, Has.Count.EqualTo(ComplianceEvidence.RowLimit));
        Assert.That(platform.IsTruncated, Is.True);
        Assert.That(platform.TotalEvents, Is.EqualTo(42511));
        Assert.That(platform.Unprotected, Is.EqualTo(42511));
        Assert.That(platform.Events.All(e => e.TenantId is null && e.JsonData is null), Is.True);
        Assert.That(platform.Users, Is.Zero);

        await db.Database.ExecuteSqlRawAsync("""
            UPDATE TOP (10000) audit.AuditEvents SET EventType = 'UserUpdate'
            WHERE TenantId IS NULL;
            """);
        var exact = await repo.ReadComplianceAsync(ComplianceScope.Unattributed,
            end.AddDays(-1), end, ["userupdate"], CancellationToken.None);
        Assert.That(exact.Events, Has.Count.EqualTo(ComplianceEvidence.RowLimit));
        Assert.That(exact.IsTruncated, Is.False);
        Assert.That(exact.Users, Is.EqualTo(10000));
        Assert.That(exact.Updates, Is.EqualTo(10000));
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE TOP (1) audit.AuditEvents SET EventType = 'UserUpdate'
            WHERE TenantId IS NULL AND EventType = 'Http.GET';
            """);
        var over = await repo.ReadComplianceAsync(ComplianceScope.Unattributed,
            end.AddDays(-1), end, ["userupdate"], CancellationToken.None);
        Assert.That(over.Events, Has.Count.EqualTo(ComplianceEvidence.RowLimit));
        Assert.That(over.IsTruncated, Is.True);
        Assert.That(over.Users, Is.EqualTo(10001));
        Assert.That(over.Updates, Is.EqualTo(10001));
        Assert.That(over.TotalEvents, Is.EqualTo(10001));

        // Mixed integrity coverage must count the entire window, including events beyond the detail cap.
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE TOP (1000) audit.AuditEvents SET AdditionalData = REPLICATE(CONVERT(nvarchar(max),'x'),5000)
            WHERE TenantId IS NULL;
            INSERT audit.AuditIntegrity(Id, CreatedAt, CreatedById, EventId, ChainId, SequenceNumber,
                TrustedTimestamp, EventHash, Checksum, AlgorithmVersion, Parameters)
            SELECT NEWID(), SYSDATETIMEOFFSET(), NEWID(), EventId, CONVERT(uniqueidentifier,0x00000000000000000000000000000000),
                40000 + ROW_NUMBER() OVER (ORDER BY EventId), InsertedDate, 'fixture', 'fixture', 4, REPLICATE('x',1500)
            FROM audit.AuditEvents WHERE TenantId IS NULL AND AdditionalData IS NOT NULL;
            """);
        before = await Snapshot();
        var mixed = await repo.ReadComplianceAsync(ComplianceScope.Unattributed,
            end.AddDays(-1), end, null, CancellationToken.None);
        var mixedStats = await Snapshot();
        Assert.That(mixed.TotalEvents, Is.EqualTo(42511));
        Assert.That(mixed.Unprotected, Is.EqualTo(41511));
        TestContext.Out.WriteLine($"Mixed window reads={mixedStats.Reads - before.Reads}");

        var integrity = new AuditIntegrityRepository(db);
        // Prepend expired links after measuring compliance so its fixture stays unchanged.
        await db.Database.ExecuteSqlRawAsync("""
            INSERT audit.AuditIntegrity(Id, CreatedAt, CreatedById, EventId, ChainId, SequenceNumber,
                TrustedTimestamp, EventHash, PreviousEventHash, Checksum, AlgorithmVersion)
            SELECT TOP (40000) NEWID(), SYSDATETIMEOFFSET(), NEWID(), EventId,
                CONVERT(uniqueidentifier,0x00000000000000000000000000000000),
                ROW_NUMBER() OVER (ORDER BY EventId), DATEADD(day,-7,InsertedDate),
                REPLICATE('a',44), REPLICATE('b',44), REPLICATE('c',44), 4
            FROM audit.AuditEvents WHERE TenantId IS NULL AND AdditionalData IS NULL ORDER BY EventId;
            """);
        var window = await integrity.GetVerificationWindowAsync(Guid.Empty, end.AddDays(-1), end);
        Assert.That(window, Is.EqualTo((1000, 40001L)));
        connection.StatisticsEnabled = true;
        connection.ResetStatistics();
        var page = await integrity.GetVerificationPageAsync(Guid.Empty, end.AddDays(-1), end,
            window.FirstSequence - 1, 1000, CancellationToken.None);
        TestContext.Out.WriteLine($"Page bytes={connection.RetrieveStatistics()["BytesReceived"]}");
        connection.StatisticsEnabled = false;
        // Read the plan for this owned database only. The 1,000 event seeks remain,
        // while wide Parameters should never require fetching the integrity base rows.
        await using (var stats = connection.CreateCommand())
        {
            stats.CommandText = """
                SELECT TOP (1) q.last_logical_reads, CONVERT(nvarchar(max), p.query_plan)
                FROM sys.dm_exec_query_stats q
                CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) t
                CROSS APPLY sys.dm_exec_query_plan(q.plan_handle) p
                WHERE p.dbid = DB_ID() AND t.text LIKE '%[[]AuditIntegrity] AS%LEFT JOIN%[[]AuditEvents]%'
                  AND t.text LIKE '%afterSequenceNumber%' AND t.text NOT LIKE '%dm_exec_query_stats%'
                ORDER BY q.last_execution_time DESC
                """;
            await using var reader = await stats.ExecuteReaderAsync();
            Assert.That(await reader.ReadAsync(), Is.True);
            var reads = reader.GetInt64(0);
            TestContext.Out.WriteLine($"Verification reads={reads}");
            Assert.That(reader.GetString(1), Does.Contain("IX_AuditIntegrity_Verification"));
            // Allow headroom over ~3,200 measured reads for 1,000 in-row events.
            Assert.That(reads, Is.InRange(1L, 5000L));
        }
        Assert.That(page.All(i => i.Parameters is null), Is.True);
        Assert.That(page, Has.Count.EqualTo(1000));
        Assert.That(page.All(i => i.AuditEvent?.JsonData?.Length == 256 && i.AuditEvent.EventId == i.EventId), Is.True);

        Assert.That(page.All(i => i.AuditEvent!.AdditionalData is null), Is.True);

        // An exclusive table lock holds the actual SQL command until the caller cancels.
        await using var blocker = new SqlConnection(_connection);
        await blocker.OpenAsync();
        await using var tx = (SqlTransaction)await blocker.BeginTransactionAsync();
        await using var command = blocker.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT COUNT(*) FROM audit.AuditEvents WITH (TABLOCKX, HOLDLOCK)";
        await command.ExecuteScalarAsync();
        using var cancel = new CancellationTokenSource();
        var pending = repo.ReadComplianceAsync(ComplianceScope.Unattributed,
            end.AddDays(-1), end, null, cancel.Token);
        await Task.Delay(150);
        Assert.That(pending.IsCompleted, Is.False);
        await cancel.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await tx.RollbackAsync();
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
}
