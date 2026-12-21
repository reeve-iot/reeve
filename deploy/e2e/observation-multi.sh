#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/../.." && pwd)"
COMPOSE=(docker compose -p deploy
  -f "${REPO_ROOT}/deploy/docker-compose.yml"
  -f "${REPO_ROOT}/deploy/docker-compose.multi.yml"
  -f "${REPO_ROOT}/deploy/docker-compose.observation.yml")

export COMPOSE_PROJECT_NAME=deploy
POOL_ID="observation"
POOL_IMAGE="deploy-plugin-pool:observation"
POOL_CONTAINER="deploy-observation-pool"
POOL_TYPE_ID="plugin-pool"
REPLICAS=(backend backend2 backend3)
PORTS=(8080 8081 8082)
PLUGIN_TYPE_ID="observer-fixture"
FIXTURE_VERSION="1.0.0"
WORKLOAD_ID="observer-fixture-adapter"
DEVICE_ID="kitchen"
SECOND_DEVICE_ID="hallway"
SECOND_DEVICE_VALUE=4242
WORK_DIR="$(mktemp -d)"
JAR="${WORK_DIR}/session.jar"
ADAPTER_IN="${WORK_DIR}/adapter.in"
ADAPTER_OUT="${WORK_DIR}/adapter.out"
KEEP_UP="${OBS_E2E_KEEP_UP:-false}"
OWN_STACK="${OBS_E2E_I_OWN_THIS_STACK:-false}"
TEARDOWN=false
CLEANED=false
GENERATED_ENV=""
GENERATED_SECRETS=()
export WORKLOADS_OBSERVATION_FOLLOWER_POLL_MS="${OBS_E2E_FOLLOWER_POLL_MS:-10000}"

fail() { echo "FAIL: $*" >&2; exit 1; }
step() { echo; echo "==> $*"; }
redis_cli() { "${COMPOSE[@]}" exec -T redis sh -c 'REDISCLI_AUTH="$(cat /run/secrets/redis_password)" exec redis-cli "$@"' sh "$@"; }
api()  { printf 'http://127.0.0.1:%s' "${PORTS[$1]}"; }

dump_diagnostics() {
  echo
  echo "---- observation health on each replica ----"
  for i in 0 1 2; do
    echo "-- ${REPLICAS[$i]} $(api "$i")"
    curl -sf -m 10 -b "${JAR}" "$(api "$i")/health/details" \
      | jq -r '.checks[] | select(.name == "observation-replication") | "\(.status): \(.description)"' || echo "(unreachable)"
  done

  if [[ -n "${WORKLOAD_INSTANCE_ID:-}" ]]; then
    local tag="${WORKLOAD_INSTANCE_ID//-/}"
    echo "---- observation keys for {${tag}} ----"
    redis_cli --scan --pattern "reeve:workload:obs:{${tag}}*" 2>/dev/null || true
    echo "---- observation chain as XRANGE sees it ----"
    redis_cli XRANGE "reeve:workload:obs:{${tag}}" - + 2>/dev/null || true
    echo "---- the instance's cursor hash ----"
    redis_cli HGETALL "reeve:workload:obs:{${tag}}:cur" 2>/dev/null || true
  fi

  echo "---- adapter transcript ----"
  cat "${ADAPTER_OUT}" 2>/dev/null || true
}

