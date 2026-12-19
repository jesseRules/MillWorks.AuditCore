import json,statistics as stats,sys
from collections import defaultdict,Counter
from pathlib import Path
root=Path(sys.argv[1])
for profile in ['default','matched']:
 def path(part):
  return root/f'aud036-{profile}-{part}'
 events=defaultdict(list)
 for e in json.loads(path('events.json').read_bytes()):
  if e['rpc']=='sp_reset_connection':continue
  events[e['tag'].lower()].append(e)
 panels=[json.loads(l) for l in path('panels.jsonl').read_text().splitlines()]
 assert len(panels)==13 and len(events)==104 and [p['block'] for p in panels]==list(range(-1,12))
 totals=[]
 for panel in panels:
  result=Counter()
  for save in panel['sequence']:
   rows=events.pop(save['tag'].lower())
   assert [e['table'] for e in rows]==['AuditEnvelopeIdentities','AuditOutbox','TemporalForecastArtifacts',None]
   assert rows[-1]['rpc']=='sp_executesql'
   for item in rows[:-1]:result[item['table']]+=item['us']/1000
   result['rpc']+=rows[-1]['us']/1000
   result['ef']+=save['writeMs']
   result['commit']+=save['commitMs']
  result['difference']=result['ef']-result['rpc']
  result['statements']=sum(result[k] for k in ('AuditEnvelopeIdentities','AuditOutbox','TemporalForecastArtifacts'))
  if panel['block']>=0:totals.append(result)
 assert not events
 for k in totals[0]:
  v=[r[k] for r in totals];print(profile,k,*(round(f(v),3) for f in (min,stats.median,max)))
