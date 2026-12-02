"""Was the rebuilt chain the real one? Compares replay-check's CHAIN lines (a folder of its outputs) with the duels' transcripts.
Usage: python chain-check.py RR_DIR REPLAY_CHECK_OUT_DIR
A decision's place in the transcript: our real activations (exact), else its board (turn, LP, graveyard / monster / spell-trap counts).
right/WRONG: proven by our own next activation's link number; fits: the board's place allows this chain; NO FIT: no place allows it."""
import sys,os,re,glob,collections
rr,out=sys.argv[1:3]
def transcript(path):
    states=[];gy=[0,0];mon=[0,0];st=[0,0];ban=[0,0];lp=[8000,8000];turn=0;links=[];openlast=False
    acts=[]
    def snap(): states.append((turn,tuple(lp),tuple(gy),tuple(mon),tuple(st),tuple(ban),tuple(links),openlast))
    snap()
    for ln in open(path,encoding='utf-8-sig',errors='replace'):
        ln=ln.rstrip('\n')
        m=re.match(r'--- Turn (\d+): player (\d).*LP (-?\d+) / (-?\d+)',ln)
        if m: turn=int(m[1]);lp=[int(m[3]),int(m[4])];links=[];openlast=False;snap();continue
        m=re.match(r'\s+chain (\d+): player (\d) activates (.*)',ln)
        if m:
            n=int(m[1]);links=links[:n-1]+[(int(m[2]),m[3])];openlast=True;acts.append((len(states),n,int(m[2]),m[3],tuple(links)));snap();continue
        m=re.match(r'\s+(.+): p(\d) (.+?) -> p(\d) (.+?)\s*$',ln)
        if m:
            for p,z,d in ((int(m[2]),m[3],-1),(int(m[4]),m[5],1)):
                arr=gy if z=='GY' else mon if re.match(r'M\d',z) else st if re.match(r'S\d|F',z) else ban if 'ban' in z.lower() else None
                if arr is not None: arr[p]+=d
        m=re.search(r'player (\d) (?:takes|pays|gains) \d+ \(LP (-?\d+)\)',ln)
        if m: lp[int(m[1])]=int(m[2])
        # a Quick spell's own move to the field or a cost comes right after its link: the chain may still be open
        if not re.match(r'\s+.+: p\d .+ -> p\d ',ln) and 'pays' not in ln: openlast=False if not links else openlast
        snap()
    return states,acts
def logdecisions(path):
    cur=None;side=None;res={}
    for ln in open(path,encoding='utf-8-sig',errors='replace'):
        m=re.match(r'#(\d+) \| \S+ \| Turn (\d+) \| .*?\| (\w+) \| LP bot (-?\d+) / opp (-?\d+)',ln)
        if m: cur=dict(n=int(m[1]),turn=int(m[2]),state=m[3],lp=(int(m[4]),int(m[5])),gy=[0,0],mon=[0,0],st=[0,0],ans='');res[cur['n']]=cur;side=None;continue
        if not cur: continue
        if ln.startswith('  BOT '): side=0
        elif ln.startswith('  OPP '): side=1
        elif side is not None:
            if ln.startswith('      Monsters:'): cur['mon'][side]=len(re.findall(r'\bM\d: ',ln))
            elif ln.startswith('      S/T:'): cur['st'][side]=len(re.findall(r'\b(?:S\d|F): ',ln))
            m=re.match(r'      GY \((\d+)\)',ln)
            if m: cur['gy'][side]=int(m[1]); side=None if side==1 else side
        m=re.match(r'  => \[\S+\] (.*)',ln)
        if m: cur['ans']=m[1]
    return res
got={}
for f in glob.glob(os.path.join(out,'*.txt')):
    for ln in open(f,encoding='utf-8',errors='replace'):
        if 'CHAIN|' in ln:
            _,file,state,n,chain=ln.strip().split('|',4); got.setdefault(file,[]).append((int(n),state,chain))
tally=collections.Counter();notes=[];cache={}
for rep in sorted(glob.glob(os.path.join(rr,'**','replays','*.json'),recursive=True)):
    name=os.path.basename(rep)
    if name not in got: continue
    duel=os.path.dirname(os.path.dirname(rep)); m=re.match(r'(.*)_(\d+)(?:_midchain)?\.json$',name)
    base,num=m[1],int(m[2]); seat=int(re.search(r'-P(\d)_vs_',name)[1])
    if duel not in cache: cache[duel]=(transcript(os.path.join(duel,'transcript.txt')),{})
    (states,acts),logs=cache[duel]
    if base not in logs:
        p=os.path.join(duel,base+'.log'); logs[base]=logdecisions(p) if os.path.exists(p) else {}
    decs=logs[base]
    d=decs.get(num)
    main=max(got[name]);chain=tuple((int(x.split(':',1)[0]),re.sub(r' \(\d+\)$| \[\d+\]$','',x.split(':',1)[1])) for x in main[2].split(';') if x)
    chain=tuple((p if seat==0 else 1-p,c) for p,c in chain)
    if not d: tally['no log entry']+=1; continue
    def act(d):
        m=re.match(r'(?:CHAIN|ACTIVATE) (.+?)(?: \[|\s\(|$)',d['ans']); return m[1].strip() if m else None
    # our activations in order, matched to the transcript's
    place=0;exact=None
    ours=[a for a in acts if a[2]==seat]; i=0; lo=0; hi=len(states)
    for n in sorted(decs):
        a=act(decs[n])
        if a is None: continue
        j=next((k for k in range(i,len(ours)) if ours[k][3].startswith(a) and states[ours[k][0]][0]==decs[n]['turn']),None)
        if j is None: continue
        if n<num: lo=ours[j][0]; i=j+1
        elif n==num: exact=ours[j]; i=j+1; break
        else: hi=ours[j][0]+1; break
    if exact:
        truth=exact[4][:-1]
        ok=truth==chain
        tally['right' if ok else 'WRONG']+=1
        if not ok: notes.append(('WRONG',name,d['state'],d['ans'][:50],'real',truth,'rebuilt',chain))
        continue
    o=lambda t:(t[seat],t[1-seat])
    fits=[s for k,s in enumerate(states) if lo<=k<=hi and s[0]==d['turn'] and o(s[1])==d['lp'] and o(s[2])==tuple(d['gy']) and o(s[3])==tuple(d['mon']) and o(s[4])==tuple(d['st'])]
    if not fits: tally['place not found']+=1; notes.append(('PLACE?',name,d['state'],d['ans'][:40],chain)); continue
    poss=set()
    for s in fits: poss.add(s[6]); poss.add(())
    # an open link at the last matching place with no board change after it: the window is most likely on that chain
    last_open={s[6] for s in fits if s[7] and s[6]}
    if chain in poss:
        if chain==() and last_open: tally['fits, but a chain was around']+=1; notes.append(('UNSURE',name,d['state'],d['ans'][:40],'rebuilt: none; around:',sorted(last_open)[:3]))
        else: tally['fits']+=1
    else: tally['NO FIT']+=1; notes.append(('NO FIT',name,d['state'],d['ans'][:40],'rebuilt',chain,'possible',sorted(poss)[:3]))
print(dict(tally))
for n in notes: print(*n)