cleanup() {
  local status="${1:-$?}"
  set +e
  if [[ "${CLEANED}" == "true" ]]; then exit "${status}"; fi
  CLEANED=true
  if [[ ${status} -ne 0 && "${TEARDOWN}" == "true" ]]; then dump_diagnostics; fi
  if [[ -n "${ADAPTER_PID:-}" ]]; then
    if [[ -n "${ADAPTER_FD:-}" ]]; then
      ( trap '' PIPE; echo quit >&"${ADAPTER_FD}" ) >/dev/null 2>&1
      exec {ADAPTER_FD}>&- 2>/dev/null
    fi
    ( sleep 10; kill -9 "${ADAPTER_PID}" ) >/dev/null 2>&1 &
    local killer=$!
    wait "${ADAPTER_PID}" >/dev/null 2>&1
    kill "${killer}" >/dev/null 2>&1
    wait "${killer}" >/dev/null 2>&1
  fi
  if [[ "${TEARDOWN}" != "true" ]]; then
    echo "the deploy stack was never claimed by this run; leaving it exactly as it was."
  elif [[ "${KEEP_UP}" == "true" ]]; then
    echo "OBS_E2E_KEEP_UP=true: leaving the stack up."
    if [[ ${#GENERATED_SECRETS[@]} -gt 0 ]]; then
      echo "and leaving the generated files in ${REPO_ROOT}/deploy/secrets behind with it -- they hold this run's credentials; delete them when done."
    fi
  else
    step "tearing the stack down"
    docker rm -f --volumes "${POOL_CONTAINER}" >/dev/null 2>&1
    "${COMPOSE[@]}" down -v --remove-orphans >/dev/null 2>&1
    if [[ -n "${GENERATED_ENV}" ]]; then rm -f "${GENERATED_ENV}"; fi
    if [[ ${#GENERATED_SECRETS[@]} -gt 0 ]]; then rm -f "${GENERATED_SECRETS[@]}"; fi
  fi
  rm -rf "${WORK_DIR}"
  exit "${status}"
}

trap cleanup EXIT
trap 'cleanup 130' INT
trap 'cleanup 143' TERM

BURST="${OBS_E2E_BURST:-200}"
SETTLE="${OBS_E2E_SETTLE_SECONDS:-1}"
ATTEMPTS="${OBS_E2E_SCENARIO1_ATTEMPTS:-4}"
whole() { [[ "$2" =~ ^[0-9]+$ ]] || fail "$1=$2 is not a whole number"; }
whole OBS_E2E_BURST "${BURST}"
whole OBS_E2E_SCENARIO1_ATTEMPTS "${ATTEMPTS}"
whole OBS_E2E_SETTLE_SECONDS "${SETTLE}"
(( BURST >= 2 )) || fail "OBS_E2E_BURST=${BURST} leaves no window for a catch-up to close; it must be at least 2"
(( ATTEMPTS >= 1 )) || fail "OBS_E2E_SCENARIO1_ATTEMPTS=${ATTEMPTS} would skip scenario 1 altogether; it must be at least 1"
WINDOW="${OBS_E2E_MIN_WINDOW:-$((BURST / 2))}"
whole OBS_E2E_MIN_WINDOW "${WINDOW}"
(( WINDOW >= 1 )) || fail "OBS_E2E_MIN_WINDOW=${WINDOW} is a bar every catch-up clears; it must be at least 1"
(( WINDOW <= BURST )) || fail "OBS_E2E_MIN_WINDOW=${WINDOW} is more than the ${BURST} frames a burst sends; no catch-up could reach it"
PRIMED=$((BURST + 1))
MARKER_BASE=$((BURST + 100))

for tool in docker jq curl dotnet python3 oras tar; do
  command -v "${tool}" >/dev/null || fail "${tool} is required"
done

deploy_project_status() {
  local listing
  listing="$(docker compose ls -a --format json 2>/dev/null)" || return 1
  jq -r 'first((if type == "array" then .[] else . end | select(.Name == "deploy") | .Status)) // ""' <<<"${listing}"
}
deploy_volumes() {
  local labelled all
  labelled="$(docker volume ls -q --filter label=com.docker.compose.project=deploy 2>/dev/null)" || return 1
  all="$(docker volume ls -q 2>/dev/null)" || return 1
  { printf '%s\n' "${labelled}"; grep -E '^deploy_' <<<"${all}" || true; } | sed '/^$/d' | sort -u | tr '\n' ' '
}

step "checking that no deploy stack of somebody else's is already here"
PROJECT_STATUS="$(deploy_project_status)" \
  || fail "docker could not be asked whether a compose project named 'deploy' exists; refusing to run, because this run ends in 'down -v' and an unanswered question is not an absence"
EXISTING_VOLUMES="$(deploy_volumes)" \
  || fail "docker could not be asked which 'deploy' volumes exist; refusing to run, because this run ends in 'down -v' and an unanswered question is not an absence"
if [[ -n "${PROJECT_STATUS}" || -n "${EXISTING_VOLUMES// /}" ]]; then
  if [[ "${OWN_STACK}" != "true" ]]; then
    {
      echo "a compose project named 'deploy' is already installed on this machine:"
      if [[ -n "${PROJECT_STATUS}" ]]; then echo "  project: ${PROJECT_STATUS}"; fi
      if [[ -n "${EXISTING_VOLUMES// /}" ]]; then echo "  volumes: ${EXISTING_VOLUMES}"; fi
      echo "This run ends with 'docker compose -p deploy down -v', which DELETES those volumes: the Postgres,"
      echo "Redis, plugin and broker state of an install made the way README.md describes."
    } >&2
    fail "refusing to run; set OBS_E2E_I_OWN_THIS_STACK=true only if that stack is yours to destroy"
  fi
  echo "    OBS_E2E_I_OWN_THIS_STACK=true: adopting the existing deploy stack, and destroying it at the end"
else
  echo "    nothing named deploy is here yet"
fi
TEARDOWN=true

SECRET_DIR="${REPO_ROOT}/deploy/secrets"
SECRETS_COMPLETE=true
for name in postgres-password jwt-signing-key bootstrap-admin-password oidc-state-signing-key redis-password cluster-ask-key; do
  [[ -f "${SECRET_DIR}/${name}" ]] || SECRETS_COMPLETE=false
done
if [[ "${SECRETS_COMPLETE}" == true ]]; then
  echo "    deploy/secrets is already complete; leaving the secrets as they are"
  echo "    (set E2E_ADMIN_PASSWORD to the content of deploy/secrets/bootstrap-admin-password)"
else
  step "writing deploy/secrets (missing or incomplete)"
  for name in postgres-password jwt-signing-key bootstrap-admin-password oidc-state-signing-key redis-password cluster-ask-key; do
    [[ -e "${SECRET_DIR}/${name}" ]] || GENERATED_SECRETS+=("${SECRET_DIR}/${name}")
  done
  bash "${REPO_ROOT}/deploy/scripts/bootstrap-secrets.sh" >/dev/null
  E2E_ADMIN_PASSWORD="Obs$(python3 -c 'import secrets; print(secrets.token_urlsafe(18).replace("-", "x").replace("_", "y"))')!9"
  printf '%s\n' "${E2E_ADMIN_PASSWORD}" >"${SECRET_DIR}/bootstrap-admin-password"
  export E2E_ADMIN_PASSWORD
  export E2E_BOOTSTRAP_NEW_PASSWORD="${E2E_ADMIN_PASSWORD}Z"
fi
if [[ ! -f "${REPO_ROOT}/deploy/.env" ]]; then
  step "writing deploy/.env from .env.example (none present)"
  cp "${REPO_ROOT}/deploy/.env.example" "${REPO_ROOT}/deploy/.env"
  GENERATED_ENV="${REPO_ROOT}/deploy/.env"
fi

step "building the fixture plugin and the adapter"
dotnet publish "${REPO_ROOT}/backend/tests/Fixtures/PluginWithObserver/PluginWithObserver.csproj" \
  -c Release -o "${WORK_DIR}/plugin-build" -m:1 >"${WORK_DIR}/plugin-build.log" 2>&1 \
  || { tail -30 "${WORK_DIR}/plugin-build.log"; fail "the fixture plugin did not build"; }
dotnet publish "${REPO_ROOT}/tools/obs-e2e-adapter/Reeve.ObsE2eAdapter.csproj" \
  -c Release -o "${WORK_DIR}/adapter" -m:1 >"${WORK_DIR}/adapter-build.log" 2>&1 \
  || { tail -30 "${WORK_DIR}/adapter-build.log"; fail "the adapter did not build"; }

ARTIFACT_DIR="${WORK_DIR}/artifact"
mkdir -p "${ARTIFACT_DIR}"
cp "${WORK_DIR}/plugin-build/PluginWithObserver.dll" "${ARTIFACT_DIR}/"
FIXTURE_SHA256="$(sha256sum "${ARTIFACT_DIR}/PluginWithObserver.dll" | cut -d' ' -f1)"
tar -C "${ARTIFACT_DIR}" -cf "${ARTIFACT_DIR}/layer.tar" PluginWithObserver.dll
jq -n --arg sdk "$(sed -n 's:.*<ReeveSdkVersion>\(.*\)</ReeveSdkVersion>.*:\1:p' "${REPO_ROOT}/Directory.Packages.props")" --arg id "${PLUGIN_TYPE_ID}" --arg version "${FIXTURE_VERSION}" --arg sha "${FIXTURE_SHA256}" --arg workload "${WORKLOAD_ID}" '{
  pluginTypeId: $id,
  displayName: "Observer Fixture",
  version: $version,
  dllAssetName: "PluginWithObserver.dll",
  minSdkVersion: $sdk,
  sha256: $sha,
  permissions: [
    { code: "workloads.deploy", required: true },
    { code: "workloads.command", required: true },
    { code: "http.endpoints", required: true }
  ],
  deployment: {
    schemaVersion: 1,
    workloads: [
      {
        id: $workload,
        displayName: "Observer Fixture Adapter",
        image: {
          ref: "registry.invalid/reeve/observer-fixture-adapter",
          digest: "sha256:0000000000000000000000000000000000000000000000000000000000000000"
        },
        kind: "single-node",
        health: { mode: "adapter-session" },
        extensions: { reeve: { protocol: { version: "1", minSupported: "1" } } }
      }
    ]
  }
}' >"${ARTIFACT_DIR}/reeve-plugin.json"

step "declaring the fixture"
SDK_VERSION="$(sed -n 's:.*<ReeveSdkVersion>\(.*\)</ReeveSdkVersion>.*:\1:p' "${SCRIPT_DIR}/../../Directory.Packages.props")"
[[ -n "${SDK_VERSION}" ]] || fail "ReeveSdkVersion is not set in Directory.Packages.props"
dotnet tool install Reeve.PluginDev --version "${SDK_VERSION}" --tool-path "${WORK_DIR}/plugindev" --add-source https://api.nuget.org/v3/index.json >"${WORK_DIR}/tool-install.log" 2>&1 \
  || { tail -30 "${WORK_DIR}/tool-install.log" >&2; fail "Reeve.PluginDev ${SDK_VERSION} did not install"; }
"${WORK_DIR}/plugindev/reeve-plugindev" declare --manifest "${ARTIFACT_DIR}/reeve-plugin.json" \
  || fail "declare refused the fixture"

step "building the backend image"
"${COMPOSE[@]}" build backend >"${WORK_DIR}/image-build.log" 2>&1 \
  || { tail -40 "${WORK_DIR}/image-build.log"; fail "the backend image did not build"; }

step "building the plugin pool image from the same sources"
docker build --target plugin-pool -f "${REPO_ROOT}/backend/Dockerfile" -t "${POOL_IMAGE}" "${REPO_ROOT}" \
  >"${WORK_DIR}/pool-image-build.log" 2>&1 \
  || { tail -40 "${WORK_DIR}/pool-image-build.log"; fail "the plugin pool image did not build"; }

step "bringing the three replicas up"
"${COMPOSE[@]}" up -d --wait timescaledb redis
"${COMPOSE[@]}" up -d --no-deps registry backend backend2 backend3
REGISTRY_PORT="$("${COMPOSE[@]}" port registry 5000 | sed 's/.*://')"
[[ -n "${REGISTRY_PORT}" ]] || fail "registry publishes no port for 5000"
for i in 0 1 2; do
  PORTS[$i]="$("${COMPOSE[@]}" port "${REPLICAS[$i]}" 8080 | sed 's/.*://')"
  [[ -n "${PORTS[$i]}" ]] || fail "${REPLICAS[$i]} publishes no port for 8080"
done

CALL_BODY=""
CALL_STATUS="000"
call() {
  local method="$1" replica="$2" path="$3" body="${4:-}" out="${WORK_DIR}/call.body" err="${WORK_DIR}/call.err"
  local args=(-sS -m 120 -o "${out}" -w '%{http_code}' -b "${JAR}" -X "${method}" -H 'Content-Type: application/json')
  if [[ -n "${body}" ]]; then args+=(-d "${body}"); fi
  : >"${out}"
  CALL_STATUS="$(curl "${args[@]}" "$(api "${replica}")${path}" 2>"${err}" || true)"
  CALL_STATUS="${CALL_STATUS:-000}"
  CALL_BODY="$(cat "${out}")"
  if [[ "${CALL_STATUS}" == "000" ]]; then CALL_BODY="$(cat "${err}")"; fi
}
expect_status() {
  [[ "${CALL_STATUS}" == "$1" ]] || fail "$2: HTTP ${CALL_STATUS}, expected $1: ${CALL_BODY}"
}

wait_ready() {
  local name="$1" port="$2" started=${SECONDS} deadline=$((SECONDS + 300))
  until curl -sf -o /dev/null -m 5 "http://127.0.0.1:${port}/health/ready"; do
    (( SECONDS < deadline )) || fail "${name} never reported ready on ${port}"
    sleep 3
  done
  echo "    ${name} ready on ${port} after $((SECONDS - started))s"
}

started_at() { docker inspect -f '{{.State.StartedAt}}' "$("${COMPOSE[@]}" ps -q "$1")" 2>/dev/null || true; }

for i in 0 1 2; do wait_ready "${REPLICAS[$i]}" "${PORTS[$i]}"; done

step "opening an admin session on replica 1"
E2E_API_BASE_URL="$(api 0)" "${SCRIPT_DIR}/admin-session.sh" "${JAR}" >/dev/null

step "configuring the manual provider and pointing its gateway at the local adapter"
curl -sf -o /dev/null -b "${JAR}" -X PUT "$(api 0)/api/integrations/workload-orchestrator/providers/manual" \
  -H 'Content-Type: application/json' \
  -d '{"externalGatewayUrl":"ws://127.0.0.1:'"${PORTS[0]}"'"}' \
  || fail "the manual provider entry was refused"

step "pointing the orchestrator at the manual provider"
curl -sf -o /dev/null -b "${JAR}" -X PUT "$(api 0)/api/integrations/workload-orchestrator/selection" \
  -H 'Content-Type: application/json' \
  -d '{"provider":"manual","mirrors":[]}' \
  || fail "the provider selection was refused"

step "deploying the plugin pool on the manual provider"
call POST 0 "/api/applications/types/${POOL_TYPE_ID}/preview" '{}'
expect_status 200 "previewing the pool"
POOL_FINGERPRINT="$(jq -r '.requirementsFingerprint // empty' <<<"${CALL_BODY}")"
[[ -n "${POOL_FINGERPRINT}" ]] || fail "the pool preview holds no requirements fingerprint: ${CALL_BODY}"
call POST 0 /api/plugins/pools "$(jq -nc --arg id "${POOL_ID}" --arg fp "${POOL_FINGERPRINT}" \
  '{id: $id, name: "Observation pool", parameters: {}, requirementsFingerprint: $fp}')"
expect_status 201 "deploying the pool"
deadline=$((SECONDS + 120))
while :; do
  POOL_WORKLOAD_ID="$(curl -sf -b "${JAR}" "$(api 0)/api/workloads" \
    | jq -r --arg m "${POOL_TYPE_ID}" 'first(.instances[] | select(.pluginTypeId == $m) | .id) // empty')"
  [[ -n "${POOL_WORKLOAD_ID}" ]] && break
  (( SECONDS < deadline )) || fail "the pool's workload instance never appeared"
  sleep 3
done

step "starting the pool with the token Reeve gives its workload"
call POST 0 "/api/workloads/${POOL_WORKLOAD_ID}/artifacts/reveal?format=env"
expect_status 200 "revealing the pool's artifact"
POOL_TOKEN="$(jq -r '.. | strings' <<<"${CALL_BODY}" | grep -o 'REEVE_POOL_TOKEN=rpt_[A-Za-z0-9_-]*' | head -n 1 | cut -d= -f2)"
CALL_BODY=""
: >"${WORK_DIR}/call.body"
[[ "${POOL_TOKEN}" == rpt_* ]] || fail "the pool's artifact holds no pool token"
docker rm -f "${POOL_CONTAINER}" >/dev/null 2>&1 || true
REEVE_POOL_TOKEN="${POOL_TOKEN}" docker run --detach --init --restart unless-stopped --name "${POOL_CONTAINER}" \
  --network "${COMPOSE_PROJECT_NAME}_default" \
  --env "REEVE_POOL_ID=${POOL_ID}" --env "REEVE_POOL_URL=http://backend:8080" --env REEVE_POOL_TOKEN \
  --env "REEVE_POOL_FILES_DIR=/var/lib/reeve" --env "REEVE_POOL_SILO_PORT=11111" --env "REEVE_POOL_GATEWAY_PORT=30000" --env "REEVE_POOL_HEALTH_PORT=8081" \
  --env "XDG_CACHE_HOME=/tmp/.cache" \
  "${POOL_IMAGE}" >/dev/null || fail "the pool container did not start"
unset POOL_TOKEN
deadline=$((SECONDS + 120))
until call GET 0 /api/plugins/pools && [[ "${CALL_STATUS}" == "200" ]] \
    && [[ "$(jq -r --arg id "${POOL_ID}" '[.[] | select(.id == $id and .connected)] | length' <<<"${CALL_BODY}")" == "1" ]]; do
  (( SECONDS < deadline )) || { docker logs --tail 40 "${POOL_CONTAINER}" >&2 || true; fail "the pool ${POOL_ID} never connected: ${CALL_BODY}"; }
  sleep 3
done
call POST 0 "/api/plugins/pools/${POOL_ID}/default"
expect_status 204 "making the pool the default"

step "publishing the fixture to the stack's registry"
( cd "${ARTIFACT_DIR}" && oras push --plain-http "127.0.0.1:${REGISTRY_PORT}/reeve-e2e/observer-fixture:${FIXTURE_VERSION}" \
    --config reeve-plugin.json:application/vnd.reeve.plugin.config.v1+json \
    layer.tar:application/vnd.reeve.plugin.layer.v1.tar ) >"${WORK_DIR}/oras.log" 2>&1 \
  || { cat "${WORK_DIR}/oras.log"; fail "the fixture could not be pushed to the registry"; }

step "adding the registry as a repository"
call POST 0 /api/plugins/repositories \
  '{"slug":"registry:5000/reeve-e2e/observer-fixture","displayName":"Observation fixture","provider":"Oci"}'
expect_status 201 "adding the repository"
FIXTURE_REPOSITORY_ID="$(jq -r '.id // empty' <<<"${CALL_BODY}")"
[[ -n "${FIXTURE_REPOSITORY_ID}" ]] || fail "the repository answer holds no id: ${CALL_BODY}"

step "syncing the repository"
call POST 0 "/api/plugins/repositories/${FIXTURE_REPOSITORY_ID}/sync"
expect_status 204 "syncing the repository"
call GET 0 "/api/plugins/repositories/${FIXTURE_REPOSITORY_ID}/releases"
expect_status 200 "listing the releases"
if [[ "$(jq -r --arg v "${FIXTURE_VERSION}" '[.[] | select(.version == $v)] | length' <<<"${CALL_BODY}")" != "1" ]]; then
  echo "the releases hold: ${CALL_BODY}" >&2
  call GET 0 /api/plugins/repositories
  jq -r --arg id "${FIXTURE_REPOSITORY_ID}" '.[] | select(.id == $id) | .lastSyncError // empty | "lastSyncError: \(.)"' <<<"${CALL_BODY}" >&2 || true
  "${COMPOSE[@]}" logs backend 2>&1 | grep 'Plugin OCI sync' >&2 || true
  fail "the repository does not hold version ${FIXTURE_VERSION}"
fi

step "installing the fixture, granting its three permissions and acknowledging the workload consent"
call POST 0 "/api/plugins/repositories/${FIXTURE_REPOSITORY_ID}/install" "$(jq -nc --arg v "${FIXTURE_VERSION}" '{
  version: $v,
  displayName: "Observer Fixture",
  isEnabled: true,
  grantedPermissions: ["workloads.deploy", "workloads.command", "http.endpoints"],
  workloadConsentAcknowledged: true,
  acknowledgedAnomalies: ["unsigned_install"]
}')"
expect_status 201 "installing the fixture"
[[ "$(jq -r '.requiresRestart' <<<"${CALL_BODY}")" != "true" ]] || fail "the install asks for a restart: ${CALL_BODY}"
[[ "$(jq -r '.artifactRejectedReason // empty' <<<"${CALL_BODY}")" == "" ]] || fail "the artifact was rejected: ${CALL_BODY}"
[[ "$(jq -r '.hostUpgradeReason // empty' <<<"${CALL_BODY}")" == "" ]] || fail "the install needs a host upgrade: ${CALL_BODY}"

step "creating the fixture's instance"
call POST 0 /api/plugins/instances "$(jq -nc --arg t "${PLUGIN_TYPE_ID}" \
  '{pluginTypeId: $t, displayName: "Observer Fixture", isEnabled: true, config: {}}')"
expect_status 201 "creating the instance"

step "waiting for the workload instance the fixture declares"
deadline=$((SECONDS + 180))
while :; do
  WORKLOAD_INSTANCE_ID="$(curl -sf -b "${JAR}" "$(api 0)/api/workloads" \
    | jq -r --arg m "${PLUGIN_TYPE_ID}" --arg w "${WORKLOAD_ID}" \
        'first(.instances[] | select(.pluginTypeId == $m and .workloadId == $w) | .id) // empty')"
  [[ -n "${WORKLOAD_INSTANCE_ID}" ]] && break
  (( SECONDS < deadline )) || fail "the fixture's workload instance never appeared"
  sleep 3
done
echo "    workload instance ${WORKLOAD_INSTANCE_ID}"

wait_fixture_running() {
  for i in 0 1 2; do
    local deadline=$((SECONDS + 180))
    until curl -sf -o /dev/null -m 10 -b "${JAR}" "$(api "$i")/api/plugins/${PLUGIN_TYPE_ID}/state"; do
      (( SECONDS < deadline )) || fail "the fixture never started on replica $((i + 1))"
      sleep 3
    done
    echo "    ${REPLICAS[$i]} is running the fixture"
  done
}

step "waiting for the fixture to be running on every replica"
wait_fixture_running

step "minting the gateway token"
REEVE_WORKLOAD_TOKEN="$(curl -sf -b "${JAR}" -X POST \
  "$(api 0)/api/workloads/${WORKLOAD_INSTANCE_ID}/rotate-token" | jq -r '.rawToken // empty')"
[[ "${REEVE_WORKLOAD_TOKEN}" == rwt_* ]] || fail "no rwt_ token came back"

step "starting the adapter against replica 1"
mkfifo "${ADAPTER_IN}"
export REEVE_GATEWAY_URL="ws://127.0.0.1:${PORTS[0]}/ws/workloads/${WORKLOAD_INSTANCE_ID}"
export REEVE_WORKLOAD_TOKEN
export REEVE_INSTANCE_ID="${WORKLOAD_INSTANCE_ID}"
export REEVE_SPEC_HASH="obs-e2e"
export REEVE_APP_VERSION="0.0.0-e2e"
dotnet "${WORK_DIR}/adapter/obs-e2e-adapter.dll" <"${ADAPTER_IN}" >"${ADAPTER_OUT}" 2>&1 &
ADAPTER_PID=$!
exec {ADAPTER_FD}>"${ADAPTER_IN}"

adapter() {
  ( trap '' PIPE; echo "$*" >&"${ADAPTER_FD}" ) 2>/dev/null \
    || fail "the adapter is gone; could not send: $*"
}

await_adapter() {
  local pattern="$1" want="${2:-1}" deadline=$((SECONDS + ${3:-60}))
  until (( $(grep -cE "${pattern}" "${ADAPTER_OUT}") >= want )); do
    (( SECONDS < deadline )) || { cat "${ADAPTER_OUT}"; fail "the adapter printed /${pattern}/ fewer than ${want} times"; }
    sleep 1
  done
}
await_adapter '^ok connect ' 1 60

plugin_state() {
  curl -sf -b "${JAR}" "$(api "$1")/api/plugins/${PLUGIN_TYPE_ID}/state"
}

translate_on() {
  curl -sf -b "${JAR}" -X POST "$(api "$1")/api/plugins/${PLUGIN_TYPE_ID}/translate" \
    -H 'Content-Type: application/json' \
    -d "{\"externalId\":\"${DEVICE_ID}\",\"instanceId\":\"${WORKLOAD_INSTANCE_ID}\"}"
}

value_on() { plugin_state "$1" | jq -r --arg d "${DEVICE_ID}" '.sensors[$d] // empty'; }

await_value() {
  local replica="$1" want="$2" deadline=$((SECONDS + ${3:-60}))
  until [[ "$(value_on "${replica}")" == "${want}" ]]; do
    (( SECONDS < deadline )) || fail "replica $((replica + 1)) never reached ${DEVICE_ID}=${want} (has '$(value_on "${replica}")')"
    sleep 1
  done
}

observation_on() {
  local source_id
  source_id="$(curl -sf -b "${JAR}" "$(api "$1")/api/devices/sources" \
    | jq -r --arg d "${DEVICE_ID}" 'first(.[] | select(.externalId == $d) | .deviceSourceId) // empty')"
  [[ -n "${source_id}" ]] || return 0
  curl -sf -b "${JAR}" "$(api "$1")/api/devices/sources/${source_id}" \
    | jq -c --arg w "${WORKLOAD_INSTANCE_ID}" 'first(.workloadObservation[] | select(.workloadInstanceId == $w)) // empty'
}

await_complete() {
  local replica="$1" deadline=$((SECONDS + ${2:-180}))
  until [[ "$(observation_on "${replica}" | jq -r '.complete // empty')" == "true" ]]; do
    (( SECONDS < deadline )) || fail "replica $((replica + 1)) never reported the instance complete"
    sleep 2
  done
}

step "priming the stream with a discovered device and state frames"
adapter "discover ${DEVICE_ID}"
await_adapter "^ok discover ${DEVICE_ID} enqueued 1$" 1 30
adapter "emit ${DEVICE_ID} 5"
await_adapter "^ok emit ${DEVICE_ID} 5 enqueued 5$" 1 30
adapter "state ${DEVICE_ID} ${PRIMED}"
await_adapter "^ok state ${DEVICE_ID} ${PRIMED} enqueued 1$" 1 30
for i in 0 1 2; do await_value "$i" "${PRIMED}" 180; done
for i in 0 1 2; do await_complete "$i" 240; done
echo "    every replica holds ${DEVICE_ID}=${PRIMED} and reads the instance complete"

step "SCENARIO 1: CatchUpAsync on a non-owner"
attempt_scenario_one() {
  local marker="$1" replica answer before held fetched translated deadline
  CONCLUSIVE=true
  WHY=""
  adapter "emit ${DEVICE_ID} ${BURST}"
  await_adapter "^ok emit ${DEVICE_ID} ${BURST} enqueued ${BURST}$" "${attempt}" 60
  adapter "state ${DEVICE_ID} ${marker}"
  await_adapter "^ok state ${DEVICE_ID} ${marker} enqueued 1$" 1 30
  await_value 0 "${marker}" 180
  sleep "${SETTLE}"
  echo "    replica 1 (the owner) holds ${DEVICE_ID}=${marker}; commanding the non-owners now"

  for replica in 1 2; do
    answer="$(translate_on "${replica}")"
    echo "    replica $((replica + 1)): ${answer}"
    [[ "$(jq -r '.availability' <<<"${answer}")" == "Replicated" ]] \
      || fail "replica $((replica + 1)) did not read its view as Replicated"
    [[ "$(jq -r '.complete' <<<"${answer}")" == "true" ]] \
      || fail "replica $((replica + 1)) read its view as incomplete"
    [[ "$(jq -r '.outcome' <<<"${answer}")" == "Completed" ]] \
      || fail "replica $((replica + 1)) did not get a correlated command response"
    held="$(jq -r '.value' <<<"${answer}")"
    translated="$(jq -r '.responsePayload | fromjson | .value' <<<"${answer}")"

    before="$(jq -r '.valueBefore // "none"' <<<"${answer}")"
    fetched=$(( $(jq -r '.applied' <<<"${answer}") - $(jq -r '.appliedBefore' <<<"${answer}") ))
    if (( fetched >= WINDOW )); then
      echo "    replica $((replica + 1)): CatchUpAsync fetched ${fetched} frames in one call, ${before} -> ${held}"
      [[ "${translated}" =~ ^[0-9]+$ ]] \
        || fail "replica $((replica + 1)) commanded with ${translated}, which is not a value at all"
      [[ "${translated}" != "${before}" ]] \
        || fail "replica $((replica + 1)) commanded with ${translated}, the value it already held before CatchUpAsync fetched ${fetched} frames"
      if [[ "${translated}" != "${marker}" ]] && { (( translated < 1 )) || (( translated > BURST )); }; then
        fail "replica $((replica + 1)) commanded with ${translated}, which the owner never emitted this attempt (1..${BURST}, or ${marker})"
      fi
    else
      CONCLUSIVE=false
      WHY="replica $((replica + 1)) had only ${fetched} frames left to fetch, under the ${WINDOW} a proof needs"
    fi

    deadline=$((SECONDS + 60))
    while [[ "${held}" != "${marker}" ]]; do
      (( SECONDS < deadline )) \
        || fail "replica $((replica + 1)) never caught up to ${marker}, stopping at ${held}"
      held="$(jq -r '.value' <<<"$(translate_on "${replica}")")"
    done
  done
  [[ "${CONCLUSIVE}" == "true" ]]
}

attempt=0
until (( attempt >= ATTEMPTS )); do
  attempt=$((attempt + 1))
  marker=$((MARKER_BASE + attempt))
  if attempt_scenario_one "${marker}"; then
    echo "    SCENARIO 1 PASSED: one call fetched at least ${WINDOW} frames on each non-owner, and both"
    echo "    ended on the owner's ${marker}"
    break
  fi
  (( attempt < ATTEMPTS )) \
    || fail "no attempt of ${ATTEMPTS} left a catch-up ${WINDOW} frames to fetch; last: ${WHY}"
  echo "    inconclusive: ${WHY}; retrying with a fresh burst"
done

step "SCENARIO 2: rolling restart"
for i in 0 1 2; do
  echo "    restarting ${REPLICAS[$i]}"
  was="$(started_at "${REPLICAS[$i]}")"
  "${COMPOSE[@]}" restart "${REPLICAS[$i]}"
  [[ "$(started_at "${REPLICAS[$i]}")" != "${was}" ]] \
    || fail "${REPLICAS[$i]} reports the same start time as before the restart"
  wait_ready "${REPLICAS[$i]}" "${PORTS[$i]}"
done

await_adapter '^session established$' 2 180
wait_fixture_running
adapter "discover ${SECOND_DEVICE_ID}"
await_adapter "^ok discover ${SECOND_DEVICE_ID} enqueued 1$" 1 30
adapter "state ${SECOND_DEVICE_ID} ${SECOND_DEVICE_VALUE}"
await_adapter "^ok state ${SECOND_DEVICE_ID} ${SECOND_DEVICE_VALUE} enqueued 1$" 1 30
adapter "state ${DEVICE_ID} 77"
await_adapter "^ok state ${DEVICE_ID} 77 enqueued 1$" 1 30
for i in 0 1 2; do await_value "$i" 77 240; done
for i in 0 1 2; do await_complete "$i" 240; done

for i in 0 1 2; do
  health="$(curl -sf "$(api "$i")/health/details" \
    | jq -r '.checks[] | select(.name == "observation-replication") | .status')"
  [[ "${health}" == "Healthy" ]] || fail "replica $((i + 1)) reports observation-replication ${health}"

  observation="$(observation_on "$i")"
  [[ -n "${observation}" ]] || fail "replica $((i + 1)) has no device source for ${DEVICE_ID}"
  echo "    replica $((i + 1)): health=${health} ${observation}"
  want="Replicated"
  if (( i == 0 )); then want="Local"; fi
  availability="$(jq -r '.availability' <<<"${observation}")"
  [[ "${availability}" == "${want}" ]] \
    || fail "replica $((i + 1)) reads its view of the instance ${availability}, not ${want}"
  [[ "$(jq -r '.complete' <<<"${observation}")" == "true" ]] \
    || fail "replica $((i + 1)) reports the instance incomplete after the rolling restart"
done

expected="$(jq -Scn --arg d "${DEVICE_ID}" --arg s "${SECOND_DEVICE_ID}" --argjson v "${SECOND_DEVICE_VALUE}" \
  '{($d): 77, ($s): $v}')"
reference=""
for i in 0 1 2; do
  sensors="$(plugin_state "$i" | jq -Sc '.sensors')"
  echo "    replica $((i + 1)) sensors: ${sensors}"
  if (( i == 0 )); then
    [[ "${sensors}" == "${expected}" ]] \
      || fail "the owner holds ${sensors}; the adapter emitted ${expected}"
    reference="${sensors}"
  fi
  [[ "${sensors}" == "${reference}" ]] \
    || fail "replica $((i + 1)) holds ${sensors}; replica 1 holds ${reference}"
done
echo "    SCENARIO 2 PASSED: every replica complete and holding ${expected}"

echo
echo "BOTH SCENARIOS PASSED"
echo "  scenario 1: attempt ${attempt} of ${ATTEMPTS} proved it, each non-owner catch-up fetching at least"
echo "              ${WINDOW} frames of a ${BURST}-frame burst and commanding on what it fetched"
echo "  scenario 2: three replicas restarted one at a time, each complete, and agreeing on ${expected}"
