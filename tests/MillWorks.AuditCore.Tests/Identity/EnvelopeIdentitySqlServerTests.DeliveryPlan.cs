using System.Data.Common;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.EntityFramework.Data;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    // Capture only the single EF read under test. Replay with original parameter metadata
    // on the disposable database. Never log credentials, parameter values, SQL or plan XML.
    private sealed class EvidenceReadProbe : DbCommandInterceptor
    {
        public SqlCommand? Replay { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Assert.That(Replay, Is.Null);
            Assert.That(command.CommandText.TrimStart(), Does.StartWith("SELECT"));
            Replay = ((SqlCommand)command).Clone();
            return ValueTask.FromResult(result);
        }
    }

    [Test]
    public async Task OutboxFailureSummaryReadPlan()
    {
        // Shared and separate stores use the same custody mapping. Use the shared
        // fixture for plan capture and the guarded split fixture for round trips.
        var batch = Enumerable.Range(0, 128).Select(_ => Event()).ToArray();
        var tenant = batch[0].GovernanceIdentity!.TenantId;
        await Outbox(false, batch);
        await using var services = new ServiceCollection().AddDbContext<AuditDbContext>(o => o.UseSqlServer(_connection))
            .BuildServiceProvider();
        var state = new OutboxStateStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var claims = (await state.ClaimAsync(Guid.NewGuid(), 128, TimeSpan.FromMinutes(2), default)).Claims;
        var cycle = Guid.NewGuid();
        var changes = claims.Select(x => new OutboxChange(x.Id, x.Token, AuditOutboxStatus.Failed)).ToArray();
        Assert.That((await state.ApplyAsync(cycle, changes, default)).Applied, Has.Length.EqualTo(128));
        foreach (var scope in new Guid?[] { tenant, Guid.NewGuid(), null })
        {
            var probe = new EvidenceReadProbe();
            await using var db = Context(probe);
            var summary = await new OutboxFailureRepository(db).InspectAsync(claims[0].Id, scope, default);
            if (scope == tenant)
            {
                Assert.That(summary!.FailureCycleId, Is.EqualTo(cycle));
                Assert.That(summary.PendingProjections, Is.EqualTo(1));
                Assert.That(summary.DeliveredProjections, Is.Zero);
            }
            else Assert.That(summary, Is.Null);

            await using var command = probe.Replay!;
            Assert.That(command.CommandText, Does.Not.Contain("EnvelopeJson"));
            await using var connection = new SqlConnection(_connection);
            await connection.OpenAsync();
            command.Connection = connection;
            var messages = new List<string>();
            connection.InfoMessage += (_, e) => messages.Add(e.Message);
            command.CommandText = """
                DECLARE @reads bigint = (SELECT logical_reads FROM sys.dm_exec_requests WHERE session_id=@@SPID);
                SET STATISTICS IO ON;
                SET STATISTICS XML ON;
                """ + command.CommandText + """
                ;
                SET STATISTICS XML OFF;
                SET STATISTICS IO OFF;
                SELECT logical_reads - @reads FROM sys.dm_exec_requests WHERE session_id=@@SPID;
                """;
            await using var reader = await command.ExecuteReaderAsync();
            var returned = 0;
            while (await reader.ReadAsync()) returned++;
            Assert.That(returned, Is.EqualTo(scope == tenant ? 1 : 0));
            Assert.That(await reader.NextResultAsync(), Is.True);
            Assert.That(await reader.ReadAsync(), Is.True);
            var plan = XDocument.Parse(reader.GetString(0));
            var ns = plan.Root!.Name.Namespace;
            var timing = plan.Descendants(ns + "QueryTimeStats").Single();
            var operators = plan.Descendants(ns + "RelOp").ToArray();
            var reads = plan.Descendants(ns + "RunTimeCountersPerThread")
                .Sum(x => (long?)x.Attribute("ActualLogicalReads") ?? 0);
            Assert.That(await reader.NextResultAsync(), Is.True);
            Assert.That(await reader.ReadAsync(), Is.True);
            var delta = reader.GetInt64(0);
            Assert.That(await reader.NextResultAsync(), Is.False);
            // On this 128-row fixture the grouped plan measured 6 reads on a hit and 2
            // on a rejected scope. Allow an extra page per seek. Two separate counts took 10.
            Assert.That(reads, Is.Positive.And.LessThanOrEqualTo(scope == tenant ? 9 : 4));
            var kind = scope is null ? "null" : scope == tenant ? "match" : "foreign";
            TestContext.Progress.WriteLine($"FAILURE_PLAN rcsi={rcsi} kind={kind} returned={returned} reads={reads} " +
                $"requestDelta={delta} {timing.Attribute("CpuTime")} {timing.Attribute("ElapsedTime")} " +
                $"sorts={operators.Count(x => (string?)x.Attribute("PhysicalOp") == "Sort")}");
            foreach (var op in operators.Where(x => x.Descendants(ns + "IndexScan").Any(y => y.Parent == x)))
            {
                var index = op.Descendants(ns + "Object").First().Attribute("Index");
                var rows = op.Descendants(ns + "RunTimeCountersPerThread").Sum(x => (long?)x.Attribute("ActualRowsRead") ?? 0);
                TestContext.Progress.WriteLine($"FAILURE_OP {index} {op.Attribute("PhysicalOp")} rowsRead={rows}");
            }
            foreach (var message in messages.Where(x => x.StartsWith("Table ", StringComparison.Ordinal)))
                TestContext.Progress.WriteLine($"FAILURE_IO {message}");
        }
    }

    [Test]
    public async Task SplitEvidenceReadPlan()
    {
        var batch = Enumerable.Range(0, 256).Select(_ => Event()).ToArray();
        var tenant = batch[0].GovernanceIdentity!.TenantId;
        await Outbox(false, batch);
        await using var services = new ServiceCollection().AddDbContext<AuditDbContext>(o => o.UseSqlServer(_connection))
            .BuildServiceProvider();
        var state = new OutboxStateStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var ids = (await state.ClaimAsync(Guid.NewGuid(), 128, TimeSpan.FromMinutes(2), default))
            .Claims.Select(x => x.Id).ToArray();
        Assert.That(ids, Has.Length.EqualTo(128));
        foreach (var size in new[] { 1, 4, 128, 0 })
        {
            var probe = new EvidenceReadProbe();
            await using var db = Context(probe);
            var evidence = await new DeliveryEvidenceRepository(db).ReadAsync(
                size == 0 ? [Guid.NewGuid()] : ids[..size], [tenant], default);
            Assert.That(evidence, Has.Count.EqualTo(size));
            await using var connection = new SqlConnection(_connection);
            await connection.OpenAsync();
            await using var command = probe.Replay!;
            command.Connection = connection;
            command.CommandText = "SET STATISTICS XML ON; " + command.CommandText + "; SET STATISTICS XML OFF;";
            await using var reader = await command.ExecuteReaderAsync();
            var returned = 0;
            while (await reader.ReadAsync()) returned++;
            Assert.That(returned, Is.EqualTo(size));
            Assert.That(await reader.NextResultAsync(), Is.True);
            Assert.That(await reader.ReadAsync(), Is.True);
            var plan = XDocument.Parse(reader.GetString(0));
            var ns = plan.Root!.Name.Namespace;
            var timing = plan.Descendants(ns + "QueryTimeStats").Single();
            TestContext.Progress.WriteLine($"EVIDENCE_TIME rcsi={rcsi} size={size} " +
                $"{timing.Attribute("CpuTime")} {timing.Attribute("ElapsedTime")}");
            var counters = plan.Descendants(ns + "RunTimeCountersPerThread")
                // SQL Server can omit ActualRowsRead on a seek that found no key.
                .Where(x => x.Attribute("ActualRowsRead") != null ||
                    (size == 0 && x.Attribute("ActualLogicalReads") != null)).ToList();
            Assert.That(counters, Is.Not.Empty);
            foreach (var node in counters)
            {
                if (size == 0) Assert.That((long?)node.Attribute("ActualRows"), Is.Zero);
                var op = node.Ancestors(ns + "RelOp").First();
                var index = op.Descendants(ns + "Object").FirstOrDefault()?.Attribute("Index")?.Value;
                TestContext.Progress.WriteLine($"EVIDENCE rcsi={rcsi} size={size} index={index} " +
                    $"{op.Attribute("PhysicalOp")} {node.Attribute("ActualRowsRead")} {node.Attribute("ActualRows")} {node.Attribute("ActualLogicalReads")}");
            }
        }
    }
}
