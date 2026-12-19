"""Partition synchronous DI lookup windows under allowlisted weather request traces."""
import json
import sys
from pathlib import Path

base = Path(sys.argv[1])
panels = []
for panel in range(3):
    def read(name):
        return json.loads((base / f"{panel}-{name}.json").read_text())
    data, fresh, replay, verified = map(read, ("sql","fresh","replay","verified"))
    assert data["loss"] == 0 and fresh["response"] == replay["response"]
    assert (verified["fresh_log_count"], verified["replay_log_count"]) == (6, 0)
    rows = [r for r in data["rows"] if r["trace"] == fresh["trace"]]
    commands = [r for r in rows if "tables" in r]
    assert len(commands) == 134
    assert sum(r["tables"] == ["[audit].[AuditOutbox]"] for r in commands) == 8
    replay_sql = [r for r in data["rows"] if r["trace"] == replay["trace"] and "tables" in r]
    assert len(replay_sql) == 47 and all(not r["write"] for r in replay_sql)
    windows = []
    for i,start in enumerate(rows):
        if start["stage"] != "resolve.start":
            continue
        stop = next(j for j in range(i+1,len(rows)) if rows[j]["stage"]=="resolve.stop")
        di = rows[i+1:stop]
        assert di and all(r["stage"]=="di" and r["thread"]==start["thread"] for r in di)
        assert rows[stop]["thread"] == start["thread"]
        assert di[0]["service"] == "MillWorks.AuditCore.Abstractions.Interfaces.IAuditSink"
        assert di[-1]["service"] == "MillWorks.AuditCore.EntityFramework.Sinks.IConsumerDbContextAccessor"
        assert di[2]["service"] == "MillWorks.AuditCore.Services.Sinks.TransactionalOutboxSink"
        windows.append(dict(scope_prefix=di[0]["end"]-start["end"],sink=di[-1]["end"]-di[0]["end"],
                            accessor_suffix=rows[stop]["end"]-di[-1]["end"],di_events=len(di),
                            concrete_sink=di[-1]["end"]-di[2]["end"]))
    assert len(windows) == 8
    panels.append(dict(panel=panel+1,inserts=windows,sums={k:sum(w[k] for w in windows) for k in windows[0]}))
print(json.dumps(panels,indent=2))
