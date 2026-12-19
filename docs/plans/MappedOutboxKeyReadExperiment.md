# MW-AUDITCORE-027 — Mapped outbox key-read experiment

MW-BAYESIAN-056 saw two audit outbox key reads per new artifact, the second costing a median 7.49 ms across eight inserts. Verify the serving AuditCore Services assembly against the local NuGet package and identify the matching ledger and writer sources. Compare the existing writer with a candidate in a temporary isolated checkout that removes only the writer's post-ledger persisted-key read. Keep receipt/content checks, tracked keys, unique constraints and transaction boundaries intact.

Run the same SQL Server identity tests with READ_COMMITTED_SNAPSHOT off and on. Measure actual outbox SELECT counts on a new key. Exercise identical and conflicting concurrent keys, the gap between receipt and source reads, missing evidence, rollback, and retries after a winner commits. Distinguish staging success from durable success. Inspect the real consumer's retry semantics and document any limit on adopting the candidate. Record the decision and values before proposing a package change.

Source paths: src/MillWorks.AuditCore.Services/Sinks/AuditOutboxWriter.cs and Sinks/Identity/AuditIdentityLedger.cs under the same project; tests/MillWorks.AuditCore.Tests/Identity/EnvelopeIdentitySqlServerTests.cs. The consumer repository is MillWorks.DecisionModels/Repositories/TemporalForecastArtifactRepository.cs in MillWorks.

## Result

Recommend implementing the single-query removal in the mapped outbox writer. StageAsync already validates persisted receipt and source state, including a conditional receipt reread if a source appears concurrently. Its durable IDs identify verified duplicates; the writer also checks tracked outbox entries and duplicates in the incoming batch. The candidate removed only the unconditional persisted-key query in AddViaChangeTrackerAsync. The database still arbitrates a winner who commits after the ledger's source read.

The API output DLL, Services NuGet 1.15.4-dev.21 DLL and sibling Release DLL share SHA-256 9729bc367f6eb0a20fe5a61b10b99fa32bf521d8d84bdf09838d22783c52cab5. The matched portable PDB document hashes verify AuditOutboxWriter.cs and AuditIdentityLedger.cs against the sibling sources. The isolated builds used the package's declared commit 262bb5295a9878ade84609ebe5aa2717f485e1df; that commit has an older version label, so matching the relevant source files matters.

| Disposable SQL Server verification | Existing writer | Candidate |
|---|---:|---:|
| Focused NUnit cases, snapshot read committed off and on | 36 passed | 36 passed |
| Outbox key SELECTs during a fresh mapped staging call | 2 | 1 |
| Outbox key SELECTs when the winner commits just after the first source read | 2 | 1 |
| Durable receipt and outbox row after a same-key race | 1 each | 1 each |

A reader interceptor committed the winning transaction on a second connection immediately after the competing transaction executed its first outbox SELECT. In both builds the competing SaveChanges failed with a unique-key violation. Its transaction rolled back. An explicit whole-transaction retry accepted identical content and rejected changed content. Each test verified the winning fingerprint. Additional cases checked the receipt-to-source read gap, concurrent contenders, rollback, pre-existing replay and conflicts, and fail-closed handling of source-only and receipt-only states. Neither build acknowledged durable success for the losing save.

MillWorks' temporal artifact path takes a key-range lock on (ExecutionId, Kind) before saving and verifies the signed winner on an artifact replay. It uses EF's configured execution strategy; the test fixture explicitly retries a failed consumer transaction with a fresh context. The experiment establishes the writer behavior under that retry and makes no assumption that the host automatically retries every unique-key failure.

The candidate predicts eight fewer commands for the eight-insert fresh weather panel (142 to 134 if all other work is unchanged). The prior 7.49 ms measurement is the median time spent in the eliminated commands. Package integration and end-to-end latency remain unmeasured. The experiment was isolated; the package and running host retain their existing writer.

### Reproduction

Use a scratch checkout of the declared commit. Copy docs/evidence/mapped-outbox-key-read/MappedReadExperiment.cs.txt into tests/MillWorks.AuditCore.Tests/Identity/MappedReadExperiment.cs. Use the existing disposable SQL Server on localhost:1435 with MILLWORKS_SQL_TESTS_ENABLED=1 and its test password provided through MILLWORKS_SQL_TEST_PASSWORD. Run the EnvelopeIdentitySqlServerTests cases matching MappedReadExperiment, MissingOutboxSourceRemainsUnverified, ConcurrentOutboxContenders, CommitBetweenReceiptAndSource, ConsumerRollbackRemoves, ExistingSourceWithoutReceipt, and ReEnvelopeReplayAndChangedContent. Both isolation variants run. Set AUD027_EXPECT_READS=2 for baseline. Apply docs/evidence/mapped-outbox-key-read/candidate.patch, set AUD027_EXPECT_READS=1, rebuild and repeat. The controls include the raw path for existing parameterized tests.
