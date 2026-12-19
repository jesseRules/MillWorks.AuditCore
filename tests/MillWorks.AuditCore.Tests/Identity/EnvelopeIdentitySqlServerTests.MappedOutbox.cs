using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.EntityFramework.Options;
using MillWorks.AuditCore.EntityFramework.Sinks;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Identity;
using MillWorks.AuditCore.Tests.Helpers;

namespace MillWorks.AuditCore.Tests.Identity;

public sealed partial class EnvelopeIdentitySqlServerTests
{
    private sealed class SourceReadProbe(Func<Task>? afterFirst) : DbCommandInterceptor
    {
        public int Reads { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData data, DbDataReader result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("FROM [audit].[AuditOutbox]", StringComparison.Ordinal))
            {
                Reads++;
                if (Reads == 1 && afterFirst != null) await afterFirst();
            }
            return result;
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task MappedOutboxReadsSourceKeysOnceAndPreservesWinningContent(bool winnerInGap, bool changed)
    {
        var original = Event();
        var retry = original with { EnvelopeId = Guid.NewGuid(), AdditionalData = changed ? "changed" : original.AdditionalData };
        var probe = new SourceReadProbe(winnerInGap ? () => Outbox(false, [original]) : null);
        await using (var consumer = Context(probe))
        await using (var tx = await consumer.Database.BeginTransactionAsync())
        {
            var accessor = new ConsumerDbContextAccessor();
            var writer = new AuditOutboxWriter(accessor, Microsoft.Extensions.Options.Options.Create(new EntityFrameworkOptions()), NullLogger<AuditOutboxWriter>.Instance);
            var sink = new TransactionalOutboxSink(writer, NullLogger<TransactionalOutboxSink>.Instance, TestAuditWriteAuthorization.Instance);
            using (accessor.SetCurrent(consumer)) await sink.PublishAsync(retry);
            Assert.That(probe.Reads, Is.EqualTo(1));
            if (winnerInGap)
            {
                var error = await Assert.ThrowsAsync<DbUpdateException>(() => consumer.SaveChangesAsync());
                Assert.That(error!.InnerException, Is.TypeOf<Microsoft.Data.SqlClient.SqlException>());
                Assert.That(((Microsoft.Data.SqlClient.SqlException)error.InnerException!).Number, Is.AnyOf(2601, 2627));
                await tx.RollbackAsync();
            }
            else
            {
                await consumer.SaveChangesAsync();
                await tx.CommitAsync();
            }
        }
        if (changed) await Assert.ThrowsAsync<AuditIdentityConflictException>(() => Outbox(false, [retry]));
        else await Outbox(false, [retry]);
        await using var verify = Context();
        Assert.That(await verify.AuditOutbox.CountAsync(), Is.EqualTo(1));
        Assert.That((await verify.Set<AuditEnvelopeIdentity>().SingleAsync()).Fingerprint, Is.EqualTo(AuditEnvelopeContent.Fingerprint(original)));
    }

    [Test]
    public async Task MissingOutboxSourceRemainsUnverified()
    {
        var original = Event();
        await Outbox(false, [original]);
        await using var db = Context();
        await db.AuditOutbox.ExecuteDeleteAsync();
        var conflict = await Assert.ThrowsAsync<AuditIdentityConflictException>(() => Outbox(false, [original]));
        Assert.That(conflict!.Unverified, Is.True);
        Assert.That(await db.AuditOutbox.CountAsync(), Is.Zero);
    }
}
