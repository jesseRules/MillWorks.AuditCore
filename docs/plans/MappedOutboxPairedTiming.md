# MW-AUDITCORE-029 — Paired writer timings and pre-receipt attribution

Run both mapped writers in the same warmed Release process against one disposable SQL Server database. Compare eight sequential, separately committed fresh envelope inserts per panel. Alternate baseline-first and candidate-first order over twelve pairs, exclude warmups, count reads and verify durable rows. Report paired savings, spread and direction. This isolates the writer path; the fixture omits the weather endpoint and its artifact payload.

On the running Debug host, use the existing outbox activity and EF save/command diagnostics to subdivide the pre-receipt interval on three traced fresh weather requests. Confirm ordering, matching signed replays, command counts and inference-row readbacks. Record any attribution still unavailable. No host changes are required.

## Verified results

Release fixture results for eight separately committed one-envelope batch publications, in milliseconds. Each SQL isolation setting had two excluded warm-up pairs and twelve measured pairs (six per arrival order), using the same fixture process, database and connection pool within each setting. Positive paired savings mean the single-read writer completed sooner. The middle half is the inclusive interquartile interval. The batch entry point matches the EF interceptor call; an initial single-envelope entry-point trial was excluded from these results.

| Read-committed snapshot | Interval | Old median | New median | Median paired saving | Middle half of savings | Faster pairs |
|---|---|---:|---:|---:|---:|---:|
| Off | Full panel | 50.57 | 45.51 | 6.20 | 3.37–12.48 | 12/12 |
| On | Full panel | 46.91 | 41.40 | 5.61 | 3.98–7.07 | 11/12 |
| Off | Inside PublishBatchAsync | 22.00 | 16.06 | 5.28 | 4.65–7.82 | 12/12 |
| On | Inside PublishBatchAsync | 19.67 | 14.20 | 5.56 | 4.83–5.68 | 12/12 |

Both fixtures passed. Each panel made exactly 16 baseline or 8 candidate outbox source-key SELECTs. Each database held 224 outbox rows and 224 receipts after measured panels and warm-ups. The full-panel timer included creation and disposal of each context and transaction, publication, save and commit. The fixture uses synthetic explicit events and test authority. It isolates the repeated lookup but does not reproduce the weather payload, entity-change interceptor or host permission check. Independent insert timings do not establish an HTTP latency gain.

### Live preparation

The corrected observer captured EF SaveChangesStarting, the existing MillWorks.AuditCore outbox.write activity start, and the EF CommandExecuting event for the receipt lookup. Each of the three measured fresh panels contained eight ordered triplets. Summed times across the eight inserts:

| Panel | Save start to writer start (ms) | Writer start to first receipt query (ms) | Fresh application (ms) | Replay application (ms) |
|---|---:|---:|---:|---:|
| 1 | 22.152 | 2.178 | 236.230 | 47.780 |
| 2 | 26.727 | 2.023 | 276.777 | 52.141 |
| 3 | 15.723 | 2.115 | 215.605 | 47.423 |

Total pre-receipt interval median was 24.33 ms, compared with the earlier 34.04 ms estimate using command-completion times. All three measured fresh requests used 134 commands; replay used 47 read-only commands. Every complete signed replay matched. An initial calibration panel captured EF events but omitted the activity boundary and was excluded from stage timings. All four pairs returned HTTP 200, resolved the six pinned origins, and produced six fresh and zero replay inference rows per panel. The three measured traces reported zero lost events.

The larger interval includes interceptor change detection and envelope construction, batch validation and fingerprinting, serialization and producer authorization. The existing activity does not time them separately. Next isolate envelope construction, sink preparation and permit acquisition on representative entity-change input. PublishBatchAsync fingerprints before SerializeValidated, which also fingerprints. Measure that repeated work separately before changing validation or the authorization boundary.

### Reproduction

The paired fixture, per-arm samples and stage collector are in docs/evidence/mapped-outbox-paired-timing/. Compile the existing EnvelopeIdentitySqlServerTests fixture with PairedWriterTiming.cs.txt as a partial and the dev.22 mapped writer. From the prior source revision 262bb529 copy both AuditOutboxWriter partials under the name BaselineOutboxWriter in the same Services project, renaming the class and logger generic references. Both writers use the same other code. Run the PairedWriterTiming test in Release on disposable SQL Server port 1435 with one NUnit worker. The live collector uses the MW-BAYESIAN-056 probe project and allowlisted request trace IDs. No runtime code or packages changed in this experiment.
