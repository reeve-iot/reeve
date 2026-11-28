#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd)"
fixtures="$root/backend/tests/Fixtures/wasm"
work="${REEVE_WASM_WORK:-$(mktemp -d)}"
mkdir -p "$work"

rust_example() {
  local example="$1" artifact="$2" out="$3"
  RUSTFLAGS="--remap-path-prefix=$HOME/.cargo=/cargo --remap-path-prefix=$HOME/.rustup=/rustup --remap-path-prefix=$root=/src" \
  CARGO_TARGET_DIR="$work/cargo-target" \
    cargo build --manifest-path "$root/sdk/rust/examples/$example/Cargo.toml" --release --target wasm32-unknown-unknown
  perl "$root/tools/wasm-export-check.pl" "$root/sdk/rust/examples/$example" "$work/cargo-target/wasm32-unknown-unknown/release/$artifact.wasm"
  install -m 644 "$work/cargo-target/wasm32-unknown-unknown/release/$artifact.wasm" "$fixtures/$out.wasm"
}

rust_example workflow-block-hello reeve_example_workflow_block_hello workflow-block-hello
rust_example notification-webhook reeve_example_notification_webhook notification-webhook
rust_example http-endpoint reeve_example_http_endpoint http-endpoint-echo
rust_example notification-cache-probe reeve_example_notification_cache_probe cache-probe
rust_example http-endpoint-cache-probe reeve_example_http_endpoint_cache_probe http-endpoint-cache-probe
rust_example peer-service reeve_example_peer_service peer-service
rust_example mqtt-device-driver reeve_example_mqtt_device_driver mqtt-device-driver

mkdir -p "$work/go-out"
docker run --rm --user root \
  -v "$root:/src:ro" -v "$work/go-out:/out" -w /src/sdk/go/examples/mqtt-device-driver \
  -e GOFLAGS=-buildvcs=false -e GOCACHE=/tmp/gocache -e GOPATH=/tmp/gopath \
  tinygo/tinygo:0.44.0 tinygo build -o /out/mqtt-device-driver.wasm -target=wasip1 -buildmode=c-shared -no-debug .
perl "$root/tools/wasm-export-check.pl" "$root/sdk/go/examples/mqtt-device-driver" "$work/go-out/mqtt-device-driver.wasm"
install -m 644 "$work/go-out/mqtt-device-driver.wasm" "$fixtures/go-mqtt-device-driver.wasm"

docker build -t reeve-python-wasm -f "$root/sdk/python/tools/Dockerfile.extism-py" "$root/sdk/python/tools"
mkdir -p "$work/py-out"
docker run --rm --user root -e PYTHONDONTWRITEBYTECODE=1 \
  -v "$root:/work:ro" -v "$work/py-out:/out" -w /work reeve-python-wasm \
  bash -euc 'PYTHONPATH=sdk/python/src extism-py sdk/python/tools/probe/plugin.py -o /out/python-cache-probe.wasm'
perl "$root/tools/wasm-export-check.pl" "$root/sdk/python/tools/probe" "$work/py-out/python-cache-probe.wasm"
install -m 644 "$work/py-out/python-cache-probe.wasm" "$fixtures/python-cache-probe.wasm"

sha="$(sha256sum "$fixtures/workflow-block-hello.wasm" | cut -d' ' -f1)"
sed -i -E "s/\"sha256\": \"[0-9a-f]{64}\"/\"sha256\": \"$sha\"/" "$fixtures/reeve-plugin.json"

for f in "$fixtures"/*.wasm; do
  if strings -n 3 "$f" | grep -qF -e "$HOME" -e "$root"; then
    echo "$f contains a local path" >&2
    exit 1
  fi
done
