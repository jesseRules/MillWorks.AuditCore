"""Verify completed-statement counters against page events on the same session and tag."""
import json, sys, statistics
from collections import Counter, defaultdict
from pathlib import Path
root=Path(sys.argv[1])
def read(name):return json.loads((root/name).read_text())
pages={(str(p['file']),str(p['page'])):p for p in read('pages.json')}
active={}
totals=defaultdict(Counter)
indices=defaultdict(Counter)
controls={}
outside=0
events=sorted(read('events.json'),key=lambda e:e['seq'])
assert len({x['seq'] for x in events})==len(events)
for e in events:
    key=(e['sid'],e['tag'])
    if e['type']=='sp_statement_starting':
        assert key not in active
        active[key]=(e['table'],[])
    elif e['type']=='physical_page_read':
        if key in active:active[key][1].append(pages[e['file'],e['page']])
        else:outside+=1
    else:
        table,seen=active.pop(key)
        assert table==e['table'] and len(seen)==int(e['count'])
        totals[table].update(statements=1,reads=len(seen))
        for page in seen:indices[table][page['index'] or page['type'] or 'unknown']+=1
        if table=='control':
            assert all(p['table']=='PageControl' and p['index']=='IX_PageControl_K' for p in seen)
            controls[e['tag']]=len(seen)
assert not active and controls['01']>0 and controls['02']==0
for t in ('AuditEnvelopeIdentities','AuditOutbox','TemporalForecastArtifacts'):
    assert totals[t]['statements']==24
runs=[r for r in map(json.loads,(root/'overhead.jsonl').read_text().splitlines()) if r['block']>=0]
assert len(runs)==24
deltas=[]
for i in range(0,24,2):
    pair={r['tracing']:sum(s['writeMs'] for s in r['sequence']) for r in runs[i:i+2]}
    deltas.append(pair[True]-pair[False])
print(json.dumps(dict(totals=totals,index_targets=indices,control_reads=controls,outside=outside,
    paired_ms=statistics.median(deltas),quartiles=statistics.quantiles(deltas,method='inclusive'),slower=sum(d>0 for d in deltas)),indent=2))
