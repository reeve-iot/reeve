#!/usr/bin/env bash
set -euo pipefail

API="${E2E_API_BASE_URL:-http://127.0.0.1:5000}"
JAR="${1:-${E2E_COOKIE_JAR:-/tmp/reeve-e2e-session.jar}}"
[[ -f "${JAR}" ]] || { echo "no cookie jar at ${JAR}; run deploy/e2e/admin-session.sh first" >&2; exit 2; }

envelope="$(curl -sf -b "${JAR}" "${API}/api/integrations/workload-orchestrator")"
settings="$(jq -c '.settings' <<<"${envelope}")"
provider="$(jq -r '.effectiveProvider // "null"' <<<"${envelope}")"
if [[ "${provider}" != "docker" ]]; then
  echo "provider is '${provider}', expected docker" >&2
  exit 1
fi

network="$(jq -r '.providers.docker.networkName // "null"' <<<"${settings}")"
gateway="$(curl -sf -b "${JAR}" "${API}/api/integrations/workload-orchestrator/gateway" \
  | jq -r '.dockerGatewayUrl // "null"')"

probe="$(curl -sf -b "${JAR}" -X POST "${API}/api/integrations/workload-orchestrator/test" \
  -H 'Content-Type: application/json' -d "$(jq -n --argjson s "${settings}" '{settings: $s}')")"

if [[ "$(jq -r '.probeAvailable // false' <<<"${probe}")" != "true" ]]; then
  echo "no Docker probe in this build: $(jq -r '.message // "?"' <<<"${probe}")" >&2
  exit 1
fi
if [[ "$(jq -r '.connectionFailed // false' <<<"${probe}")" == "true" ]]; then
  echo "docker daemon unreachable from the backend container: $(jq -r '.message // "?"' <<<"${probe}")" >&2
  exit 1
fi

api_version="$(jq -r '.dockerApiVersion // "unknown"' <<<"${probe}")"
echo "OK: Docker provider configured and reachable (network=${network}, gateway=${gateway}, daemon api=${api_version})"
