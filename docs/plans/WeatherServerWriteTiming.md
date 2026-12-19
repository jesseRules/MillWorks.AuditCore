# MW-AUDITCORE-036 — SQL Server and EF timing on weather writes

Use the MW-AUDITCORE-035 observed-size eight-save fixture on port 1435. Compare database configuration and the modeled indexes on the three affected tables to a read-only inventory on the running development database. Record SQL Server RPC duration alongside EF command duration per atomic write, verify the correlation and event coverage, and report distinct commit timings. Preserve all signature, receipt and outbox checks. Identify which observations can explain the historical live measurements and what remains unmeasured.

## Database inventory and timing method

The development database and disposable server both reported SQL version 15.0.2000.1574, compatibility level 150, the same collation, SIMPLE recovery, automatic statistics creation/update and disabled delayed durability. The live database enabled READ_COMMITTED_SNAPSHOT, ALLOW_SNAPSHOT_ISOLATION and Query Store. The default disposable database had all three off. Of ten live indexes on the three tables, the disposable model-generated schema lacked the single-column IX_AuditOutbox_Status. The matched disposable profile enabled those three settings and added that index. Catalog readback matched all ten index definitions (key and included columns, sort direction, uniqueness, filter, disabled state and fill factor). The inventory records a point-in-time log-reuse wait, which is operational state.

Live partition metadata reported approximately 1,111,617 identity receipts, 504,001 outbox rows and 1,445 temporal artifacts. Each disposable run began empty. File layout, cache residency, concurrent traffic, table population, statistics distribution and machine load were uncontrolled across environments.

Each profile used the observed-size synthetic signed eight-artifact fixture from MW-AUDITCORE-035, one warm-up panel and 12 measured panels. The comparison repeated in reverse profile order on newly created disposable databases. Each save set a unique SQL connection context tag before starting its repository transaction. An app-name-filtered Extended Events session on port 1435 collected durations for the parameterized sp_executesql RPC and its three INSERT statements. The summarizer requires the same tag on the EF save and all four server events, exactly once per write, and excludes separately identified connection resets. EF duration ends at reader return. Subtracting RPC time from EF duration is descriptive: it combines client, provider, transport, scheduling and instrumentation effects, with different timing endpoints. Commit is measured separately through EF. The server session recorded durations and exported only synthetic tags, object names, timestamps and table labels.

## Results and decision

Median milliseconds per eight saves. Each column uses its own median over 12 panels.

| Run order | Profile | EF command | SQL RPC | Three SQL INSERTs inside RPC | Paired EF minus RPC | Commit |
|---|---|---:|---:|---:|---:|---:|
| First | Default | 21.32 | 5.21 | 4.36 | 15.43 | 16.49 |
| Second | Matched | 34.33 | 8.45 | 7.11 | 24.01 | 25.42 |
| Third | Matched | 58.93 | 9.69 | 7.95 | 51.46 | 37.89 |
| Fourth | Default | 54.82 | 16.40 | 12.37 | 36.35 | 38.27 |

Across all 48 measured panels the RPC represented 11–41% of EF command time. Under the matched settings, RPC share had a median of 26% in the first comparison and 17% in the second. The same default configuration rose from 21.32 to 54.82 ms of EF write time, and the default-versus-matched RPC ranking reversed between passes. This design does not isolate the cost of the extra index, Query Store, or either isolation setting.

Each of 384 measured writes and 32 warm-up writes matched exactly one write RPC and three nested INSERT statements. The four runs checked signed artifact content, linked outbox entries and receipt keys, two evidence reads, and one commit per save. The capture checks found no dropped events or truncated rings. Each run removed its disposable XE session and database. Development SQL access for this study was limited to catalog reads.

The measured disposable EF times reached the historical live range while the tables were small. The RPC accounts for a minority of the elapsed EF interval in every measured panel. The remaining live question is whether the same split occurs under the actual HTTP workload. Capture a bounded synthetic weather panel with live server-side timing correlated to the same EF writes before choosing a SQL/index or client-side optimization. The historical trace alone has no per-write server measurements.

Evidence under docs/evidence/weather-server-write-timing includes the exact fixture, inventory SQL, live metadata, four sets of redacted events and EF samples, and summarize.py. Pass the forward or reverse directory to the summarizer.
