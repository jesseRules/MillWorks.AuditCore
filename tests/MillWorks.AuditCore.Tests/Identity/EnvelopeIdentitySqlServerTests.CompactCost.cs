using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Sinks;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    [Test]
    public async Task CompactRawTransactionCost()
    {
        if (Environment.GetEnvironmentVariable("MW_FORENSICS_BASELINE") != "1")
            Assert.Ignore("Opt in to bounded raw transaction measurements.");

        var prefill = Environment.GetEnvironmentVariable("MW_FORENSICS_RAW_PREFILL") switch
        {
            null or "0" => 0,
            "4096" => 4096,
            _ => throw new InvalidOperationException("Expected 0 or 4096 existing receipts.")
        };
        var plans = Environment.GetEnvironmentVariable("MW_FORENSICS_RAW_PLANS") == "1";
        var large = Environment.GetEnvironmentVariable("MW_FORENSICS_RAW_LARGE") == "1";
        int[] sizes = large ? [32, 128, 129] : [1, 8];
        var rounds = large ? 3 : 12;
        var warmups = large ? 1 : 2;
        var marker = prefill == 0 ? "F107_RAW" : "F107_RAW4096";
        var random = new Random(107);
        Guid NextId()
        {
            var bytes = new byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }

        var text = new EnvelopeIdentitySqlServerTests(rcsi);
        var binary = new EnvelopeIdentitySqlServerTests(rcsi);
        try
        {
            async Task<OutboxStorage> Prepare(EnvelopeIdentitySqlServerTests fixture, bool compact)
            {
                await fixture.CreateEmptyAsync();
                await using var db = new AuditSourceDbContext(AuditSourceDbContext.SqlServerOptions(fixture._connection));
                var provision = new AuditSourceSchemaRepository(db);
                await provision.EnsureProvisionedAsync(default);
                await PrepareEmptyLinks(db, compact);
                await provision.VerifyAsync(default);
                if (large) await VerifySeekIndex(db);
                return await fixture.PlacementFor(db);
            }

            if (large)
            {
                await using var shared = Context();
                await VerifySeekIndex(shared);
            }
            var textPlacement = await Prepare(text, false);
            var binaryPlacement = await Prepare(binary, true);
            await using var left = text.RawConsumer();
            await using var right = binary.RawConsumer();
            await left.Database.OpenConnectionAsync();
            await right.Database.OpenConnectionAsync();

            async Task VerifyCount(int expected)
            {
                foreach (var db in new[] { left, right })
                    await db.Database.ExecuteSqlAsync($"""
                        IF (SELECT COUNT(*) FROM audit.AuditOutbox) <> {expected}
                           OR (SELECT COUNT(*) FROM audit.AuditEnvelopeIdentities) <> {expected}
                           OR (SELECT COUNT(*) FROM audit.AuditExecutionLinks WHERE TraceId IS NOT NULL
                               AND ServerSpanId IS NOT NULL AND TraceFlags=1) <> {expected}
                            THROW 51001, 'Unexpected benchmark rows', 1;
                        """);
            }

            // Paired 32-row batches, one origin per batch. Exclude setup from measurements.
            for (int batch = 0; batch < prefill / 32; batch++)
                await PublishPair(batch, 32, seed: true);
            await VerifyCount(prefill);
            random = new Random(107000);
            for (int round = -warmups; round < rounds; round++)
            foreach (int size in sizes)
                await PublishPair(round, size, seed: false);
            await VerifyCount(prefill + (warmups + rounds) * sizes.Sum());

            async Task PublishPair(int round, int size, bool seed)
            {
                var items = Enumerable.Range(0, size).Select(_ => Event() with
                {
                    EnvelopeId = NextId(), ExplicitEventId = NextId()
                }).ToArray();
                var id = items[0].EnvelopeId;
                var attempt = NextId();
                var source = new Producer(items[0].GovernanceIdentity!.TenantId,
                    AuditExecutionContext.TryCreate(id, attempt, "invoice.status",
                        $"00-{id:N}-{attempt.ToString("N")[..16]}-01")!);
                var first = ((round & 1) == 0) ^ rcsi;
                foreach (bool replay in seed ? new[] { false } : new[] { false, true })
                foreach (bool compact in new[] { first, !first })
                {
                    var db = compact ? right : left;
                    var connection = (SqlConnection)db.Database.GetDbConnection();
                    var accessor = new ConsumerDbContextAccessor();
                    using var bound = accessor.SetCurrent(db);
                    var sink = PublicationSink(accessor, compact ? binaryPlacement : textPlacement, source, compact);
                    if (seed)
                    {
                        await using var setup = await db.Database.BeginTransactionAsync();
                        await sink.PublishBatchAsync(items);
                        await setup.CommitAsync();
                        continue;
                    }
                    // Capture only single-command batches. The 129 case verifies the two-chunk transaction.
                    var inspect = plans && (large ? size <= 128 && round == rounds - 1 : size == 8 && round is 0 or 11);
                    var tag = $"{prefill} {rcsi} {round} {replay} {compact}";
                    if (large) tag += $" {size}";
                    if (inspect)
                    {
                        var startReads = await SessionReads(connection);
                        var probe = await SessionReads(connection) - startReads;
                        await InspectRawPlan(db, connection, () => sink.PublishBatchAsync(items), replay, tag, compact ^ rcsi, size);
                        TestContext.Progress.WriteLine($"F107_PROBE {tag} {probe}");
                    }
                    var before = await SessionReads(connection);
                    connection.StatisticsEnabled = true;
                    connection.ResetStatistics();
                    var start = Stopwatch.GetTimestamp();
                    await using (var tx = await db.Database.BeginTransactionAsync())
                    {
                        await sink.PublishBatchAsync(items);
                        await tx.CommitAsync();
                    }
                    var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    var trips = connection.RetrieveStatistics()["ServerRoundtrips"];
                    connection.StatisticsEnabled = false;
                    var reads = await SessionReads(connection) - before;
                    if (inspect) TestContext.Progress.WriteLine($"F107_SESSION {tag} {reads} {trips}");
                    if (large && round >= 0)
                    {
                        Assert.That(Convert.ToInt64(trips), Is.EqualTo(size > 128 ? 5 : 4));
                        TestContext.Progress.WriteLine(FormattableString.Invariant(
                            $"F107_LARGE {tag} {ms:F4} {trips} {reads}"));
                    }
                    if (!large && !plans && round >= 0) TestContext.Progress.WriteLine(FormattableString.Invariant(
                        $"{marker} {rcsi} {round} {size} {replay} {compact} {ms:F4} {trips} {reads}"));
                }
            }
        }
        finally
        {
            try { await binary.DropDisposableDatabase(); }
            finally { await text.DropDisposableDatabase(); }
        }

        static async Task VerifySeekIndex(DbContext db)
        {
            var count = await db.Database.SqlQueryRaw<int>("""
                SELECT COUNT(*) AS [Value] FROM sys.indexes i
                JOIN sys.index_columns k ON k.object_id=i.object_id AND k.index_id=i.index_id AND k.key_ordinal=1
                JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id
                WHERE i.object_id=OBJECT_ID(N'audit.AuditOutbox') AND i.type IN (1,2)
                  AND i.is_unique=1 AND i.has_filter=0 AND i.is_disabled=0 AND i.is_hypothetical=0
                  AND c.name=N'IdempotencyKey' AND c.is_nullable=0 AND c.system_type_id=TYPE_ID(N'uniqueidentifier')
                  AND NOT EXISTS (SELECT 1 FROM sys.index_columns x WHERE x.object_id=i.object_id
                      AND x.index_id=i.index_id AND x.key_ordinal>1)
                """).SingleAsync();
            Assert.That(count, Is.Positive, "Expected a usable unique outbox lookup index.");
        }

        static async Task<long> SessionReads(SqlConnection connection)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }
    }
}
