#!/usr/bin/env bash
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$here/../../.." && pwd)"
port="${PORT:-56379}"
name="${NAME:-obs-bench-redis}"
short="${SHORT:-60}"
long="${LONG:-120}"
engine="${ENGINE:-real}"
row_timeout="${ROW_TIMEOUT:-600}"
results="${1:-$here/results/$engine-$(date -u +%Y%m%dT%H%M%SZ).jsonl}"

if docker ps -a --format '{{.Names}}' | grep -qx "$name"; then
  echo "A container named $name already exists. This bench FLUSHALLs, so it only runs against a Redis it started." >&2
  echo "Remove it first (docker rm -f $name) or set NAME to something else." >&2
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
for _ in $(seq 1 30); do
  docker exec "$name" redis-cli ping >/dev/null 2>&1 && break
  sleep 1
done
docker exec "$name" redis-cli ping >/dev/null || { echo "The throwaway Redis never answered." >&2; exit 1; }

dll="$(dotnet msbuild "$root/tools/bench/ObservationLoad/Reeve.ObservationLoad.csproj" -p:Configuration=Release -getProperty:TargetPath)"
if [[ "$engine" = "real" ]]; then
  echo "Building the bench console once..." >&2
  dotnet build "$root/tools/bench/ObservationLoad/Reeve.ObservationLoad.csproj" -c Release -v q --nologo >&2
fi

mkdir -p "$(dirname "$results")"
: >"$results"
common="engine=$engine,dotnet=$dll"

rows=(
  "$common,instances=1,rate=10,size=300,seconds=$short,readers=2,poll_ms=250"
  "$common,instances=1,rate=100,size=1000,seconds=$long,readers=2,poll_ms=250"
  "$common,instances=1,rate=500,size=2000,seconds=$short,readers=2,poll_ms=250"
  "$common,instances=5,rate=500,size=2000,seconds=$short,readers=2,poll_ms=250"
  "$common,instances=5,rate=500,size=2000,seconds=$short,readers=4,poll_ms=100"
  "$common,instances=1,rate=50,size=65536,seconds=$short,readers=2,poll_ms=250,checkpoint_seconds=1"
  "$common,instances=1,rate=5,size=1048576,seconds=$short,readers=2,poll_ms=250,options={\"MaxEntryBytes\":1048576}"
  "$common,instances=5,rate=2000,size=2000,seconds=$short,readers=2,poll_ms=250"
  "$common,instances=1,rate=500,size=2000,seconds=$short,readers=2,poll_ms=250,lag_ms=10000"
)

for i in "${!rows[@]}"; do
  echo "Row $((i + 1))/${#rows[@]}: ${rows[$i]}" >&2
  if ! PORT="$port" timeout -k 30 "$row_timeout" python3 "$here/streamload.py" "${rows[$i]}" | tee -a "$results"; then
    echo "Row $((i + 1)) did not produce a result within ${row_timeout}s, or failed outright." >&2
    exit 1
  fi
done

echo "Results: $results" >&2
if [[ "$engine" = "real" ]]; then
  python3 - "$results" <<'PY' || exit 1
import json, sys
rows = [json.loads(l) for l in open(sys.argv[1]) if l.strip()]
broken = [(i + 1, r['failed']) for i, r in enumerate(rows) if not r['row_ok']]
for i, why in broken:
    print(f'Row {i} did not hold: ' + '; '.join(why), file=sys.stderr)
if broken:
    print('A row broke an acceptance condition. That is a product defect, not a bench result.', file=sys.stderr)
    sys.exit(1)
print(f'All {len(rows)} rows held every acceptance condition.', file=sys.stderr)
PY
fi
