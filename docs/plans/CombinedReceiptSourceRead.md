# MW-AUDITCORE-034 — Combined durable receipt and outbox lookup

MW-BAYESIAN-057 measured eight receipt and eight outbox reads per fresh weather panel. Compare the existing mapped writer with a single EF-translated statement per 500 keys that returns durable receipt evidence and outbox presence. Use an isolated source copy and the disposable SQL Server on port 1435. Preserve rechecks for ambiguous reads, tracked entries, collision classification and database uniqueness.

Check missing, matching and conflicting evidence, receipt-only and source-only corruption, staged entries, a mixed batch over 500 keys, rollback and competing commits under locking READ COMMITTED and RCSI. Counterbalance warm baseline and candidate timings on fresh keys, report observed commands and elapsed distributions, and identify which transition needs integration testing.

## Disposable SQL result

Keep the existing two reads for general mapped outbox staging. The Release candidate combined the receipt projection and source key projection with UNION ALL, retaining the existing staged-entry handling, ambiguous-source recheck and unique constraints. A fresh key required one command instead of two. A 501-key batch containing 500 absent keys and one durable match required two commands instead of four. Both variants accepted matching tracked entries and rejected altered staged content.

Twenty counterbalanced measured pairs per isolation setting followed two warm-up pairs. Each pair staged the same fresh synthetic explicit event on one open connection, clearing tracked entries between variants. The interval ends when staging returns and excludes SaveChanges, commit and HTTP.

| SQL Server read-committed snapshot | Baseline median ms | Candidate median ms | Median paired saving ms | Middle half of savings ms | Candidate faster |
|---|---:|---:|---:|---:|---:|
| Off | 2.446 | 1.276 | 1.188 | 0.873–1.421 | 19/20 |
| On | 3.487 | 2.041 | 1.455 | 0.931–1.855 | 19/20 |

The current Release assembly passed 36/36 existing SQL controls. In an isolated source copy, the candidate passed 32/36 of those controls and all six added experiment cases (38/42 total). Both isolation settings failed the two mapped variants of CommitBetweenReceiptAndSourceReadsUsesTheWinningEvidence. That interceptor commits a competitor immediately after the receipt command returns. With two reads the source query can see the winner and trigger a receipt recheck. With the combined statement that callback occurs after both observations. Identical content left added entities in the contender, and altered content returned from PublishAsync without the expected conflict. Separate post-observation race tests verified a duplicate-key failure at SaveChanges and correct classification on whole-transaction retry. The experiment found a change in when conflict or duplicate status is observable. It did not demonstrate a duplicate committed row.

No library change or package publication follows from this result. The next independent fresh-path target is the combined artifact/receipt/outbox write (54–112 ms per eight saves in MW-BAYESIAN-057). A disposable fixture can vary signed payload size using the existing transaction and measure command time, bound parameter bytes and commit time separately.

The exact isolated source delta and all 40 timing pairs are in docs/evidence/combined-receipt-source-read/experiment.patch and pairs.json. The comparison used the existing SQL fixture at 127.0.0.1:1435 with RCSI off and on.
