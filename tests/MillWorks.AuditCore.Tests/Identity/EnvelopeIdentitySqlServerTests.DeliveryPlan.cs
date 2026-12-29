using System.Data.Common;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.EntityFramework.Data;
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
