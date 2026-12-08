#!/usr/bin/env bash
set -euo pipefail

VERSION="${VIRTUAL_DEVICES_VERSION:-1.2.0}"
SRC_REGISTRY="${SRC_REGISTRY:-ghcr.io}"
MIRROR_PORT="${MIRROR_PORT:-5010}"
MIRROR="${MIRROR_REGISTRY:-127.0.0.1:${MIRROR_PORT}}"
MIRROR_CONTAINER="${MIRROR_CONTAINER:-reeve-e2e-mirror}"
PLUGIN_REPO="${PLUGIN_REPO:-reeve-iot/reeve-plugin-virtual-devices}"
APP_REPO="${PLUGIN_REPO}/virtual-devices-app"

if ! docker ps --format '{{.Names}}' | grep -qx "${MIRROR_CONTAINER}"; then
  docker rm -f "${MIRROR_CONTAINER}" >/dev/null 2>&1 || true
  docker run -d --name "${MIRROR_CONTAINER}" -p "${MIRROR_PORT}:5000" registry:2 >/dev/null
  for _ in $(seq 1 30); do
    curl -sf -o /dev/null "http://${MIRROR}/v2/" && break
    sleep 1
  done
fi

USE_DOCKER_CREDS="${MIRROR_USE_DOCKER_CREDS:-}"
FROM_AUTH=()
REGISTRY_CONFIG=""
trap 'if [ -n "${REGISTRY_CONFIG}" ]; then rm -f "${REGISTRY_CONFIG}"; fi' EXIT
REGISTRY_TOKEN="${REEVE_REGISTRY_TOKEN:-${GITHUB_TOKEN:-}}"
if [[ -z "${USE_DOCKER_CREDS}" ]] && [[ -n "${REGISTRY_TOKEN}" ]]; then
  REGISTRY_CONFIG="$(mktemp)"
  chmod 600 "${REGISTRY_CONFIG}"
  printf '{"auths":{"%s":{"auth":"%s"}}}' "${SRC_REGISTRY}" \
    "$(printf '%s:%s' "${REEVE_REGISTRY_USER:-reeve}" "${REGISTRY_TOKEN}" | base64 -w0)" > "${REGISTRY_CONFIG}"
  FROM_AUTH=(--from-registry-config "${REGISTRY_CONFIG}")
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

"${SCRIPT_DIR}/declare-artifact.sh" "${SRC_REGISTRY}/${PLUGIN_REPO}:${VERSION}" "${MIRROR}/${PLUGIN_REPO}:${VERSION}"

oras cp --to-plain-http ${FROM_AUTH[@]+"${FROM_AUTH[@]}"} \
  "${SRC_REGISTRY}/${APP_REPO}:${VERSION}" "${MIRROR}/${APP_REPO}:${VERSION}"

echo "OK: mirrored ${VERSION} into ${MIRROR} (plugin artifact with its declaration + simulator image)"
