import json,statistics as s
from pathlib import Path
from collections import defaultdict
import sys
rows=list(map(json.loads,Path(sys.argv[1]).read_text().splitlines()))
by=defaultdict(dict)
for r in rows:
 seq=r['sequence'];assert [v['kind'] for v in seq]==['weather-issue']*6+['weather-outcome','weather-report']
 by[r['scale']][r['block']]={k:sum(v[k] for v in seq) for k in ['contentBytes','boundBytes','writeMs','commitMs']}
assert len(rows)==36
for k in [0.5,1,2]:
 vals=by[k];assert len(vals)==12
 print(k, {q:round(s.median(v[q] for v in vals.values()),3) for q in vals[0]})
for a,b in [(0.5,1),(1,2),(0.5,2)]:
 for q in ['writeMs','commitMs']:
  d=[by[b][i][q]-by[a][i][q] for i in range(12)]
  print(a,b,q,'median diff',round(s.median(d),3),'quartiles',[round(v,3) for v in s.quantiles(d,method='inclusive')],'larger slower',sum(v>0 for v in d))
