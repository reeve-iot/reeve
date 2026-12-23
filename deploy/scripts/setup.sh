#!/usr/bin/env bash
set -euo pipefail

DEPLOY_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ENV_FILE="${DEPLOY_DIR}/.env"

[[ -f "${ENV_FILE}" ]] || cp "${DEPLOY_DIR}/.env.example" "${ENV_FILE}"

setting() {
  local name="$1" value="$2"
  grep -q "^${name}=" "${ENV_FILE}" && return 0
  [[ -z "$(tail -c 1 "${ENV_FILE}")" ]] || echo >> "${ENV_FILE}"
  echo "${name}=${value}" >> "${ENV_FILE}"
}

endpoint="${DOCKER_HOST:-$(docker context inspect --format '{{.Endpoints.docker.Host}}')}"
socket="${endpoint#unix://}"
if [[ "${endpoint}" != unix://* || ! -S "${socket}" ]]; then
  echo "Docker is not reached through a socket on this machine (${endpoint}). Reeve runs its plugins on the machine's own Docker." >&2
  exit 1
fi

if docker info --format '{{.SecurityOptions}}' | grep -q rootless; then
  group="$(docker run --rm -v "${socket}:/socket" busybox:1.38.0 stat -c '%g' /socket)"
else
  group="$(stat -L -c '%g' "${socket}")"
fi

setting COMPOSE_FILE docker-compose.yml:docker-compose.docker-workloads.yml
[[ "${socket}" == /var/run/docker.sock ]] || setting DOCKER_SOCKET "${socket}"
setting DOCKER_GID "${group}"

"${DEPLOY_DIR}/scripts/bootstrap-secrets.sh"
