#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
export COMPOSE_FILE="${COMPOSE_FILE:-${REPO_ROOT}/deploy/docker-compose.e2e.yml}"

case "${COMPOSE_FILE%%:*}" in
  deploy/docker-compose.e2e.yml | */deploy/docker-compose.e2e.yml) ;;
  *)
    echo "COMPOSE_FILE must start with deploy/docker-compose.e2e.yml, got: ${COMPOSE_FILE}" >&2
    exit 1
    ;;
esac

: "${DOCKER_GID:=$(stat -c '%g' /var/run/docker.sock 2>/dev/null || getent group docker | cut -d: -f3)}"
export DOCKER_GID

: "${E2E_RATE_LIMIT_KEY_PREFIX:=e2e-$(date +%s)}"
export E2E_RATE_LIMIT_KEY_PREFIX

COMPOSE_BUILD_ARGS=(--build)
for arg in "$@"; do
  case "${arg}" in
    --no-build) COMPOSE_BUILD_ARGS=() ;;
    *) echo "unknown argument: ${arg}" >&2; exit 2 ;;
  esac
done

"${SCRIPT_DIR}/fetch-device-source.sh"

"${SCRIPT_DIR}/mirror-artifacts.sh"

POOL_IMAGE="${E2E_POOL_IMAGE:-reeve-e2e-plugin-pool:local}"
POOL_MIRROR_REF="${MIRROR_REGISTRY:-127.0.0.1:${MIRROR_PORT:-5010}}/reeve-iot/reeve-plugin-pool:e2e"
if (( ${#COMPOSE_BUILD_ARGS[@]} > 0 )); then
  echo "==> building the plugin pool image"
  docker build --target plugin-pool -f "${REPO_ROOT}/backend/Dockerfile" -t "${POOL_IMAGE}" "${REPO_ROOT}"
fi
echo "==> pushing the plugin pool image to the mirror"
docker tag "${POOL_IMAGE}" "${POOL_MIRROR_REF}"
docker push --quiet "${POOL_MIRROR_REF}" >/dev/null
E2E_POOL_IMAGE_DIGEST="$(docker inspect -f '{{range .RepoDigests}}{{println .}}{{end}}' "${POOL_MIRROR_REF}" \
  | grep -F "${POOL_MIRROR_REF%:*}@" | head -n 1 | cut -d@ -f2)"
[[ "${E2E_POOL_IMAGE_DIGEST}" == sha256:* ]] \
  || { echo "the mirror gave no digest for ${POOL_MIRROR_REF}" >&2; exit 1; }
export E2E_POOL_IMAGE_DIGEST
if [[ -n "${GITHUB_ENV:-}" ]]; then echo "E2E_POOL_IMAGE_DIGEST=${E2E_POOL_IMAGE_DIGEST}" >> "${GITHUB_ENV}"; fi

echo "==> docker compose up, without the default pool until its row exists"
mapfile -t STACK_SERVICES < <(docker compose config --services | grep -vx default-pool)
docker compose up -d "${COMPOSE_BUILD_ARGS[@]}" "${STACK_SERVICES[@]}"

echo
echo "==> waiting for the backend to answer on 127.0.0.1:${BACKEND_PORT:-5000}"
deadline=$((SECONDS + ${E2E_UP_TIMEOUT_S:-600}))
until curl -sf -o /dev/null -m 5 "http://127.0.0.1:${BACKEND_PORT:-5000}/api/auth/login-options"; do
  if [[ -z "$(docker compose ps -q --status running backend)" ]]; then
    echo 'backend container is not running' >&2
    docker compose logs --no-color --tail 60 backend >&2 || true
    exit 1
  fi
  if (( SECONDS >= deadline )); then echo "backend readiness timed out after ${E2E_UP_TIMEOUT_S:-600} seconds" >&2; exit 1; fi
  sleep 3
done

echo
echo "==> seeding the default pool row the pool process dials with"
curl -sf -o /dev/null -m 60 -X POST -H 'Content-Type: application/json' -d '{}' \
  "http://127.0.0.1:${BACKEND_PORT:-5000}/api/test/plugins/pools/default" \
  || { echo 'seeding the default pool row was refused' >&2; docker compose logs --no-color --tail 60 backend >&2 || true; exit 1; }

echo
echo "==> starting the default pool"
docker compose up -d --no-build --no-deps default-pool

echo
echo "==> waiting for the default pool to be admitted"
until [[ "$(docker inspect -f '{{.State.Health.Status}}' "$(docker compose ps -q default-pool)" 2>/dev/null)" == "healthy" ]]; do
  if [[ -z "$(docker compose ps -q --status running default-pool)" ]]; then
    echo 'default-pool container is not running' >&2
    docker compose logs --no-color --tail 60 default-pool >&2 || true
    exit 1
  fi
  if (( SECONDS >= deadline )); then echo "default pool admission timed out after ${E2E_UP_TIMEOUT_S:-600} seconds" >&2; docker compose logs --no-color --tail 60 default-pool >&2 || true; exit 1; fi
  sleep 3
done

echo "==> stack up. Reminder: the shared stack rotates the bootstrap admin password between runs —"
echo "    POST http://127.0.0.1:${BACKEND_PORT:-5000}/api/test/reset restores the default before a spec run."
