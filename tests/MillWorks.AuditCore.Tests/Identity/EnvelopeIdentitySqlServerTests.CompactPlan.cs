using System.Diagnostics;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Options;
using MillWorks.AuditCore.EntityFramework.Sinks;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    // The raw path bypasses EF interception. Observe only this fixture connection
    // while publishing one authorized batch. Never emit SQL, values or plan XML.
    private sealed class RawCapture(SqlConnection connection) :
        IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private IDisposable? _events;
        public List<bool> Hinted { get; } = [];
        public SqlCommand? Copy { get; private set; }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "SqlClientDiagnosticListener")
                _events = listener.Subscribe(this, name => name == SqlClientCommandBefore.Name);
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is SqlClientCommandBefore { Command: { } cmd }
                && ReferenceEquals(cmd.Connection, connection) && cmd.Parameters.Contains("@origins"))
            {
                Hinted.Add(cmd.CommandText.Contains("FORCESEEK", StringComparison.Ordinal)
                    && cmd.CommandText.Contains("FORCE ORDER", StringComparison.Ordinal));
                Copy?.Dispose();
                Copy = cmd.Clone();
            }
        }

        public void Stop() => _events?.Dispose();
        public void OnCompleted() { }
        public void OnError(Exception error) => throw error;
        public void Dispose()
        {
            _events?.Dispose();
            Copy?.Dispose();
        }
    }

    [TestCase(8, false)]
    [TestCase(8, true)]
    [TestCase(9, false)]
    [TestCase(129, false)]
    public async Task RawAccessPathUsesDistinctChunkSize(int count, bool alias)
    {
        var items = Enumerable.Range(0, count).Select(_ => Event()).ToList();
        if (alias) items.Add(items[0] with { EnvelopeId = Guid.NewGuid() });
        var origin = new Producer(items[0].GovernanceIdentity!.TenantId,
            AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.status", Parent)!);
        await using var db = RawConsumer();
        await using var tx = await db.Database.BeginTransactionAsync();
        var accessor = new ConsumerDbContextAccessor();
        using var binding = accessor.SetCurrent(db);
        var writer = new AuditOutboxWriter(accessor, Options.Create(new EntityFrameworkOptions()),
            NullLogger<AuditOutboxWriter>.Instance);
        var sink = new TransactionalOutboxSink(writer, NullLogger<TransactionalOutboxSink>.Instance,
            TestAuditWriteAuthorization.Instance, origin);
        using var capture = new RawCapture((SqlConnection)db.Database.GetDbConnection());
        using (DiagnosticListener.AllListeners.Subscribe(capture))
            await sink.PublishBatchAsync(items);
        capture.Stop();
        bool[] expected = count == 129 ? [false, true] : [count == 8];
        Assert.That(capture.Hinted, Is.EqualTo(expected));
        await tx.CommitAsync();
        await using var check = Context();
        Assert.That(await check.AuditOutbox.CountAsync(), Is.EqualTo(count));
    }

    // Compare the same guarded command with and without access hints. Keep the
    // original parameters and transaction locks. Neither execution commits.
    private static async Task ProfileRawCommand(DbContext db, SqlConnection connection, SqlCommand captured,
        bool replay, string tag, bool driven, int size)
    {
        await using var command = captured.Clone();
        var sql = command.CommandText;
        Assert.That(sql.Split(",FORCESEEK"), Has.Length.EqualTo(4));
        Assert.That(sql.Split("OPTION (FORCE ORDER)"), Has.Length.EqualTo(3));
        if (!driven) sql = sql.Replace(",FORCESEEK", "").Replace("OPTION (FORCE ORDER)", "");
        command.CommandText = """
            DECLARE @beforeReads bigint, @beforeCpu int, @beforeMs int;
            SELECT @beforeReads=logical_reads, @beforeCpu=cpu_time, @beforeMs=total_elapsed_time
            FROM sys.dm_exec_requests WHERE session_id=@@SPID;
            SET STATISTICS IO ON;
            """ + "\n" + sql + "\n" + """
            SET STATISTICS IO OFF;
            SELECT logical_reads-@beforeReads, cpu_time-@beforeCpu, total_elapsed_time-@beforeMs
            FROM sys.dm_exec_requests WHERE session_id=@@SPID;
            """;
        long pages = 0, lob = 0;
        void Observe(object sender, SqlInfoMessageEventArgs args)
        {
            foreach (System.Text.RegularExpressions.Match m in Regex.Matches(args.Message, @"(?<!lob )logical reads (\d+)"))
                pages += long.Parse(m.Groups[1].Value);
            foreach (System.Text.RegularExpressions.Match m in Regex.Matches(args.Message, @"lob logical reads (\d+)"))
                lob += long.Parse(m.Groups[1].Value);
        }

        await using var tx = await db.Database.BeginTransactionAsync();
        command.Transaction = (SqlTransaction)tx.GetDbTransaction();
        connection.InfoMessage += Observe;
        try
        {
            await using var reader = await command.ExecuteReaderAsync();
            Assert.That(await reader.ReadAsync(), Is.True);
            Assert.That(reader.GetInt32(0), Is.Zero);
            Assert.That(reader.GetInt32(2), Is.EqualTo(replay ? 0 : size));
            Assert.That(await reader.ReadAsync(), Is.False);
            Assert.That(await reader.NextResultAsync(), Is.True);
            Assert.That(await reader.ReadAsync(), Is.True);
            var reads = reader.GetInt64(0);
            var cpu = reader.GetInt32(1);
            var elapsed = reader.GetInt32(2);
            Assert.That(await reader.NextResultAsync(), Is.False);
            Assert.That(pages, Is.Positive);
            TestContext.Progress.WriteLine($"F107_PROFILE {tag} {driven} {reads} {cpu} {elapsed} {pages} {lob}");
        }
        finally
        {
            connection.InfoMessage -= Observe;
            await db.Database.ExecuteSqlRawAsync("SET STATISTICS IO OFF");
            await tx.RollbackAsync();
        }
    }

    private static async Task InspectRawPlan(DbContext db, SqlConnection connection, Func<Task> publish,
        bool replay, string tag, bool drivenFirst, int size)
    {
        using var capture = new RawCapture(connection);
        await using (var prepare = await db.Database.BeginTransactionAsync())
        {
            using (DiagnosticListener.AllListeners.Subscribe(capture))
                await publish();
            capture.Stop();
            await prepare.RollbackAsync();
        }
        var command = capture.Copy ?? throw new InvalidOperationException("Missing guarded raw batch.");
        if (size <= 8)
        {
            await ProfileRawCommand(db, connection, command, replay, tag, drivenFirst, size);
            await ProfileRawCommand(db, connection, command, replay, tag, !drivenFirst, size);
        }
        else
        {
            Assert.That(command.CommandText, Does.Not.Contain("FORCESEEK").And.Not.Contain("FORCE ORDER"));
        }
        await using var transaction = await db.Database.BeginTransactionAsync();
        command.Transaction = (SqlTransaction)transaction.GetDbTransaction();
        await db.Database.ExecuteSqlRawAsync("SET STATISTICS XML ON");
        var plans = 0;
        var accesses = 0;
        try
        {
            await using var reader = await command.ExecuteReaderAsync();
            var results = 0;
            do
            {
                Assert.That(await reader.ReadAsync(), Is.True);
                if (reader.FieldCount == 3)
                {
                    Assert.That(reader.GetInt32(0), Is.Zero);
                    Assert.That(reader.GetInt32(2), Is.EqualTo(replay ? 0 : size));
                    Assert.That(await reader.ReadAsync(), Is.False);
                    results++;
                    continue;
                }
                Assert.That(reader.FieldCount, Is.EqualTo(1));
                var xml = XDocument.Parse(reader.GetString(0));
                var ns = xml.Root!.Name.Namespace;
                foreach (var stmt in xml.Descendants(ns + "StmtSimple"))
                {
                    plans++;
                    foreach (var op in stmt.Descendants(ns + "RelOp"))
                    {
                        var obj = op.Elements().Elements(ns + "Object").FirstOrDefault();
                        var stats = op.Element(ns + "RunTimeInformation")?.Elements(ns + "RunTimeCountersPerThread").ToArray();
                        if (stats == null) continue;
                        long Sum(string key) => stats.Sum(x => (long?)x.Attribute(key) ?? 0);
                        var reads = Sum("ActualLogicalReads");
                        if (obj == null && reads == 0) continue;
                        var table = (string?)obj?.Attribute("Table") ?? "-";
                        var index = (string?)obj?.Attribute("Index") ?? "-";
                        var kind = ((string)op.Attribute("PhysicalOp")!).Replace(' ', '_');
                        if (table.StartsWith("[Audit", StringComparison.Ordinal)) accesses++;
                        TestContext.Progress.WriteLine($"F107_OP {tag} {plans} {kind} {table} {index} " +
                            $"{Sum("ActualExecutions")} {Sum("ActualRows")} {Sum("ActualRowsRead")} {reads}");
                    }
                }
            }
            while (await reader.NextResultAsync());
            Assert.That(results, Is.EqualTo(1));
            Assert.That(accesses, Is.Positive);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("SET STATISTICS XML OFF");
            await transaction.RollbackAsync();
        }
    }
}
