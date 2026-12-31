using System.Diagnostics;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    // The raw path bypasses EF interception. Observe only this fixture connection
    // while publishing one authorized batch. Never emit SQL, values or plan XML.
    private sealed class RawCapture(SqlConnection connection) :
        IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private IDisposable? _events;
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
                Copy = cmd.Clone();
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

    private static async Task InspectRawPlan(DbContext db, SqlConnection connection, Func<Task> publish,
        bool replay, string tag)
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
                    Assert.That(reader.GetInt32(2), Is.EqualTo(replay ? 0 : 8));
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
