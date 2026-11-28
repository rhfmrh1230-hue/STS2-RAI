#!/usr/bin/env python3
"""Paired comparison of bots on the same history fights.
usage: python3 tools/cmp_bench.py bot1,bot2,... FILE_OR_GLOB [...]   (RESULT lines from PROBE_MODE=bots, or JSONL)"""
import glob, json, sys
A = {}
for pat in sys.argv[2:]:
    for f in glob.glob(pat):
        for l in open(f):
            if l.startswith('RESULT '): l = l[7:]
            if not l.startswith('{'): continue
            r = json.loads(l); A.setdefault(r['scenario'], {})[r['bot']] = r
bots = sys.argv[1].split(',')
P = [v for v in A.values() if all(b in v for b in bots)]
print('paired', len(P))
for b in bots:
    e = [v for v in P if v[b]['room'] == 'Elite']; bo = [v for v in P if v[b]['room'] == 'Boss']
    won = [v[b] for v in P if v[b]['won'] and not v[b]['humanDied']]
    print(f"{b:24} all {sum(v[b]['won'] for v in P)/len(P):.3f} elite {sum(v[b]['won'] for v in e)/max(1,len(e)):.3f} "
          f"boss {sum(v[b]['won'] for v in bo)/max(1,len(bo)):.3f} hpLost(won) {sum(r['startHp']-r['hp'] for r in won)/max(1,len(won)):.1f} "
          f"humanLost(same) {sum(r['startHp']-r['humanHpAfter'] for r in won)/max(1,len(won)):.1f} ms {sum(v[b]['ms'] for v in P)/len(P):.0f}")
print('human win', round(sum(1 for v in P if not list(v.values())[0]['humanDied']) / max(1, len(P)), 3))
