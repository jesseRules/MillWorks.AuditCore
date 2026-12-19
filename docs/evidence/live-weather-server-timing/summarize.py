"""Match the request-scoped client command and server RPC for each live artifact save."""
import json
import sys
from datetime import datetime
from pathlib import Path

base = Path(sys.argv[1])
def read(file):
    return json.loads((base / file).read_bytes())

fresh, replay, verified = [read(f"0-{name}.json") for name in ("fresh","replay","verified")]
assert fresh["response"] == replay["response"]
assert (verified["fresh_log_count"], verified["replay_log_count"]) == (6, 0)
data = read("0-sql.json")
assert data["loss"] == 0
fresh_rows = [r for r in data["rows"] if r["trace"] == fresh["trace"]]
commands = [r for r in fresh_rows if "tables" in r]
replayed = [r for r in data["rows"] if r["trace"] == replay["trace"] and "tables" in r]
assert not any(r["write"] for r in replayed)
writes = [r for r in commands if r["write"] and set(r["tables"]) == {
    "[audit].[AuditEnvelopeIdentities]", "[audit].[AuditOutbox]", "[decmodels].[TemporalForecastArtifacts]"}]
events = sorted(read("xe.json"))
committing = [r["end"] for r in fresh_rows if r["stage"].endswith("TransactionCommitting")]
committed = [r["end"] for r in fresh_rows if r["stage"].endswith("TransactionCommitted")]
assert len(writes) == len(events) == len(committed) == len(committing) == 8
samples = []
for i, (row, (ts, us, connection, spid)) in enumerate(zip(writes, events)):
    assert (row["connection"].lower(), row["spid"]) == (connection.lower(), spid)
    delta_ms = (datetime.fromisoformat(row["utc"]) - datetime.fromisoformat(ts)).total_seconds()*1000
    assert abs(delta_ms) < 10 and row["end"] < committing[i] < committed[i]
    if i:
        assert committed[i-1] < row["end"]
    samples.append(dict(save=i+1, ef_ms=row["ms"], rpc_ms=int(us)/1000, commit_ms=committed[i]-committing[i], end_delta_ms=delta_ms))
totals = {k:sum(s[k] for s in samples) for k in ("ef_ms","rpc_ms","commit_ms")}
print(json.dumps(dict(fresh_commands=len(commands), replay_reads=len(replayed), samples=samples, totals=totals, rpc_percent=100*totals["rpc_ms"]/totals["ef_ms"], fresh_app=fresh["server_timing"], replay_app=replay["server_timing"]),indent=2))
