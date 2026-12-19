# MW-AUDITCORE-032 — Split live mapped audit service resolution

031 attributed a median 11.47 ms across eight weather inserts to creating a scope and resolving the sink and context accessor. Use the dev.23 resolve.start and resolve.stop markers and the loaded framework's ServiceResolved event. Verify that each synchronous lookup runs on the same thread within the allowlisted request window. Inspect the order of nested calls, identify the outer sink and final accessor lookup, and sum the three intervals for each fresh panel. Record attribution limits for provider lookup overhead.

Trace three fresh/replay pairs on the same fixture. Verify eight complete resolution windows per fresh request, 134 warm fresh and 47 read-only replay commands, signed replay equality, pinned results, six fresh/zero replay inference rows per pair, and zero event loss. Record uncertainty and the next profiling target.

## Verified dev.23 host

The already-loaded Microsoft.Extensions.DependencyInjection binary from Microsoft.AspNetCore.App 10.0.6 exposes ServiceResolved immediately after its cached service-accessor lookup and OnResolve, immediately before invoking the activation delegate. The dev.23 code performs scope creation and both required-service calls synchronously. For all 24 saves, the same request and OS thread enclosed the two outer lookup events between the existing markers. The first event identified IAuditSink, the last identified IConsumerDbContextAccessor. Only DI events inside these matched windows were retained.

| Interval summed across eight saves, ms | Panel 1 | Panel 2 | Panel 3 | Median |
|---|---:|---:|---:|---:|
| Scope creation through outer sink event | 0.085 | 0.080 | 0.092 | 0.085 |
| Outer sink event through final accessor event | 36.782 | 35.451 | 36.587 | 36.587 |
| Final accessor event to resolve.stop | 0.074 | 0.069 | 0.073 | 0.073 |

The prefix includes preliminary framework lookup for the sink; the middle includes preliminary lookup for the accessor. All three panels placed more than 99% of the traced interval in the middle. Each save emitted 279 DI service lookup events, 2,232 across each fresh panel. The concrete TransactionalOutboxSink event followed the options lookup and the remaining interval after that event was 36.620, 35.293, and 36.415 ms respectively. Framework events can represent cached lookups. They do not each signify a new object or an external call. The previous boundary-only resolution median was 11.47 ms. Verbose DI instrumentation adds substantial measurement overhead, so use these numbers to locate the work; they are not a prospective latency saving.

Each fresh request issued 134 commands and retained one outbox key read per insert. Each replay issued 47 read-only commands. All six requests returned HTTP 200, the three signed response pairs matched, all 18 pinned results resolved, and SQL verified six fresh/zero replay inference entries per panel. The collector reported zero lost events.

### Next experiment

The nested service names included Identity, notification, SMS and several EF contexts on each weather insert. The mapped sink takes IAuditEnvelopeWriteAuthorization. MillWorks.Api/Infrastructure/Audit/MillWorksAuditWriteAuthorization.cs directly depends on BreachEvidenceAuditAuthorization, which takes IUserContextService. MillWorks.Identity/Services/UserContextService.cs in turn takes UserManager and multiple other Identity services. Weather entity-change authorization does not select the explicit breach-export path. This is a concrete candidate for eager activation; the flat DI event stream does not assign every nested lookup to that branch.

Compare the existing registration with branch-local resolution of the breach authority from the same scope. Verify the EF entity-change grant and denials, and preserve the exact bound scoped instance and permit recheck for real breach exports. Use the resolution-only trace for latency acceptance, reserving verbose DI for confirming which lookups disappear. Keep per-save scope creation and disposal. No host or package change was required for this investigation.
