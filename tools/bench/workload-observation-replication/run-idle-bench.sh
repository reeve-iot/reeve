#!/usr/bin/env bash
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../../.." && pwd)"
port="${PORT:-56393}"
name="${NAME:-obs-idle-bench-redis}"
seconds="${SECONDS_PER_ROW:-90}"
row_timeout="${ROW_TIMEOUT:-600}"
results="${1:-$here/results/idle-$(date -u +%Y%m%dT%H%M%SZ).jsonl}"

if [[ "$port" = "6379" ]]; then
  echo "Refusing PORT=6379: this bench FLUSHALLs, and 6379 is the standard Redis port." >&2
  exit 1
fi
if [[ "$name" = "reeve-unit-redis" ]]; then
  echo "Refusing NAME=reeve-unit-redis: this bench FLUSHALLs and removes the container it starts." >&2
  exit 1
fi
if docker ps -a --format '{{.Names}}' | grep -qx "$name"; then
  echo "A container named $name already exists; this bench FLUSHALLs, so it only runs against a Redis it started." >&2
  exit 1
fi
if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then
  echo "Something already listens on 127.0.0.1:$port. This bench FLUSHALLs, so it refuses to share a Redis." >&2
  echo "Set PORT to a free one." >&2
  exit 1
fi

cleanup() { docker rm -f "$name" >/dev/null 2>&1 || true; }
trap cleanup EXIT
docker run -d --name "$name" --cpus 1 -p "127.0.0.1:$port:6379" redis:8.10.3-alpine redis-server \
  --bind 0.0.0.0 --protected-mode no --save 900 1 --save 300 10 \
  --appendonly yes --appendfsync everysec --maxmemory 256mb --maxmemory-policy noeviction >/dev/null
for _ in $(seq 1 30); do docker exec "$name" redis-cli ping >/dev/null 2>&1 && break; sleep 1; done
docker exec "$name" redis-cli ping >/dev/null || { echo "The throwaway Redis never answered." >&2; exit 1; }

dotnet build "$root/tools/bench/ObservationLoad/Reeve.ObservationLoad.csproj" -c Release -v q --nologo >&2
dll="$(dotnet msbuild "$root/tools/bench/ObservationLoad/Reeve.ObservationLoad.csproj" -p:Configuration=Release -getProperty:TargetPath)"
results_dir="$(dirname "$results")"
mkdir -p "$results_dir"
: >"$results"

export DOTNET_DbgEnableMiniDump=1
export DOTNET_DbgMiniDumpType=1
export DOTNET_EnableCrashReport=1
export DOTNET_DbgMiniDumpName="$results_dir/crash-%p.dmp"

IFS=',' read -r -a modes <<<"${MODES:-Polling,Interrupt,Adaptive}"
IFS=',' read -r -a instance_counts <<<"${INSTANCES:-1,10}"
IFS=',' read -r -a rates <<<"${RATES:-0,0.2,1}"

for mode in "${modes[@]}"; do
  for instances in "${instance_counts[@]}"; do
    for rate in "${rates[@]}"; do
      row="engine=real,dotnet=$dll,instances=$instances,rate=$rate,size=300,seconds=$seconds,readers=2,poll_ms=250"
      row="$row,options={\"ReaderMode\":\"$mode\",\"IdlePollIntervalMilliseconds\":5000}"
      echo "Row: mode=$mode instances=$instances rate=$rate" >&2
      if ! PORT="$port" timeout -k 30 "$row_timeout" python3 "$here/streamload.py" "$row" | tee -a "$results"; then
        echo "Row (mode=$mode instances=$instances rate=$rate) did not produce a result within ${row_timeout}s, or failed outright." >&2
        exit 1
      fi
    done
  done
done

echo "Results: $results" >&2
python3 - "$results" <<'PY' || exit 1
import json, sys
rows = [json.loads(l) for l in open(sys.argv[1]) if l.strip()]
broken = [(i + 1, r['reader_mode'], r['failed']) for i, r in enumerate(rows) if not r['row_ok']]
for i, mode, why in broken:
    print(f'Row {i} ({mode}) did not hold: ' + '; '.join(why), file=sys.stderr)
if broken:
    print('A row broke an acceptance condition. That is a product defect, not a bench result.', file=sys.stderr)
    sys.exit(1)
print(f'All {len(rows)} rows held every acceptance condition.', file=sys.stderr)
PY
