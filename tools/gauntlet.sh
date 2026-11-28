#!/usr/bin/env bash
# usage: run.sh BOT OUTDIR [TEACH_DIR]
cd "$(dirname "$0")/.."
B=$1; O=$2; mkdir -p $O
for k in $(seq 0 13); do
  env PROBE_MODE=gauntlet BOTS=$B PROBE_SHARD=$k/14 NET_MODEL=$PWD/_userdata/models/distill_v2.onnx ${3:+TEACH_OUT=$3} \
    ~/.dotnet/dotnet _userdata/build_dev/Sts2Sim.Probe.dll > $O/$k.out 2> $O/$k.err &
done
wait
cat $O/*.out | grep -h '^GAUNTLET ' | sed 's/^GAUNTLET //' > $O/runs.jsonl
cat $O/*.out | grep -h '^GFIGHT ' | sed 's/^GFIGHT //' > $O/fights.jsonl
python3 - $O <<'PY'
import json,sys
o=sys.argv[1]; R=[json.loads(l) for l in open(o+'/runs.jsonl')]; F=[json.loads(l) for l in open(o+'/fights.jsonl')]
won=[r for r in R if r['humanWon']]; lost=[r for r in R if not r['humanWon']]
print(f"runs {len(R)}: human-won {len(won)} -> bot cleared {sum(r['cleared'] for r in won)}; human-lost {len(lost)} -> bot survived human's death fight {sum(r['cleared'] for r in lost)}")
print(f"fights survived {sum(r['survived'] for r in R)}/{sum(r['fights'] for r in R)} ({sum(r['survived'] for r in R)/sum(r['fights'] for r in R):.1%})")
both=[f for f in F if f['won']]
print(f"HP lost per won fight: bot {sum(f['botLost'] for f in both)/max(1,len(both)):.1f} vs human {sum(f['humanLost'] for f in both)/max(1,len(both)):.1f}")
for a in (1,2,3):
    x=[f for f in F if f['Act']==a]
    if x: print(f"  act{a}: fights {len(x)} bot won {sum(f['won'] for f in x)/len(x):.1%}")
PY
