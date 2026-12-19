# MW-AUDITCORE-041 — Physical page attribution

Test whether physical_page_read events can identify the table and index responsible for a statement's physical reads on disposable SQL Server, port 1435. Use a cold known-index seek and a repeated warm seek as controls, and correlate page events to statement start/end for INSERTs. Resolve file/page coordinates against the same database before teardown. Compare observed page-event counts with statement counters, report unmapped pages and capture loss, and decide whether live tracing would be interpretable. Keep any cache reset confined to the new disposable database.

## Disposable SQL result

All 72 measured INSERT statement counters agreed individually with the number of physical_page_read events inside their start/completion boundaries, including statements reporting zero. Each match required the same SQL session and synthetic save tag, ordered by XE event sequence. File and page IDs were resolved with sys.dm_db_page_info against the still-existing database before teardown. The capture reported no lost events or truncated ring buffer. A further 25 physical reads occurred outside the matched statements and were excluded.

The control used a 4,096-row table and a forced covering secondary-index seek. Early trials observed page reads before statement start and returned zero reads on the intended cold seek. In the final control the fixture refreshed control-table statistics with FULLSCAN and NORECOMPUTE before cycling only the new disposable database offline/online. A primer seek read two pages, a seek to a different key read one, and the immediate repeat read zero. All three observed control pages mapped to IX_PageControl_K.

The weather fixture used the existing mapped writer, four seed panels and three measured panels of eight signed artifact saves. All artifact signatures, digests, receipt keys and outbox links passed.

| INSERT target | Physical reads | Page ownership |
|---|---:|---|
| TemporalForecastArtifacts | 27 | 26 clustered primary-key pages, 1 owner/scope/tenant/creation-time index page |
| AuditOutbox | 13 | 9 clustered primary-key pages, 1 each for claimable, created-at and status indexes, and 1 PFS allocation page |
| AuditEnvelopeIdentities | 2 | 1 clustered primary-key page and 1 tenant index page |

These are read-event counts, so repeat reads could count the same page more than once. The PFS page describes available space and has no user-index owner. Index ownership alone does not give time spent waiting for a page. The fixture began with far fewer rows than the live database.

A separate warm comparison alternated the probe on/off in 12 pairs of eight-save panels, balancing which variant ran first. EF combined-write times had a median paired increase of 1.12 ms with tracing (middle half 0.19–1.56 ms, slower in 9/12 pairs). That estimates the cost on this fixture. The switch and database setup were outside the EF command timer.

Next, run one bounded live synthetic panel if the page capture can be restricted to the relevant request connections. Match using connection/session, statement sequence and EF trace, resolve coordinates promptly, and report unmatched reads and allocation pages separately. The disposable distribution is insufficient evidence for an index change.

Evidence in docs/evidence/weather-page-attribution includes the fixture source, ordered events, page map, paired EF measurements and summarizer. The experiment created and dropped its own database and Extended Events session on port 1435.
