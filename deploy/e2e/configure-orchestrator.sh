#!/usr/bin/env bash
set -euo pipefail

API="${E2E_API_BASE_URL:-http://127.0.0.1:5000}"
JAR="${1:-${E2E_COOKIE_JAR:-/tmp/reeve-e2e-session.jar}}"
NETWORK="${E2E_COMPOSE_NETWORK:-reeve-e2e_default}"
GATEWAY="${E2E_WORKLOAD_GATEWAY_URL:-ws://reeve-e2e-backend:8080}"
MIRROR="${MIRROR_REGISTRY:-127.0.0.1:${MIRROR_PORT:-5010}}"
SRC_REGISTRY="${SRC_REGISTRY:-ghcr.io}"

[[ -f "${JAR}" ]] || { echo "no cookie jar at ${JAR}; run deploy/e2e/admin-session.sh first" >&2; exit 2; }

entry="$(jq -n \
  --arg network "${NETWORK}" \
  --arg gateway "${GATEWAY}" \
  '{ socketUri: "unix:///var/run/docker.sock",
     networkName: $network,
     volumeNamePrefix: "reeve-e2e-wl",
     registryCredentials: [],
     gatewayUrl: $gateway }')"

selection="$(jq -n \
  --arg match "${SRC_REGISTRY}" \
  --arg mirror "${MIRROR}" \
  '{ provider: "docker",
     mirrors: [ { matchRegistry: $match, mirrorRegistry: $mirror, provider: "docker" } ] }')"

curl -sf -o /dev/null -b "${JAR}" -X PUT "${API}/api/integrations/workload-orchestrator/providers/docker" \
  -H 'Content-Type: application/json' -d "${entry}"

curl -sf -o /dev/null -b "${JAR}" -X PUT "${API}/api/integrations/workload-orchestrator/selection" \
  -H 'Content-Type: application/json' -d "${selection}"

curl -sf -o /dev/null -b "${JAR}" -X PUT "${API}/api/integrations/workload-orchestrator/reconciliation-paused" \
  -H 'Content-Type: application/json' -d '{"paused":false}'

echo "OK: orchestrator configured (provider=Docker, network=${NETWORK}, gateway=${GATEWAY}, mirror=${MIRROR})"
