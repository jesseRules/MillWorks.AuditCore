# MW-AUDITCORE-035 — Weather artifact write size

Measure SQL DATALENGTH for the signed content, signature and digest of the retained six issue pins, outcome and report on three MW-AUDITCORE-033 panels. Compare small, observed-size and large synthetic signed panels on disposable SQL Server (1435). Keep eight distinct transactions, the current mapped audit writer and both evidence reads. Counterbalance the order and separate the EF write command from commit. Record bound value bytes and verify the eight signed rows and their corresponding audit receipts and outbox records per panel. Scope the conclusion to the measured size range and fixture.

## Result on December 4

SQL Server DATALENGTH measurements matched all 24 execution-ID and digest pins across three retained weather panels. The first panel's six signed content documents were 4,884, 5,172, 5,568, 5,886, 6,200 and 6,514 bytes. The outcome was 2,356 bytes and the report 13,208 bytes. The three panel content totals were 49,788, 49,790 and 49,792 bytes. Each panel also stored 1,948–1,958 signature bytes and 1,024 digest bytes.

The optimized harness used the Release DecisionModels repository and the current dev.23 AuditCore writer, plus host authorization and audit policies from the rebuilt Debug API. The synthetic content was independently ECDSA-signed and kept the first panel's eight kinds and target lengths. Its text and signature format differ from the retained weather JSON. A dedicated disposable database used the EF-generated artifact, identity receipt and outbox tables and their model indexes. The experiment varied only target content length between groups, with new IDs per insertion.

Each block ran half size, observed size and double size. All six possible orders occurred twice across 12 measured blocks, following one warm-up block. Every save used a separate repository-owned transaction, one receipt read, one source read, one three-table EF write and one commit. Each panel verified all eight stored artifact signatures and digests and matched the eight artifact IDs to outbox envelopes with durable receipt keys. In total 288 measured saves and 24 warm-up saves passed. The experiment database was dropped after verification.

| Median per eight saves | Half size | Observed size | Double size |
|---|---:|---:|---:|
| Signed content bytes | 24,892 | 49,788 | 99,576 |
| Combined statement bound value bytes | 81,670 | 124,284 | 177,606 |
| Combined write commands (ms) | 8.79 | 10.88 | 12.64 |
| Commits (ms) | 8.83 | 9.26 | 9.04 |

EF command duration runs through reader return. The byte count sums parameter value widths, using UTF-16 bytes for string values and fixed sizes for typed scalars. It excludes SQL text, TDS metadata and transport framing. Commit times use EF's separate transaction duration event.

Relative to half size, observed size added a median 1.83 ms to the eight writes (middle half 1.49–2.59 ms, slower in 12/12 blocks). Doubling observed size added a median 2.00 ms (middle half 1.33–2.18 ms, slower in 11/12). The paired commit difference for doubling was −0.25 ms (middle half −1.13 to +0.67 ms, slower in 5/12). Payload size had a repeatable write cost in this range. The earlier 54–112 ms host write timings came from a different database, workload and instrumentation. The disposable result cannot allocate that gap to a particular cause.

Next compare the same synthetic fixture on disposable SQL at its observed size with the live host's database settings and indexes inventoried read-only, and measure SQL Server statement duration alongside EF command duration. This can distinguish server execution from time outside the server before considering payload or transaction changes.

Evidence in docs/evidence/weather-write-payload-size includes the exact fixture, the three retained size vectors, per-save results for every measured block, and summarize.py. Run the summarizer with panels.jsonl as its argument.
