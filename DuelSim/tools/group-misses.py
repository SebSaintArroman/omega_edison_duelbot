"""Groups replay-check output by miss cause (numbers, ids and card lists blanked) so one line covers every dump with
the same cause. Usage: python group-misses.py REPLAY_CHECK_OUTPUT [TOP]"""
import re, sys, collections
lines = open(sys.argv[1], encoding='utf-8', errors='replace').read().splitlines()
top = int(sys.argv[2]) if len(sys.argv) > 2 else 15
for l in lines:
    if 'replay with no miss' in l: print(l.strip())
groups = collections.OrderedDict(); cur = None
for l in lines:
    m = re.match(r'(\S+\.json): .*?, turn (\d+) .*?(\d+)/(\d+) line\(s\) reached the decision, (\d+) missed', l)
    if m:
        cur = m.group(1) if int(m.group(5)) > 0 else None
    elif cur and 'x from' in l:
        text = re.sub(r'^\s*\d+x from ', '', l.strip())
        text = re.sub(r'checkpoint \d+', 'checkpoint N', text)
        text = re.split(r' \[|: the line\'s key|; checkpoint N is', text)[0]
        text = re.sub(r'\d{4,}(:\w)?', '#', text); text = re.sub(r'\b\d+\b', 'N', text)[:200]
        groups.setdefault(text, []).append(cur); cur = None
for text, files in sorted(groups.items(), key=lambda kv: -len(kv[1]))[:top]:
    print(f"{len(files):4d}  {text}\n      e.g. {files[0]}")
print(f"({len(groups)} distinct causes)")
