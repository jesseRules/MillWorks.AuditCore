# MW-AUDITCORE-030 — Cost of preparing eight weather audit envelopes

Use the eight signed artifact pins from a verified synthetic MW-AUDITCORE-029 weather panel. Load only those artifact rows and check their stored digests. Exercise the deployed interceptor's entity-change envelope builder and MillWorks EF producer authorization in an isolated process. Time the batch validation, first and second fingerprint, serialization, wire-format validation including its own fingerprint, and permit acquisition. Compare the shipped two direct fingerprint calls to a one-direct-call candidate on identical inputs in alternating order. Preserve round-trip validation and permission rechecks, compare writer inputs byte for byte, and verify rejection of a mismatched entity. Report medians and paired spread. The 22.15 ms historical interval was measured live and includes scheduling, EF and scope setup; offline measurements should not be subtracted from it.

## Results

Three independent warmed processes used the eight pinned artifacts from each of the three measured MW-AUDITCORE-029 synthetic panels. All 24 artifact IDs and content digests matched under the fixture tenant's ordinary EF query filter. Each process excluded twelve warm-up passes and measured forty counterbalanced paired passes. All timings below are milliseconds per eight envelopes.

| Stage | Pooled median | Middle half |
|---|---:|---:|
| Interceptor BuildEnvelope | 0.340 | 0.326–0.376 |
| Batch identity validation | 0.021 | 0.020–0.022 |
| First direct semantic fingerprint | 0.499 | 0.491–0.519 |
| Second direct semantic fingerprint inside SerializeValidated | 0.486 | 0.479–0.504 |
| JSON serialization | 0.097 | 0.096–0.099 |
| Wire-format validation, including its fingerprint | 0.686 | 0.669–0.735 |
| Of that, fingerprint on deserialized envelope | 0.490 | 0.481–0.518 |
| Host permit acquisition and initial current-authority check | 0.164 | 0.156–0.183 |

There are **three** pre-writer fingerprints: two on the in-memory envelope and one on the deserialized wire representation. The wire validator's remaining time had a median of 0.193 ms after subtracting its nested fingerprint per observation. Four of eight snapshots per panel reached the 4,000-character truncation limit and failed standalone JSON parsing, so the fingerprint's existing text fallback is relevant to this workload.

### Counterbalanced comparison

The packaged dev.22 batch method took a median 2.120 ms from sink entry to writer entry. A local copy skipping only the second direct fingerprint took 1.624 ms. Median of the 120 paired savings was 0.610 ms, with an interquartile interval of 0.342–0.651 ms; the candidate was faster in 112/120 pairs. Per-session median paired savings were 0.623, 0.606 and 0.585 ms. Order mattered: when baseline ran first the median saving was 0.634 ms, versus 0.341 ms when the candidate ran first. Report the directly timed 0.486 ms and paired spread alongside the pooled saving.

The shipped, candidate and instrumented paths delivered identical serialized strings to the capturing writer for the same envelope. The paired arms retained the exact envelope key and version 2. The host authority rejected an incorrect entity ID for each of the 24 distinct inputs. Both permit checks executed; only the initial one is inside the measured pre-writer boundary. The wire round-trip fingerprint and the single-envelope entry point remain intact in the candidate. No package was published or application code modified.

### Scope and next measurement

This is isolated method timing using deployed binaries, the real interceptor's envelope constructor, three registered classification/identity policy types plus the resource policy, and the host's real EF entity-change authorization path. It uses one tracked Added artifact per context, null loggers and a capturing writer. It excludes context creation, SQL I/O, request scheduling, logging sinks, accumulated tracked entities, interceptor entry selection and scoped service resolution. Trial inputs repeat within each session. The earlier 22.15 ms was a live SaveChanges-start to writer-start interval. The isolated stage timings cannot be subtracted from that median to derive a live remainder. The duplicate is a modest optimization in this fixture. To explain the larger interval, collect request-correlated phase timestamps in the host for entry selection/DI, envelope construction, batch preparation and permit acquisition before selecting a larger change.

Evidence is in docs/evidence/mapped-outbox-preparation/. Bench.cs.txt is the paired harness. The three diffs reproduce timing probes and the candidate from the dev.22 Services sources. Compile them as an optimized scratch friend assembly named MillWorks.AuditCore.Tests against the rebuilt API and framework assemblies. Use the API runtime configuration and dependency graph with tiered compilation disabled. Supply each verified weather receipt, an authorized read connection and the tenant from its inference correlation. Only timing samples and aggregate snapshot counts are stored in panel-1.json through panel-3.json.
