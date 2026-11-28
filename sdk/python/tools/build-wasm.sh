#!/usr/bin/env bash
set -euo pipefail
ENTRY="$1"; OUT="$2"
SDK_SRC="$(cd "$(dirname "$0")/../src" && pwd)"
PYTHONPATH="${SDK_SRC}${PYTHONPATH:+:$PYTHONPATH}" extism-py "$ENTRY" -o "$OUT"
echo "built $OUT ($(wc -c < "$OUT") bytes)"
