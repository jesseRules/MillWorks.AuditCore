"""Match the request-scoped client command and server RPC for each live artifact save."""
import json
import sys
from datetime import datetime
from pathlib import Path

base = Path(sys.argv[1])
index = int(sys.argv[2])
def read(file):
    return json.loads((base / file).read_bytes())

fresh, replay, verified = [read(f"{index}-{name}.json") for name in ("fresh","replay","verified")]
assert fresh["response"] == replay["response"]
assert (verified["fresh_log_count"], verified["replay_log_count"]) == (6, 0)
data = read(f"{index}-sql.json")
assert data["loss"] == 0
fresh_rows = [r for r in data["rows"] if r["trace"] == fresh["trace"]]
commands = [r for r in fresh_rows if "tables" in r]
replayed = [r for r in data["rows"] if r["trace"] == replay["trace"] and "tables" in r]
assert not any(r["write"] for r in replayed)
writes = [r for r in commands if r["write"] and set(r["tables"]) == {
    "[audit].[AuditEnvelopeIdentities]", "[audit].[AuditOutbox]", "[decmodels].[TemporalForecastArtifacts]"}]
all_events = sorted(read(f"{index}-xe.json"), key=lambda e: int(e[7]))
assert len(all_events) == 32 and len({e[7] for e in all_events}) == 32
groups = [all_events[i:i+4] for i in range(0, 32, 4)]
events = [group[-1][:4] for group in groups]
inserts = []
for group in groups:
    rpc = group[-1]
    assert rpc[4] == "rpc_completed"
    assert [e[8] for e in group[:3]] == ["receipt", "outbox", "artifact"]
    assert all(e[2:4] == rpc[2:4] and e[4] == "sp_statement_completed" for e in group[:3])
    inserts.append({e[8]:dict(ms=int(e[1])/1000, cpu_ms=int(e[5])/1000, reads=int(e[6]), physical=int(e[9])) for e in group[:3]})

committing = [r["end"] for r in fresh_rows if r["stage"].endswith("TransactionCommitting")]
committed = [r["end"] for r in fresh_rows if r["stage"].endswith("TransactionCommitted")]
assert len(writes) == len(events) == len(committed) == len(committing) == 8
samples = []
for i, (row, (ts, us, connection, spid)) in enumerate(zip(writes, events)):
    assert (row["connection"].lower(), row["spid"]) == (connection.lower(), spid)
    delta_ms = (datetime.fromisoformat(row["utc"]) - datetime.fromisoformat(ts)).total_seconds()*1000
    assert row["end"] < committing[i] < committed[i]
    if i:
        assert committed[i-1] < row["end"]
    samples.append(dict(save=i+1, inserts=inserts[i], ef_ms=row["ms"], rpc_ms=int(us)/1000,rpc_physical=int(groups[i][-1][9]), commit_ms=committed[i]-committing[i], end_delta_ms=delta_ms))
# Host EventPipe and container XE use separate clocks. Check relative event spacing as well as IDs.
offsets = [s["end_delta_ms"] for s in samples]
minimum_spacing_ms = min(b["end"]-a["end"] for a,b in zip(writes,writes[1:]))
assert max(offsets)-min(offsets) < minimum_spacing_ms / 2
totals = {k:sum(s[k] for s in samples) for k in ("ef_ms","rpc_ms","commit_ms")}
by_table = {table:{k:sum(s[table][k] for s in inserts) for k in ("ms","cpu_ms","reads","physical")} for table in inserts[0]}
print(json.dumps(dict(by_table=by_table,fresh_commands=len(commands), replay_reads=len(replayed), samples=samples, totals=totals, rpc_percent=100*totals["rpc_ms"]/totals["ef_ms"], fresh_app=fresh["server_timing"], replay_app=replay["server_timing"]),indent=2))
