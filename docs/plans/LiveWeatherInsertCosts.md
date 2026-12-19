# MW-AUDITCORE-038 — Live weather INSERT costs

On the previous panel, 52.41 of 67.91 ms in eight EF write commands elapsed inside SQL Server. Run one fresh synthetic panel and signed replay. Match each EF write to its RPC by connection, session, order and time. Identify the three nested INSERTs and compare server duration, CPU and logical page reads per table. Check trace loss, capture cleanup, signed replay equality, the six origin pins and six fresh/zero replay inference entries. Retain only measurements and table labels in evidence.

## Result

All eight combined writes on one live Debug panel matched the request-scoped EF command, physical client connection, SQL session and ordered completion events. Each group contained exactly one receipt, outbox and artifact INSERT followed by its sp_executesql completion. EventPipe and SQL Server use separate clocks. On this run the EF timestamps were 13.04–14.03 ms later than the server timestamps, so the earlier panel's absolute 10-ms proximity check did not hold. The relative spacing agreed within 1 ms across all eight endpoints. The capture had zero lost events and the temporary SQL session was removed.

| Table | Elapsed across eight INSERTs (ms) | CPU (ms) | Logical page reads | Slowest INSERT in save |
|---|---:|---:|---:|---:|
| TemporalForecastArtifacts | 29.084 | 14 | 187 | 5 of 8 |
| AuditOutbox | 18.841 | 10 | 217 | 3 of 8 |
| AuditEnvelopeIdentities | 10.178 | 6 | 64 | 0 of 8 |

The three INSERTs totaled 58.103 ms within 81.777 ms of server RPC time. The remaining 23.674 ms in the RPC was outside the three measured statement durations. EF measured 116.846 ms for the eight combined commands, with 30.492 ms in subsequent commits. XE reported CPU in whole-millisecond increments on this run. Logical reads count page accesses and can include repeat accesses to the same page.

The fresh panel returned HTTP 200 with 134 commands and six new inference rows. Replay returned the identical signed result with 47 read-only commands and zero new inference entries. All six origin pins resolved.

The artifact INSERT is the first statement to investigate for elapsed time and CPU. The outbox INSERT led on logical reads. A read-only look at retained Query Store intervals and plans can check whether the elapsed ranking repeats and identify the indexes maintained by each statement before an index or writer experiment. Shared statement history may include other callers. This single panel does not establish an index bottleneck.

The per-save measurements and correlation checks are in docs/evidence/live-weather-insert-costs/measurements.json and summarize.py.
