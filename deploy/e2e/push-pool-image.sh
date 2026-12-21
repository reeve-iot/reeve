#!/usr/bin/env bash
set -euo pipefail

POOL_IMAGE="${E2E_POOL_IMAGE:-reeve-e2e-plugin-pool:local}"
POOL_MIRROR_REF="${MIRROR_REGISTRY:-127.0.0.1:${MIRROR_PORT:-5010}}/reeve-iot/reeve-plugin-pool:e2e"

echo "==> pushing the plugin pool image to the mirror" >&2
docker tag "${POOL_IMAGE}" "${POOL_MIRROR_REF}"
docker push --quiet "${POOL_MIRROR_REF}" >/dev/null
digest="$(docker inspect -f '{{range .RepoDigests}}{{println .}}{{end}}' "${POOL_MIRROR_REF}" \
  | awk -F@ -v repository="${POOL_MIRROR_REF%:*}" '$1 == repository && !digest { digest = $2 } END { print digest }')"
[[ "${digest}" == sha256:* ]] \
  || { echo "the mirror gave no digest for ${POOL_MIRROR_REF}" >&2; exit 1; }
printf '%s\n' "${digest}"
