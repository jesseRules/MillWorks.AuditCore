using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MillWorks.AuditCore.EntityFramework.Entities;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Tests.Sinks;

public sealed partial class OutboxOwnershipTests
{
    private sealed class ArchiveAuthority(Guid tenant, ArchivedOutboxMember[] members)
        : IArchivedOutboxAuthority, IArchivedOutboxPermit
    {
        public ValueTask<IArchivedOutboxPermit> AcquireAsync(Guid runId, CancellationToken ct) =>
            ValueTask.FromResult<IArchivedOutboxPermit>(this);
        public Guid? TenantId => tenant;
        public string ActorId => "fixture:archive";
        public IReadOnlyList<ArchivedOutboxMember> Members => members;
        public bool Refuse { get; set; }
        public bool Matches(AuditOutboxEntity row, AuditEnvelopeIdentity? identity, AuditOutboxResolution? resolution) =>
            !Refuse && (identity?.TenantId == tenant || resolution?.TenantId == tenant);
        public ValueTask CheckCurrentAsync(CancellationToken ct) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [TestCase("before")]
    [TestCase("after")]
    public async Task ArchivedCleanup_ReconcilesOnlyTheOriginalSelection(string position)
    {
        var id = await CompletedSourceAsync();
        var run = Guid.NewGuid();
        var members = new[] { new ArchivedOutboxMember(id, AuditOutboxStatus.Completed,
            DateTimeOffset.UtcNow.AddDays(-30), new string('A', 64)) };
        var authority = new ArchiveAuthority(_tenant, members) { Refuse = true };
        var cleanup = new ArchivedOutboxCleanup(_services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, authority);
        await Assert.ThrowsAsync<InvalidDataException>(() => cleanup.ExecuteAsync(run, default));
        Assert.That((await Row(id)).Status, Is.EqualTo(AuditOutboxStatus.Completed));
        authority.Refuse = false;
        _fault.Arm(position);
        try { await cleanup.ExecuteAsync(run, default); }
        catch (TimeoutException) when (position == "before") { }
        Assert.That(await cleanup.ExecuteAsync(run, default), Is.EqualTo(1));
        Assert.That(_fault.Faults, Is.EqualTo(1));
        members[0] = members[0] with { Sha256 = new string('B', 64) };
        await Assert.ThrowsAsync<AuditOutboxOperationConflictException>(() => cleanup.ExecuteAsync(run, default));
        await using var db = Db();
        Assert.That(await db.AuditOutbox.AnyAsync(x => x.Id == id), Is.False);
        Assert.That(await db.AuditOutboxOperations.CountAsync(x => x.Id == run), Is.EqualTo(1));
    }

    [Test]
    public async Task ArchivedCleanup_RequiresExpiredVerificationAndPreservesResolutionHistory()
    {
        var id = await CompletedSourceAsync();
        var failed = (await Seed()).Single();
        var cycle = Guid.NewGuid();
        var resolution = Guid.NewGuid();
        var old = DateTimeOffset.UtcNow.AddDays(-40);
        await using var db = Db();
        await db.AuditOutbox.Where(x => x.Id == failed).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, AuditOutboxStatus.Failed).SetProperty(x => x.FailureTenantId, _tenant)
            .SetProperty(x => x.FailureCycleId, cycle).SetProperty(x => x.ResolutionId, resolution));
        db.AuditOutboxResolutions.Add(new()
        {
            Id = resolution, OutboxRowId = failed, FailureCycleId = cycle, TenantId = _tenant,
            ActorId = "fixture", Action = "Skip", Reason = "fixture", CreatedAt = old
        });
        await db.SaveChangesAsync();
        await db.AuditOutboxOperations.ExecuteUpdateAsync(s => s.SetProperty(x => x.VerifyUntil, DateTimeOffset.UtcNow.AddHours(2)));
        var run = Guid.NewGuid();
        var cutoff = old.AddDays(10);
        var authority = new ArchiveAuthority(_tenant, [
            new(id, AuditOutboxStatus.Completed, cutoff, new string('A', 64)),
            new(failed, AuditOutboxStatus.Failed, cutoff, new string('B', 64))]);
        var cleanup = new ArchivedOutboxCleanup(_services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, authority);
        await Assert.ThrowsAsync<InvalidOperationException>(() => cleanup.ExecuteAsync(run, default));
        Assert.That(await db.AuditOutbox.CountAsync(), Is.EqualTo(2));
        await db.AuditOutboxOperations.ExecuteUpdateAsync(s => s.SetProperty(x => x.VerifyUntil, old));
        Assert.That(await cleanup.ExecuteAsync(run, default), Is.EqualTo(2));
        Assert.That(await cleanup.ExecuteAsync(run, default), Is.EqualTo(2));
        Assert.That(await db.AuditOutbox.CountAsync(), Is.Zero);
        Assert.That(await db.AuditOutboxResolutions.CountAsync(x => x.OutboxRowId == failed), Is.EqualTo(2));
    }
}
