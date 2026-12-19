"""Reconcile one tagged weather panel against EF, SQL statements and current page ownership."""
import json
import sys
from collections import Counter
from pathlib import Path


def summarize(directory):
    def read(name):
        return json.loads((directory / f"0-{name}.json").read_bytes())

    fresh, replay, verified = (read(name) for name in ("fresh", "replay", "verified"))
    assert fresh["response"] == replay["response"]
    assert (verified["fresh_log_count"], verified["replay_log_count"]) == (6, 0)
    client = read("sql")
    assert client["loss"] == 0
    commands = [r for r in client["rows"] if "tables" in r and r["write"]]
    assert all(r["trace"] != replay["trace"] for r in commands)
    target_tables = {"[audit].[AuditEnvelopeIdentities]", "[audit].[AuditOutbox]",
                     "[decmodels].[TemporalForecastArtifacts]"}
    writes = [r for r in commands if set(r["tables"]) == target_tables]
    assert len(writes) == 8 and all(w["trace"] == fresh["trace"] for w in writes)
    owners = {(f, p): (kind, schema, table, index) for f,p,kind,schema,table,index in read("owners")}
    events = sorted(read("xe"), key=lambda e: int(e[7]))
    assert [int(e[7]) for e in events] == list(range(1, len(events) + 1))
    tables = ("receipt", "outbox", "artifact")
    active = None
    completed = []
    counts = Counter()
    outside = Counter()
    saves = 0
    for e in events:
        assert saves < len(writes)
        write = writes[saves]
        assert (e[2].lower(), e[3]) == (write["connection"].lower(), write["spid"])
        event = e[4]
        if event == "physical_page_read":
            owner = owners[e[10], e[11]]
            if active is None:
                outside[owner] += 1
            else:
                observed += 1
                counts[(active, *owner)] += 1
        elif event == "sp_statement_starting":
            assert active is None and e[8] == tables[len(completed)]
            active, observed = e[8], 0
        elif event == "sp_statement_completed":
            assert active == e[8] and int(e[9]) == observed
            completed.append(active)
            active = None
        else:
            assert event == "rpc_completed" and active is None and tuple(completed) == tables
            saves += 1
            completed.clear()
    assert saves == 8 and not completed and active is None
    return dict(saves=saves, inserts=saves*len(tables),
                reads=[[*key, n] for key, n in sorted(counts.items())],
                outside_statements=[[*key, n] for key,n in sorted(outside.items())])


if __name__ == "__main__":
    print(json.dumps(summarize(Path(sys.argv[1])), indent=2))
