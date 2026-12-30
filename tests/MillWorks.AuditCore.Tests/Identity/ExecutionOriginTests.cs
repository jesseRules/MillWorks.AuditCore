using System.Diagnostics;
using System.Text.Json;
using MillWorks.AuditCore.Abstractions.Diagnostics;
using MillWorks.AuditCore.Abstractions.Enums;
using MillWorks.AuditCore.Abstractions.Models;
using MillWorks.AuditCore.Services.Sinks;
using MillWorks.AuditCore.Services.Sinks.Identity;
using MillWorks.AuditCore.Services.Sinks.Recovery;

namespace MillWorks.AuditCore.Tests.Identity;

[TestFixture, NonParallelizable]
public sealed class ExecutionOriginTests
{
    private const string Parent = "00-112233445566778899aabbccddeeff00-1122334455667788-00";
    private static readonly Guid Tenant = Guid.NewGuid();

    private static AuditEnvelope Change() => new()
    {
        EntityName = "Example", Kind = AuditEnvelopeKind.EntityChange, Action = AuditAction.Updated,
        GovernanceIdentity = new(Tenant)
    };

    private sealed class Source(AuditExecutionContext origin) : IAuditExecutionContextSource
    {
        public AuditExecutionContext? GetCurrent(Guid tenantId) => tenantId == Tenant ? origin : null;
    }

    [TestCase(null)]
    [TestCase(Parent)]
    public void OnlyTrustedContextSurvivesQueueAndNeverChangesFingerprint(string? traceParent)
    {
        var change = Change();
        var origin = AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.edit", traceParent);
        Assert.That(origin, Is.Not.Null);
        var source = new Source(origin!);
        var bound = ExecutionOrigin.Bind(change, source);
        var payload = ExecutionOrigin.Serialize(bound);
        var restored = QueuedEnvelopeValidator.Read(payload, TransactionalOutboxSink.CurrentEnvelopeVersion);
        Assert.That(restored.Execution, Is.EqualTo(origin));
        Assert.That(AuditEnvelopeContent.Fingerprint(restored), Is.EqualTo(AuditEnvelopeContent.Fingerprint(change)));
        Assert.That(JsonSerializer.Deserialize<AuditEnvelope>(payload, QueuedEnvelopeValidator.Json)!.Execution, Is.Null);
        Assert.That(ExecutionOrigin.Bind(restored, null).Execution, Is.Null);
        Assert.That(ExecutionOrigin.Bind(change with { GovernanceIdentity = new(Guid.NewGuid()) }, source).Execution, Is.Null);
        Assert.That(ExecutionOrigin.Bind(change with { GovernanceIdentity = null }, source).Execution, Is.Null);
        Assert.That(ExecutionOrigin.Serialize(change), Does.Not.Contain("\"execution\""));
        Assert.That(JsonSerializer.Serialize(bound), Does.Not.Contain("invoice.edit"));
    }

    [TestCase(null, 0, 0)]
    [TestCase(Parent, 330, 1234567)]
    [TestCase(Parent, -360, 1200000)]
    public void QueueWriterPreservesVersionTwoBytes(string? traceParent, int offset, int ticks)
    {
        var origin = AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice.edit", traceParent)!;
        var plain = Change() with
        {
            OccurredAt = new DateTimeOffset(2026, 12, 30, 10, 11, 12, TimeSpan.FromMinutes(offset)).AddTicks(ticks),
            Description = "Quote \" & <tag> — ü", AdditionalData = """{"nested":[1,2]}"""
        };
        var bound = ExecutionOrigin.Bind(plain, new Source(origin));
        var options = QueuedEnvelopeValidator.Json;
        Assert.That(ExecutionOrigin.Serialize(plain), Is.EqualTo(JsonSerializer.Serialize(plain, options)));
        var expected = JsonSerializer.SerializeToNode(bound, options)!.AsObject();
        expected["execution"] = JsonSerializer.SerializeToNode(origin, options);
        Assert.That(ExecutionOrigin.Serialize(bound), Is.EqualTo(expected.ToJsonString(options)));
        Assert.That(JsonSerializer.Serialize(bound, options), Does.Not.Contain("executionId"));
    }

    [TestCase("bad")]
    [TestCase("00-00000000000000000000000000000000-1122334455667788-01")]
    [TestCase("00-112233445566778899aabbccddeeff00-0000000000000000-00")]
    public void RejectMalformedMetadataWithoutInvalidatingAuditContent(string invalid)
    {
        Assert.That(AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice", invalid), Is.Null);
        Assert.That(AuditExecutionContext.TryCreate(Guid.Empty, Guid.NewGuid(), "invoice"), Is.Null);
        Assert.That(AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "bad\nkey"), Is.Null);
        var source = new Source(AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice", Parent)!);
        var change = Change();
        var json = ExecutionOrigin.Serialize(ExecutionOrigin.Bind(change, source));
        var restored = QueuedEnvelopeValidator.Read(json.Replace(Parent, invalid), TransactionalOutboxSink.CurrentEnvelopeVersion);
        Assert.That(restored.Execution, Is.Null);
        Assert.That(restored.EnvelopeId, Is.EqualTo(change.EnvelopeId));
    }

    [Test]
    public void UnsampledOriginProducesOneDrainLinkAndNoParentOrTags()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AuditActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        var change = Change();
        Assert.That(ExecutionOrigin.StartDrain([change]), Is.Null);
        var origin = AuditExecutionContext.TryCreate(Guid.NewGuid(), Guid.NewGuid(), "invoice", Parent)!;
        var bound = ExecutionOrigin.Bind(change, new Source(origin));
        using var activity = ExecutionOrigin.StartDrain([bound, bound, change]);
        Assert.That(activity, Is.Not.Null);
        Assert.That(activity!.Links.Single().Context.TraceId.ToString(), Is.EqualTo(Parent.Substring(3, 32)));
        Assert.That(activity.TraceId, Is.Not.EqualTo(activity.Links.Single().Context.TraceId));
        Assert.That(activity.Tags, Is.Empty);
    }
}
