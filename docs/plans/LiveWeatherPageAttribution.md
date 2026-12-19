# MW-AUDITCORE-042 — Live weather page ownership

MW-AUDITCORE-041 verified statement-scoped page counters and index mapping on disposable SQL. Restrict capture at source to the requested panel's writes, use request-correlated EF connection and SQL session evidence, and resolve physical pages against the same live database. Compare nested counters and mapped pages for all 24 INSERTs. Check signed replay, origin pins, event loss and capture cleanup. Record attribution coverage and any scope limitations.

## Disposable verification and live capture preparation

The API change in `MillWorks.Api/Infrastructure/Diagnostics/WeatherPageTraceInterceptor.cs` registers through `MillWorks.Api/Program.cs` for development and testing. A parameter-only panel ID did not match the SQL Server event predicate in the initial SqlClient probe. The opt-in header now marks the async SaveChanges SQL batch with the matching route panel and W3C trace ID. This enables capture on pooled connections. A unique comment changes the batch text, so this run measures page ownership and does not establish normal uninstrumented latency.

The disposable EF fixture on port 1435 exercised three eight-save panels under capture. Only the first panel was marked. All 24 INSERT start/completion pairs belonged to its eight independent save identifiers. Neither unmarked panel contributed an event. A missing header, mismatched panel, or missing endpoint failed to activate the interceptor. No events were dropped and the ring buffer reported no truncation. Every statement's physical-read count matched its enclosed page events.

| INSERT | Physical reads | Page ownership |
| --- | ---: | --- |
| AuditEnvelopeIdentities | 2 | 2 receipt index pages |
| AuditOutbox | 13 | 12 outbox pages and 1 SQL Server PFS allocation page |
| TemporalForecastArtifacts | 15 | 15 artifact pages |

The one-panel collector's session creation, filtered statement capture, export and session removal were also exercised on disposable SQL. The remaining check uses the rebuilt API on port 4200 and the same fresh/replay panel. Match each EF save against its SQL connection and session, resolve live page ownership, check event loss, and verify signed replay, all six origin pins, six fresh inference entries and zero replay entries.

## Rebuilt API and live result

The first fresh panel and replay returned matching signed content. All six origin pins resolved, with six fresh inference entries and zero replay entries. During capture readback SQL Edge reported a scheduler assertion and an I/O completion exception. The dump input referenced the active XE session target. Its volatile ring contents were unavailable after recovery. The inactive session definition was dropped and its absence verified.

The replacement used a bounded event file with startup disabled. The collector filtered at source on database, API client process ID and the exact panel/trace SQL marker. After checking dropped event and buffer counts, it stopped the session before reading the file. A two-command disposable check captured only the marked INSERT. One additional live panel ran through the rebuilt API with this collector. Its fresh and replay responses matched, all six signed origin pins resolved and the inference log contained six fresh entries and zero replay entries. The collector and EF observer reported zero loss. All 130 server events had consecutive sequence numbers. Each of the eight artifact saves matched its EF connection and SQL session, with three completed INSERTs per save. The collector verified removal of its session definition.

| INSERT | Physical page reads | Index or allocation ownership |
| --- | ---: | --- |
| Forecast artifact | 32 | All 32 belonged to the artifact primary key, including 9 IAM allocation pages. |
| Audit outbox | 27 | 26 belonged to the outbox primary key and 1 to the unique idempotency index. |
| Audit receipt | 15 | 11 belonged to the tenant index and 4 to the receipt primary key. |

All 24 statement counters matched their individual page events. All 74 reads mapped to a page owner and fell inside an INSERT. The disposable panel recorded 30 reads and included a shared PFS allocation page. The live panel recorded more reads in every table and no shared PFS page. These are two individual cache and data states. Counts do not measure I/O wait duration or establish an index change.

Evidence and checks are in `docs/evidence/live-weather-page-attribution/results.json` and `docs/evidence/live-weather-page-attribution/summarize.py` in MillWorks.AuditCore. A follow-up performance question is whether the receipt tenant index's reads recur on warmed panels and account for measurable elapsed time.
