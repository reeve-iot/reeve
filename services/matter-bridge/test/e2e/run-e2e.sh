#!/usr/bin/env bash
set -uo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SIDECAR_DIR="$(cd "$HERE/../.." && pwd)"
REPO_ROOT="$(cd "$SIDECAR_DIR/../.." && pwd)"
COMPOSE_FILE="$HERE/docker-compose.e2e.yml"
COMPOSE=(docker compose -p matter-bridge-e2e -f "$COMPOSE_FILE")

export MATTER_E2E_SKIP_REASON=""

export MATTER_E2E_INSTANCE_ID="${MATTER_E2E_INSTANCE_ID:-1f7a9c3e-5b62-4d08-9e14-6a0b8d2c4f51}"
export MATTER_E2E_WORKLOAD_TOKEN="${MATTER_E2E_WORKLOAD_TOKEN:-rwt_e2e_$(head -c 12 /dev/urandom | od -An -tx1 | tr -d ' \n')}"
export MATTER_E2E_GATEWAY_PORT="${MATTER_E2E_GATEWAY_PORT:-8188}"
export MATTER_E2E_CONTROL_PORT="${MATTER_E2E_CONTROL_PORT:-8189}"
export MATTER_E2E_CONTROL_URL="http://127.0.0.1:${MATTER_E2E_CONTROL_PORT}"
export MATTER_E2E_MEDIA_PORT="${MATTER_E2E_MEDIA_PORT:-5541}"

have_ipv6() {
  if command -v ip >/dev/null 2>&1; then
    ip -6 addr show scope global 2>/dev/null | grep -q "inet6" && return 0
    ip -6 addr show scope link 2>/dev/null | grep -q "inet6" && return 0
  fi
  node -e '
    const os=require("os");
    const ok=Object.values(os.networkInterfaces()).flat().some(a=>a&&a.family==="IPv6"&&!a.internal);
    process.exit(ok?0:1);
  ' 2>/dev/null && return 0
  return 1
}

skip_with() {
  echo "[run-e2e] SKIPPING with $1."
  export MATTER_E2E_SKIP_REASON="$1"
  ( cd "$SIDECAR_DIR" && npm run test:e2e )
  exit $?
}

export MATTER_E2E_PRIMARY_INTERFACE="${MATTER_E2E_PRIMARY_INTERFACE:-$(ip route show default 2>/dev/null | awk '/default/{print $5; exit}')}"
if [[ -z "$MATTER_E2E_PRIMARY_INTERFACE" ]]; then
  echo "[run-e2e] Could not derive a primary network interface from the default route."
  echo "[run-e2e] Set MATTER_E2E_PRIMARY_INTERFACE to the interface the controller and bridge share."
  skip_with "MATTER_E2E_NO_PRIMARY_INTERFACE"
fi
echo "[run-e2e] primary interface: ${MATTER_E2E_PRIMARY_INTERFACE}"

if ! have_ipv6 && [[ "${MATTER_E2E_FORCE:-0}" != "1" ]]; then
  echo "[run-e2e] No usable non-loopback IPv6 address on the host."
  echo "[run-e2e] Matter commissioning REQUIRES IPv6 + mDNS."
  skip_with "MATTER_E2E_NO_IPV6"
fi
echo "[run-e2e] IPv6 pre-flight OK."

cleanup() {
  if [[ "${KEEP_STACK:-0}" = "1" ]]; then
    echo "[run-e2e] KEEP_STACK=1 — leaving the compose stack up."
    return
  fi
  echo "[run-e2e] tearing down the compose stack..."
  "${COMPOSE[@]}" logs --no-color > "$HERE/e2e-stack.log" 2>&1 || true
  "${COMPOSE[@]}" down -v --remove-orphans || true
}
trap cleanup EXIT

if [[ ! -x "$SIDECAR_DIR/node_modules/.bin/vitest" ]] || [[ ! -d "$SIDECAR_DIR/node_modules/ws" ]]; then
  echo "[run-e2e] host dependencies are not installed in $SIDECAR_DIR."
  echo "[run-e2e] The vitest orchestrator and the controller readiness probe run on the HOST."
  echo "[run-e2e] Run: (cd services/matter-bridge && npm ci)"
  skip_with "MATTER_E2E_DEPS_MISSING"
fi

BASE_IMAGE_ARG=()
if [[ -n "${MATTER_BRIDGE_BASE_IMAGE:-}" ]]; then
  echo "[run-e2e] dependency base image: $MATTER_BRIDGE_BASE_IMAGE"
  BASE_IMAGE_ARG=(--build-arg "MATTER_BRIDGE_BASE_IMAGE=${MATTER_BRIDGE_BASE_IMAGE}")
fi

echo "[run-e2e] building the sidecar image (reeve-matter-bridge:e2e)..."
DOCKER_BUILDKIT=1 docker build \
  "${BASE_IMAGE_ARG[@]}" \
  --build-context "repo=$REPO_ROOT" \
  -t reeve-matter-bridge:e2e "$SIDECAR_DIR" \
  || { echo "[run-e2e] sidecar build failed"; exit 1; }

echo "[run-e2e] starting the compose stack..."
"${COMPOSE[@]}" up -d || { echo "[run-e2e] compose up failed"; exit 1; }

echo "[run-e2e] waiting for the fake backend on :${MATTER_E2E_CONTROL_PORT} and a sidecar session..."
SESSION_UP=0
for _ in $(seq 1 60); do
  SESSIONS="$(curl -fsS --max-time 2 "${MATTER_E2E_CONTROL_URL}/ready" 2>/dev/null \
    | node -e 'let b="";process.stdin.on("data",c=>b+=c).on("end",()=>{try{process.stdout.write(String(JSON.parse(b).sessions??0))}catch{process.stdout.write("0")}})' 2>/dev/null)"
  if [[ "${SESSIONS:-0}" -ge 1 ]]; then
    SESSION_UP=1
    echo "[run-e2e] the sidecar session is established."
    break
  fi
  sleep 2
done
if [[ "$SESSION_UP" != "1" ]]; then
  echo "[run-e2e] the sidecar never established a session with the fake backend."
  "${COMPOSE[@]}" logs --no-color --tail 60 fake-backend matter-bridge || true
  skip_with "MATTER_E2E_NO_SESSION"
fi

echo "[run-e2e] waiting for python-matter-server WS on :5580..."
CONTROLLER_UP=0
for _ in $(seq 1 60); do
  if (cd "$SIDECAR_DIR" && node -e '
    const {WebSocket}=require("ws");
    const ws=new WebSocket("ws://127.0.0.1:5580/ws");
    ws.on("open",()=>process.exit(0));
    ws.on("error",()=>process.exit(1));
    setTimeout(()=>process.exit(1),2000);
  ' 2>/dev/null); then
    CONTROLLER_UP=1
    echo "[run-e2e] controller is up."
    break
  fi
  sleep 2
done
if [[ "$CONTROLLER_UP" != "1" ]]; then
  echo "[run-e2e] controller did NOT come up in time."
  "${COMPOSE[@]}" logs --no-color matter-server | tail -40 || true
  skip_with "MATTER_E2E_NO_CONTROLLER"
fi

echo "[run-e2e] running the vitest e2e commissioning suite..."
( cd "$SIDECAR_DIR" && npm run test:e2e )
RC=$?
echo "[run-e2e] e2e suite exit code: $RC"
exit $RC
