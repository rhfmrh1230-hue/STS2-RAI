#!/usr/bin/env bash
# Block until OUT_DIR has >= PCT% of TOTAL results or all its workers exited; print count.
# usage: tools/bench_progress.sh OUT_DIR TOTAL PCT
O=$1; T=$2; P=$3
while true; do
  n=$(cat "$O"/*.out 2>/dev/null | grep -c "^${PATTERN:-RESULT}")
  alive=0; for p in $(cat "$O/pids" 2>/dev/null); do kill -0 "$p" 2>/dev/null && alive=1; done
  if [ $((n * 100)) -ge $((T * P)) ] || [ $alive = 0 ]; then echo "$n/$T $( [ $alive = 0 ] && echo done)"; exit 0; fi
  sleep 20
done
