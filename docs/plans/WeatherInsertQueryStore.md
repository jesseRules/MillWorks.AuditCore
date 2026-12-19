# MW-AUDITCORE-039 — Retained artifact and outbox INSERT evidence

MW-AUDITCORE-038 found 29.08 ms of artifact INSERT time and 18.84 ms of outbox INSERT time across eight live saves. Inspect Query Store without changing capture settings or generating workload. Identify the weather-compatible INSERT shapes and index targets, compare execution-weighted elapsed time, CPU and logical reads in common intervals, and qualify coverage, unmatched counts and attribution to other callers.

## December 4 retained evidence

Development Query Store was READ_WRITE, with AUTO capture, 15-minute intervals and seven-day retention configured. Two intervals held successful executions of both the artifact INSERT (query 206195, plan 62688, ContentJson parameter nvarchar(4000)) and the large-envelope outbox INSERT (query 206194, plan 62687, EnvelopeJson parameter nvarchar(max)). The result below uses execution-count-weighted averages and merges duplicate runtime rows within each interval.

| UTC on December 4 | Executions per plan | Artifact elapsed ms | Outbox elapsed ms |
|---|---:|---:|---:|
| 11:30–11:45 | 13 | 1.302 | 0.964 |
| 12:30–12:45 | 14 | 2.923 | 1.923 |

Across the 27 executions per plan the artifact averaged 2.142 ms elapsed, 0.825 ms CPU and 20.44 logical reads. The outbox averaged 1.461 ms elapsed, 0.618 ms CPU and 24.78 logical reads. The direction agrees with the request-scoped trace on all three metrics. The second interval contains the prior live traces, so the sources overlap. Equal counts do not pair executions or identify the caller. The retained artifact parameter shape does not cover the larger weather report content. Two additional outbox plans bind nvarchar(4000) envelopes and serve other write mixes. Pooling them would overwhelm the comparison.

Showplan's ScalarInsert operator lists three artifact index targets: the clustered primary key, the execution-ID/kind index and the owner/scope/tenant/creation-time index. Its Assert operator enforces CK_TemporalForecastArtifacts_SourceScope. All three outbox plans list five targets: the clustered primary key, unique idempotency key, claimable, created-at and status indexes. These are compiled maintenance targets, not elapsed times per index. The artifact incurred more elapsed time while listing fewer index targets.

Wait capture was on. The retained artifact plan accumulated 36 ms of Buffer IO waits and 3 ms of Memory waits. The large-envelope outbox plan accumulated 23 ms of Buffer IO waits. These are plan-level totals, not page- or request-level attribution, and should not be added to elapsed time. Next, measure physical and logical reads alongside statement durations across a short series of sequential fresh synthetic panels. This tests whether the slower artifact writes coincide with physical reads before considering index changes.

Repo evidence is in docs/evidence/weather-insert-query-store/inspect.sql and observations.txt. All observations came from read-only catalog queries.
