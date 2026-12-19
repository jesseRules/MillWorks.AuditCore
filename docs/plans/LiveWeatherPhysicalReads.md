# MW-AUDITCORE-040 — Live weather physical reads

Query Store showed more accumulated Buffer IO waits on the artifact INSERT than the outbox INSERT over two shared intervals. Test whether physical page reads coincide with slower artifact INSERTs in three sequential fresh/replay pairs on the running rebuilt Debug API. Use one bounded, duration-and-counter capture per panel. Verify eight matched writes, three INSERTs per write, zero event loss, trace removal, signed replay equality, six origin pins and six/zero inference entries. Compare physical and logical reads with durations within each statement type and report the limitations of the sample.

## Rebuilt Debug host, December 4

Three sequential fresh/replay pairs yielded 24 atomic writes and 72 nested INSERTs. Every write matched the physical connection, SQL session and event ordering. The three nested physical-read counters summed to the panel RPC totals of 93, 57 and 52. No trace events were lost and each temporary SQL trace session was removed. All six requests returned HTTP 200. All 18 origin pins resolved, each replay returned its exact signed result with 47 read-only commands, and each panel recorded six fresh inference entries and zero on replay.

| Across eight INSERTs per table | Panel 1 reads / ms | Panel 2 reads / ms | Panel 3 reads / ms |
|---|---:|---:|---:|
| Artifact | 40 / 11.892 | 23 / 6.949 | 18 / 4.985 |
| Outbox | 35 / 10.634 | 25 / 9.062 | 25 / 7.879 |
| Receipt | 18 / 5.507 | 9 / 3.615 | 9 / 3.692 |

Reads in the table are SQL Server physical page reads. Across all 24 statements of each type, logical reads totaled 562 for artifacts, 1,138 for outbox rows and 202 for receipts. The two slowest artifact writes both occurred on the first panel: 4.763 ms with 10 physical reads for the report and 2.532 ms with 13 physical reads for the first issue. Only one artifact INSERT had zero physical reads (0.208 ms). The outbox took more total INSERT time than the artifact on the final two panels.

Descriptive Spearman correlations (physical reads versus elapsed time, average ranks for ties) were 0.85 for artifacts, 0.90 for outbox rows and 0.77 for receipts. The artifact association also held within each panel (0.91, 0.78, 0.87; eight statements per panel). Fixed save order, row sizes, varying keys, cache state and concurrent work were uncontrolled. The counts show an association with elapsed time; they do not identify the index, page type or actual time spent waiting on storage.

Next, check whether a bounded SQL trace can attribute physical reads or page-I/O waits to an allocation unit and index for these exact statements, beginning on disposable SQL. Check correlation coverage and overhead there before applying it on a live panel. No runtime, package or index change resulted.

Per-save counters and validation script are under docs/evidence/live-weather-physical-reads. The script accepts the capture directory and panel index (0 to 2).
