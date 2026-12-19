# MW-AUDITCORE-028 — Publish the single-read mapped outbox writer

Apply the tested MW-AUDITCORE-027 change in src/MillWorks.AuditCore.Services/Sinks/AuditOutboxWriter.cs. Retain the query-count and concurrent commit regression in tests/MillWorks.AuditCore.Tests/Identity. Run the focused SQL Server cases under both read-committed configurations. Produce the five coordinated 1.15.4-dev.22 packages, verify package metadata and dependencies, publish to the configured local feeds, and update current MillWorks consumers. Verify restored solution assets. Jesse owns the application builds and running-host acceptance.

## Verified release

The mapped writer now relies on the validated ledger result and tracked entries. The permanent SQL regression in tests/MillWorks.AuditCore.Tests/Identity/EnvelopeIdentitySqlServerTests.MappedOutbox.cs requires exactly one source-key query and forces a competing commit after that query. All 36 focused SQL Server cases passed in Release with both isolation configurations. An additional 46 outbox atomicity and SQLite identity cases passed. No tests skipped.

Published all five packages and their five symbol packages to both configured local feeds (~/LocalNuGetPackages and MillWorks/local-packages). Verified package versions, internal AuditCore dependency versions, packaged DLL bytes against Release outputs, and identical artifacts across feeds. Comparing the two published sets of portable PDB document hashes identified AuditOutboxWriter.cs as the sole changed non-generated C# source versus dev.21. Services nupkg SHA-256: e598639cf53deafbb9bbdbee774b9d637bf6bd011725e4e429860a68478553c4.

Updated 26 direct package references in 22 MillWorks project files. Restored MillWorks.sln and the two standalone diagram verification projects, then inspected the recursive restored graph: 385 unique projects, 138 AuditCore consumers, 359 AuditCore package entries, all resolving 1.15.4-dev.22. The user manages API and application compilation. A fresh weather trace after rebuild can verify the predicted change from 142 to 134 SQL commands; runtime latency has not yet been measured.

## Rebuilt API acceptance

The Debug API output Services DLL matched the dev.22 NuGet DLL byte for byte (SHA-256 a6c53bc8b8606aaffdd56037f6fd068aa177e97a360915b82761ae04416649bf). Three sequential fresh/replay pairs on the 056 fixture returned six HTTP 200 responses. Every complete signed response replayed identically. All 18 pinned origins resolved, SQL showed six inference entries per fresh request and zero per replay, and no trace events were lost.

| Panel | Fresh commands | Replay commands | Fresh application ms | Replay application ms | Eight fresh transactions ms |
|---|---:|---:|---:|---:|---:|
| 1 | 137 | 47 | 1060.39 | 96.46 | 414.90 |
| 2 | 134 | 47 | 780.47 | 177.87 | 344.94 |
| 3 | 134 | 47 | 587.04 | 113.23 | 230.12 |

All 24 fresh transactions contained the scoped key lock, one audit receipt read, one outbox read and the combined artifact/receipt/outbox write through commit. Baseline 056 had two outbox reads per insert. The first panel added three Identity reads for user, claims and role/group permissions, consistent with cold permission resolution. All replays issued only reads.

Against the 056 capture, median application times increased from 315.21 to 780.47 ms fresh and 74.58 to 113.23 ms replay. Median summed SQL command durations increased from 199.30 to 450.34 ms fresh and 52.56 to 81.26 ms replay. This verifies the eight-command reduction for warm fresh requests. The three-pair sessions do not establish causation for latency. A matched comparison under comparable host and database load is the remaining performance question.
