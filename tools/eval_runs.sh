#!/usr/bin/env bash
# Evaluate full runs in parallel. Usage: tools/eval_runs.sh OUT_DIR ; env passed through (RUN_N per process, RUN_ASC,
# RUN_COMBAT, RUN_POLICY, RUN_MODEL, NET_MODEL, RUN_T, RUN_SNAP, SP_ITER), JOBS
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$(realpath -m "$1")"; JOBS="${JOBS:-$(( $(nproc) - 2 ))}"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}" PATH="$HOME/.dotnet:$PATH" PROBE_MODE=run
P="${PROBE_DLL:-$ROOT/sim/Sts2Sim.Probe/bin/Release/net9.0/Sts2Sim.Probe.dll}"
rm -rf "$OUT"; mkdir -p "$OUT"
for k in $(seq 0 $((JOBS - 1))); do PROBE_SHARD="$k/$JOBS" dotnet "$P" > "$OUT/$k.log" 2>&1 & done
wait
cat "$OUT"/*.log | grep '^RUNRESULT' | sed 's/^RUNRESULT //' > "$OUT/results.jsonl"
python3 - "$OUT/results.jsonl" <<'PYEOF' | tee "$OUT/summary.txt"
import json, sys, collections
rs = [json.loads(l) for l in open(sys.argv[1])]
n = max(1, len(rs))
kb = collections.Counter(('boss' if 'BOSS' in (r['KilledBy'] or '') else 'elite' if 'ELITE' in (r['KilledBy'] or '') else 'other') for r in rs if not r['Won'] and r['Error'] is None)
print(f"runs {len(rs)} errors {sum(r['Error'] is not None for r in rs)} WINS {sum(r['Won'] for r in rs)} ({sum(r['Won'] for r in rs) / n:.1%}) "
      f"avg floor {sum(r['Floor'] for r in rs) / n:.2f} act2 {sum(r['Act'] >= 2 for r in rs) / n:.1%} act3 {sum(r['Act'] >= 3 for r in rs) / n:.1%} "
      f"combat win {sum(r['CombatsWon'] for r in rs) / max(1, sum(r['Combats'] for r in rs)):.1%} deaths {dict(kb)} avg ms {sum(r['ms'] for r in rs) / n:.0f}")
for c in sorted({r['character'] for r in rs}):
    x = [r for r in rs if r['character'] == c]
    print(f"   {c:12} n {len(x):3} floor {sum(r['Floor'] for r in x) / len(x):5.1f} act2 {sum(r['Act'] >= 2 for r in x) / len(x):5.1%} act3 {sum(r['Act'] >= 3 for r in x) / len(x):5.1%} wins {sum(r['Won'] for r in x)}")
errs = collections.Counter((r['Error'] or '')[:160] for r in rs if r['Error'])
for e, c in errs.most_common(5): print(f"   err x{c} {e}")
PYEOF
