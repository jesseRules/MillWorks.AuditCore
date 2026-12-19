# MW-AUDITCORE-037 — Live weather server and EF timing

MW-AUDITCORE-036 found that SQL Server accounted for 11–41% of EF write time on disposable panels. Exercise one fresh six-origin panel and its signed replay through the frontend proxy. Capture request-scoped EF commands, commit boundaries, and duration-only Extended Events for the matching three-table writes. Check eight one-to-one matches by connection and order, no trace loss, successful temporary session cleanup, signed response equality, all six origin pins, and six fresh / zero replay inference rows. Report timing on this specific panel and choose the next diagnostic from that evidence.

## Live result

One fresh synthetic evaluation on the running Debug API returned HTTP 200 in 557.67 ms (531.47 ms of application time through response start). It executed 137 EF commands. Its eight combined writes took 67.91 ms in EF. The eight matching sp_executesql RPCs totaled 52.41 ms, or 77.2% of the EF write interval. The paired difference was 15.50 ms. The eight subsequent commits took another 16.97 ms. SQL Server represented 61–88% of each individual EF write. This describes the atomic writes on this panel. The 52.41 ms is approximately 9.9% of the fresh application interval.

Every write matched exactly once by physical client connection ID, SQL session ID, command shape and order. EF and server completion timestamps agreed within 1.20 ms. The temporary Extended Events session collected duration and connection metadata with SQL statement collection disabled. EventPipe and XE reported no loss, the ring buffer was complete, and the temporary session was removed and its absence verified.

Replay returned HTTP 200 with the identical signed response in 93.96 ms (76.41 ms application time), issuing 47 read-only commands. All six origin pins resolved; inference-row readbacks found six new rows on the fresh panel and zero on replay.

The live result places a larger share of write time inside SQL Server than the 11–41% range in the earlier disposable panels. Next capture the three individual INSERT durations within the same server calls and collect logical reads and CPU where available. Compare receipt, outbox and artifact statements before deciding whether an index or persistence change is warranted. One panel does not establish the typical live distribution or identify the source of the server cost.

Per-save timings and the matching checks are in docs/evidence/live-weather-server-timing/measurements.json and summarize.py.
