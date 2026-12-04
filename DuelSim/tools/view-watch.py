# Read-only watcher of both Omega views (field always, graveyards in a chain window). Usage: python view-watch.py out.txt (runs 2 hours)
import json,time,sys,urllib.request as u
from concurrent.futures import ThreadPoolExecutor
B='http://127.0.0.1:19999'
def g(p):
    try:return json.load(u.urlopen(B+p,timeout=5))
    except Exception: return {}
out=open(sys.argv[1],'w',encoding='utf-8',buffering=1);last={};end=time.time()+7200
KEYS=('ID','Position','Reason','Status','OwnTargets','TargetCards','ChainOnlyOwnTargets','CurrentChainTargets','EquipTarget','AdditionalDescs','Negator','Negating','Attack')
def slim(d):return {k:d[k] for k in KEYS if d.get(k) and d[k]!={"Controller":0,"Location":0,"Sequence":0}}
with ThreadPoolExecutor(8) as ex:
  while time.time()<end:
    h=g('/get-bot-state-header/0')
    chain=h.get('CurrentStateCode')==4
    if chain: out.write(time.strftime('%H:%M:%S')+' chain window turn '+str(h['CurrentTurn'])+' by '+str(h['LastChainPlayer'])+chr(10))
    else: time.sleep(0.5)
    p=g('/field-info')
    if 'OwnSide' not in p: time.sleep(1);continue
    L=[]
    for c,s in((0,'OwnSide'),(1,'EnemySide')):
        for loc,f in((4,'MonsterZones'),(8,'SpellZones'),(16,'Grave')):
            L+=[(c,loc,i) for i,z in enumerate(p[s][f]) if (z and chain if loc==16 else z['Cards'])]
    jobs=[(t,'P',f'/field-card-info/{t[0]}/{t[1]}/{t[2]}') for t in L]+[(t,'B',f'/bot-field-card-info/0/{1-t[0]}/{t[1]}/{t[2]}') for t in L]
    rs=list(ex.map(lambda j:slim(g(j[2])),jobs))
    for j,r in zip(jobs,rs):
        k=(j[0],j[1])
        if last.get(k)!=r: last[k]=r; out.write(f"{time.strftime('%H:%M:%S')} {'user' if j[0][0]==0 else 'bot '}card {j[0]} view={j[1]} {json.dumps(r)}\n")
    for k in [k for k in last if k[0] not in L and (chain or k[0][1]!=16)]: out.write(f"{time.strftime('%H:%M:%S')} gone {k}\n"); del last[k]
