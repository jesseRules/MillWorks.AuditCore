# MW-AUDITCORE-043 — Warm-panel receipt index reads

MW-AUDITCORE-042 observed 11 of 15 receipt reads on the tenant index in one panel. Run one warm-up followed by three measured fresh panels on the same synthetic fixture without resetting caches. Verify signed replay, the six origin pins, six fresh inference entries, zero replay entries, and capture cleanup for each. Use the request-specific stopped event-file collector, check every INSERT counter against its page events, and report receipt index reads and statement durations by panel. Try matching timed file reads by connection, statement, file and byte range. Report coverage and distinguish elapsed statement time from measured I/O duration. Keep the existing schema for this research.

## Interrupted warm-up

The collector added request-filtered file_read_completed to capture duration in milliseconds and byte range, with file payload and path disabled. The source predicate included the API process, database, panel and trace. SQL Edge logged a scheduler.cpp:2496 assertion followed by an I/O completion exception during the first fresh request. This happened before the stopped event file was read. The earlier incident's active ring-buffer read therefore cannot explain both incidents. The exact triggering event or predicate remains unknown.

The warm-up returned no verified result. None of the three measured panels ran. The fresh operation has an existing journal, and persistence is uncertain. Reconcile that operation before attempting any further evaluation. The trace definition has STARTUP_STATE=OFF. Its exact name is MWAuditWeather_1b206b7ab193404d951ddfc50d6b7d21. Verify its removal after connectivity returns.

Existing evidence from MW-AUDITCORE-040 covers three panels. Across eight receipt INSERTs per panel the physical read totals were 18, 9 and 9 and the cumulative statement times were 5.507, 3.615 and 3.692 ms. These measurements establish recurring receipt reads; they do not identify the owning index or isolate elapsed I/O wait. MW-AUDITCORE-042 remains the only live per-index sample. Continue collector development on disposable SQL before considering another shared-instance trace.

## Recovery verified

The shared SQL instance answered the recovery check. The journaled Extended Events definition existed and was inactive. Its original DROP operation completed, both catalog and active-session counts read back as zero, and the one matching event file was removed and verified absent.

The reconciliation used the fixture tenant and the service's deterministic SHA-256 slot IDs, cross-checked against a previous completed panel's report ID and six issue pins. Seven of the interrupted panel's eight expected artifact slots persisted: issue/0 through issue/5 and outcome/7. The report/7 slot was absent. No evaluation was submitted during reconciliation. This is a partial panel, with no signed report or valid warm-up timing. All three measured panels remain unrun. The next experiment belongs on disposable SQL and should investigate per-index page-I/O latch wait counters without installing the failed trace on the shared database.

## Disposable decision and measurements

Following the shared-instance incidents, the agreed decision check moved to an isolated fixture. One warm-up and three measured eight-save panels used the rebuilt application assemblies, the artifact repository, transactional outbox and synthetic payload sizes from the prior weather panel. The fresh fixture database on port 1435 held the receipt, outbox and artifact tables. Each panel verified eight stored signatures and linked audit receipts. The fixture dropped its database at completion.

With tracing off, snapshots before and after each panel used sys.dm_db_index_operational_stats for the receipt tenant index and sys.dm_exec_query_stats for the receipt INSERT statements in the fixture database. Each delta contained eight tenant-index leaf inserts and exactly eight receipt INSERT executions. Elapsed time is cumulative server statement time, exposed in microseconds with limited underlying timing precision.

| Panel | Receipt INSERT elapsed, ms | Tenant-index page I/O latch waits | Wait time, ms |
| --- | ---: | ---: | ---: |
| Warm-up | 0.944 | 0 | 0 |
| Measured 1 | 0.658 | 0 | 0 |
| Measured 2 | 0.618 | 0 | 0 |
| Measured 3 | 0.669 | 0 | 0 |

The measured panels accounted for 24 inserts and 1.945 ms of cumulative receipt statement time. The index registered zero page-I/O latch waits on this small warmed fixture. Keep the index. The count excludes other costs such as CPU and logging. The frequency and cost of index reads on a larger live dataset remain unknown. The disposable check covers repository writes and signed artifact persistence; it did not exercise HTTP replay. The earlier interrupted live evaluation remains as previously reconciled.

Raw panel deltas and the counter query are in docs/evidence/warm-weather-receipt-reads/ within MillWorks.AuditCore.
