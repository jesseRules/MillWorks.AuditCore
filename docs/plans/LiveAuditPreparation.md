# MW-AUDITCORE-031 — Request-correlated audit preparation timings

The 029 trace measured 22.15 ms across eight fresh inserts before the writer activity. The 030 isolated benchmark found a roughly half-millisecond duplicate fingerprint. Use payload-free opt-in diagnostics to timestamp change detection/entry selection, scope creation and service resolution, envelope construction, batch preparation and permit acquisition on the same request. Publish a local instrumented package and consume it after Jesse's API rebuild. Record three verified fresh/replay pairs, per-stage sums and unassigned time from SaveChangesStarting to writer entry. Verify 134 warm fresh commands, 47 replay reads, one outbox key read per insert, signed replay equality, and six fresh/zero replay inference rows per pair. Keep the fingerprint algorithm unchanged.

## Instrumented build ready

AuditCore 1.15.4-dev.23 emits opt-in EventPipe boundaries containing only the trace ID and a fixed stage name. The selection interval includes GetAuditableEntries; resolution includes scoped service creation and both service lookups. Construction covers the loop calling BuildEnvelope. Batch preparation ends immediately before acquiring the permit. Authorization covers acquisition and the initial current-permit check. Any remaining time between EF SaveChangesStarting and the existing outbox.write start is reported separately. The package preserves both direct fingerprints and the wire validation fingerprint.

The five local packages and symbol packages were verified in both configured feeds. All 36 focused Release SQL Server cases passed. A real mapped SQLite save with the collector attached emitted the nine stage markers followed by outbox start and stop under the same trace ID, with zero lost events. The fixture also verified atomic outbox and business-row persistence. Solution and two tool restores succeeded. All 359 AuditCore entries across 138 consuming projects resolved dev.23.

The current API output and running process still use the previous build. Live stage measurements remain pending the user-managed API rebuild and restart. The collector and analysis are preserved under docs/evidence/live-audit-preparation/.

## Rebuilt host verification

The rebuilt API's AuditCore Abstractions, EntityFramework and Services DLLs matched dev.23 package bytes. All 24 fresh artifact saves emitted the complete ordered sequence of phase markers under the originating request trace, with zero lost events. Elapsed times below are milliseconds summed across the eight saves in each request.

| Stage | Panel 1 | Panel 2 | Panel 3 | Median |
|---|---:|---:|---:|---:|
| Change detection and entry selection | 0.177 | 0.593 | 0.151 | 0.177 |
| Create async scope and resolve sink and accessor | 11.466 | 15.828 | 11.439 | 11.466 |
| Construct audit envelopes | 0.931 | 0.894 | 0.879 | 0.894 |
| Batch preparation through serialization and validation | 4.332 | 3.699 | 1.933 | 3.699 |
| Acquire permit and initially recheck authority | 0.579 | 0.441 | 0.453 | 0.453 |
| Elapsed outside these stages | 8.155 | 2.089 | 3.037 | 3.037 |
| **SaveChanges start to writer start** | **25.640** | **23.544** | **17.891** | **23.544** |

Scope creation and the two service lookups accounted for 45%, 67% and 64% of the respective request intervals. Medians are computed independently. The measured boundaries combine scope creation and construction of the resolved dependencies; this run cannot assign the elapsed time to a particular constructor or DI call.

Fresh SQL counts were 137, 134 and 134. The first request had three extra Identity reads for user, claims and role/group membership. Each fresh request had eight outbox key reads. Each replay used 47 read-only commands. All six requests returned HTTP 200. All three signed responses replayed identically, all 18 pinned origins resolved, and SQL confirmed six fresh and zero replay inference entries per pair. Fresh application times through response start were 611.19, 362.36 and 255.99 ms; replay times were 111.28, 77.06 and 57.36 ms. These are instrumented observations on one running Debug host.

Next split the resolution interval into CreateAsyncScope, GetRequiredService<IAuditSink>, and GetRequiredService<IConsumerDbContextAccessor>, preserving the scoped lifetime and per-save ownership. Per-save measurements are in docs/evidence/live-audit-preparation/measurements.json.
