"""Summarize trace-scoped EF and audit events from three weather pairs."""
import json
import sys
from pathlib import Path
from statistics import median

base = Path(sys.argv[1])
bounds = [
    ("select", "select.start", "select.stop"),
    ("resolve", "resolve.start", "resolve.stop"),
    ("construct", "construct.start", "construct.stop"),
    ("prepare", "prepare.start", "authorize.start"),
    ("authorize", "authorize.start", "authorize.stop"),
]
output = []
for panel in range(3):
    def read(name):
        return json.loads((base / f"{panel}-{name}.json").read_text())

    data, fresh, replay, verified = map(read, ("sql", "fresh", "replay", "verified"))
    assert data["loss"] == 0 and fresh["response"] == replay["response"]
    assert (verified["fresh_log_count"], verified["replay_log_count"]) == (6, 0)
    rows = [r for r in data["rows"] if r["trace"] == fresh["trace"]]
    replay_commands = [r for r in data["rows"] if r["trace"] == replay["trace"] and "tables" in r]
    assert len(replay_commands) == 47 and all(not r["write"] for r in replay_commands)
    commands = [r for r in rows if "tables" in r]
    assert sum(r["tables"] == ["[audit].[AuditOutbox]"] for r in commands) == 8
    inserts = []
    for i, event in enumerate(rows):
        if event["stage"] != "OutboxStart":
            continue
        start = next(j for j in range(i-1, -1, -1) if rows[j]["stage"] == "Update.SaveChangesStarting")
        window = rows[start:i+1]
        names = [r["stage"] for r in window]
        expected = ["select.start","select.stop","resolve.start","resolve.stop","construct.start","construct.stop","prepare.start","authorize.start","authorize.stop"]
        assert [name for name in names if name in expected] == expected
        times = {r["stage"]: r["end"] for r in window}
        values = {label: times[right]-times[left] for label, left, right in bounds}
        total = event["end"]-window[0]["end"]
        values["unassigned"] = total-sum(values.values())
        values["total"] = total
        assert min(values.values()) >= 0
        inserts.append(values)
    assert len(inserts) == 8
    sums = {key: sum(x[key] for x in inserts) for key in inserts[0]}
    output.append(dict(panel=panel+1, fresh_commands=len(commands), sums=sums, inserts=inserts))
print(json.dumps(output, indent=2))
assert median(x["fresh_commands"] for x in output) == 134
