#!/usr/bin/env bash

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEPLOY_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
COMPOSE_FILE="${DEPLOY_DIR}/docker-compose.yml"
ENV_FILE="${DEPLOY_DIR}/.env"
EXAMPLE_ENV="${DEPLOY_DIR}/demo.env.example"
PROJECT="${SMOKE_PROJECT:-reeve-smoke}"

usage() {
  cat <<'USAGE'
Quick Start smoke test (Frontend service in default docker-compose).

Boots the default compose stack and curls the URLs that an operator would hit
after running `docker compose up -d` for the first time. Exits non-zero if a
service does not become healthy or any check fails, so it can be wired into CI
or run manually.

THE STACK IS DESTROYED WHEN THE SCRIPT EXITS: unless --keep is passed, it runs
`docker compose down -v`, which deletes the stack's containers AND its volumes
(the database). It runs as its own Compose project, "reeve-smoke"
(override with SMOKE_PROJECT), so it never touches a stack started with a plain
`docker compose up -d`; that stack's ports must be free while this one runs.

Usage:
  ./deploy/scripts/smoke-quickstart.sh           # uses deploy/.env (creates from demo.env.example if missing)
  ./deploy/scripts/smoke-quickstart.sh --build   # images built from this checkout instead of the published ones
  ./deploy/scripts/smoke-quickstart.sh --keep    # leave the stack and its volumes in place after the test

Verifies:
  - GET http://localhost:5173               -> 200 with <title>Reeve
  - GET http://localhost:5173/healthz       -> 200 (nginx liveness)
  - GET http://localhost:5173/api/devices -> 401 (proxy reaches the backend, which requires auth)
  - GET http://localhost:5173/settings/tokens -> 200 with the SPA shell (deep link / try_files)
USAGE
}

BUILD=0
KEEP=0

for arg in "$@"; do
  case "${arg}" in
    --build)    BUILD=1 ;;
    --keep)     KEEP=1 ;;
    -h|--help)
      usage
      exit 0
      ;;
    *) echo "Unknown argument: ${arg}" >&2; exit 2 ;;
  esac
done

if [[ ! -f "${ENV_FILE}" ]]; then
  echo "[smoke] .env not found - copying ${EXAMPLE_ENV}"
  cp "${EXAMPLE_ENV}" "${ENV_FILE}"
fi

"${SCRIPT_DIR}/bootstrap-secrets.sh"

COMPOSE_ARGS=(-p "${PROJECT}" -f "${COMPOSE_FILE}")
UP_ARGS=(-d)
if [[ "${BUILD}" -eq 1 ]]; then
  export REEVE_VERSION=smoke
  COMPOSE_ARGS+=(-f "${DEPLOY_DIR}/docker-compose.build.yml")
  UP_ARGS+=(--build)
fi

compose() {
  docker compose "${COMPOSE_ARGS[@]}" "$@"
}

cleanup() {
  if [[ "${KEEP}" -eq 0 ]]; then
    echo "[smoke] tearing down project ${PROJECT} and deleting its volumes (pass --keep to leave it)"
    compose down -v >/dev/null 2>&1 || true
  else
    echo "[smoke] --keep set - leaving project ${PROJECT} running; remove it with: docker compose -p ${PROJECT} -f ${COMPOSE_FILE} down -v"
  fi
}
trap cleanup EXIT

echo "[smoke] starting compose project ${PROJECT}"
compose up "${UP_ARGS[@]}"

wait_for_healthy() {
  local service="$1"
  local deadline=$(( $(date +%s) + 90 ))
  echo -n "[smoke] waiting for service ${service} to become healthy"
  while true; do
    local container status
    container=$(compose ps -a -q "${service}" 2>/dev/null | head -n 1)
    if [[ -z "${container}" ]]; then
      status="missing"
    else
      status=$(docker inspect --format='{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "${container}" 2>/dev/null || echo "missing")
    fi
    case "${status}" in
      healthy|running) echo " - ${status}"; return 0 ;;
      missing|exited|dead) echo " - ${status}"; compose logs --tail 50 "${service}" || true; return 1 ;;
      *) ;;
    esac
    if [[ "$(date +%s)" -ge "${deadline}" ]]; then
      echo " - timed out (status=${status})"
      compose logs --tail 50 "${service}" || true
      return 1
    fi
    sleep 2
  done
}

wait_for_healthy timescaledb
wait_for_healthy frontend
sleep 5

check() {
  local name="$1"
  local url="$2"
  local expected="$3"
  local extra_grep="${4:-}"

  local body_file
  body_file=$(mktemp)
  local code
  code=$(curl -sS -o "${body_file}" -w "%{http_code}" "${url}" || true)
  local ok=1
  if [[ "${code}" != "${expected}" ]]; then
    ok=0
  fi
  if [[ -n "${extra_grep}" ]] && [[ "${ok}" -eq 1 ]] && ! grep -q "${extra_grep}" "${body_file}"; then
    ok=0
  fi
  if [[ "${ok}" -eq 1 ]]; then
    echo "[smoke] PASS  ${name}: HTTP ${code}"
    rm -f "${body_file}"
    return 0
  else
    echo "[smoke] FAIL  ${name}: expected HTTP ${expected}${extra_grep:+ with body matching '${extra_grep}'}, got HTTP ${code}" >&2
    head -c 400 "${body_file}" >&2 || true
    echo >&2
    rm -f "${body_file}"
    return 1
  fi
}

fail=0
check "root page"                 "http://localhost:5173"                200 "<title>Reeve" || fail=1
check "nginx /healthz"             "http://localhost:5173/healthz"        200 "ok"               || fail=1
check "/api proxy reaches backend" "http://localhost:5173/api/devices" 401            || fail=1
check "SPA deep-link fallback" "http://localhost:5173/settings/tokens" 200 "<div id=\"root\"" || fail=1

if [[ "${fail}" -eq 0 ]]; then
  echo "[smoke] all checks passed"
else
  echo "[smoke] one or more checks failed" >&2
  exit 1
fi
