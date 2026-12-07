#!/usr/bin/env bash

set -euo pipefail

repo="$(git -C "$(dirname "${BASH_SOURCE[0]}")" rev-parse --show-toplevel)"
cd "$repo"

VIRTUAL_DEVICES_VERSION="${VIRTUAL_DEVICES_VERSION:-1.0.1}"
SRC_REGISTRY="${SRC_REGISTRY:-ghcr.io}"
PLUGIN_REPO=reeve-iot/reeve-plugin-virtual-devices

slug="$(basename "$repo" | tr 'A-Z' 'a-z' | tr -c 'a-z0-9\n' '-' | cut -c1-24)-$(printf '%s' "$repo" | sha256sum | cut -c1-6)"
block="$(($(printf '%s' "$repo" | cksum | cut -d' ' -f1) % 300))"
export E2E_STACK_PREFIX="${E2E_STACK_PREFIX:-reeve-visual-${slug}}"
base="${VISUAL_PORT_BASE:-$((20000 + block * 12))}"
export COMPOSE_PROJECT_NAME="$E2E_STACK_PREFIX"
export BACKEND_PORT="$base" POSTGRES_PORT="$((base + 1))" MQTT_PORT="$((base + 2))" REDIS_PORT="$((base + 3))"
export MAILHOG_UI_PORT="$((base + 4))" MAILHOG_SMTP_PORT="$((base + 5))" JAEGER_UI_PORT="$((base + 6))" JAEGER_OTLP_PORT="$((base + 7))"
export MIRROR_PORT="$((base + 8))" SIMULATOR_PORT="$((base + 9))" VISUAL_PORT="$((base + 10))"
export MIRROR_CONTAINER="${E2E_STACK_PREFIX}-mirror"
BACKEND_IMAGE_REPO=reeve-visual-backend
export E2E_RATE_LIMIT_KEY_PREFIX="${E2E_RATE_LIMIT_KEY_PREFIX:-visual-${slug}}"
export DOCKER_GID="${DOCKER_GID:-$(stat -c '%g' /var/run/docker.sock)}"

backend_tag() {
  local files existing="" file blobs
  files="$(git ls-files -z --cached --others --exclude-standard -- backend Directory.Build.props Directory.Packages.props services/adapter-protocol \
    ':!backend/tests' | tr '\0' '\n')" || { echo "cannot list the backend sources to tag the image" >&2; return 1; }
  [[ -n "$files" ]] || { echo "no backend sources found to tag the image" >&2; return 1; }
  while IFS= read -r file; do
    if [[ -f "$file" ]]; then existing+="$file"$'\n'; fi
  done <<<"$files"
  blobs="$(printf '%s' "$existing" | git hash-object --stdin-paths)" || { echo "cannot hash the backend sources to tag the image" >&2; return 1; }
  printf '%s\n%s\n' "$existing" "$blobs" | sha256sum | cut -c1-12
}

print_env() {
  cat <<EOF
export E2E_API_BASE_URL=http://127.0.0.1:${BACKEND_PORT}
export E2E_VIRTUAL_DEVICES_BASE_URL=http://127.0.0.1:${SIMULATOR_PORT}
export E2E_COMPOSE_NETWORK=${E2E_STACK_PREFIX}_default
export E2E_WORKLOAD_GATEWAY_URL=ws://${E2E_STACK_PREFIX}-backend:8080
export E2E_MIRROR_REGISTRY=127.0.0.1:${MIRROR_PORT}
export E2E_PLUGIN_OCI_REFERENCE=host.docker.internal:${MIRROR_PORT}/${PLUGIN_REPO}
export E2E_ADMIN_PASSWORD=admin123!
export E2E_BOOTSTRAP_NEW_PASSWORD=Visual-Harness-1!
export VISUAL_PORT=${VISUAL_PORT}
export VISUAL_STACK=${E2E_STACK_PREFIX}
EOF
}

if [[ "${1:-}" == env ]]; then
  print_env
  exit 0
fi

if docker compose version >/dev/null 2>&1; then
  compose=(docker compose)
else
  compose=(docker run --rm --network host -v /var/run/docker.sock:/var/run/docker.sock -v "$repo:$repo" -w "$repo"
    -e E2E_STACK_PREFIX -e COMPOSE_PROJECT_NAME -e BACKEND_PORT -e POSTGRES_PORT -e MQTT_PORT -e REDIS_PORT
    -e MAILHOG_UI_PORT -e MAILHOG_SMTP_PORT -e JAEGER_UI_PORT -e JAEGER_OTLP_PORT -e MIRROR_PORT
    -e E2E_BACKEND_IMAGE -e E2E_RATE_LIMIT_KEY_PREFIX -e DOCKER_GID docker:cli docker compose)
fi
compose+=(-f "$repo/deploy/docker-compose.e2e.yml")

oras_cp() {
  local oras=(docker run --rm -i --network host ghcr.io/oras-project/oras:v1.2.0)
  command -v oras >/dev/null 2>&1 && oras=(oras)
  local token="${REEVE_REGISTRY_TOKEN:-${GITHUB_TOKEN:-}}"
  if [[ -n "$token" ]]; then
    printf '{"auths":{"%s":{"auth":"%s"}}}' "$SRC_REGISTRY" "$(printf '%s:%s' "${REEVE_REGISTRY_USER:-reeve}" "$token" | base64 -w0)" \
      | "${oras[@]}" cp --to-plain-http --from-registry-config /dev/stdin "$1" "$2"
  else
    "${oras[@]}" cp --to-plain-http "$1" "$2"
  fi
}

start_mirror() {
  docker ps --format '{{.Names}}' | grep -qx "$MIRROR_CONTAINER" && return
  docker rm -f "$MIRROR_CONTAINER" >/dev/null 2>&1 || true
  local bridge
  bridge="$(docker network inspect bridge -f '{{(index .IPAM.Config 0).Gateway}}')"
  docker run -d --name "$MIRROR_CONTAINER" -p "127.0.0.1:${MIRROR_PORT}:5000" -p "${bridge}:${MIRROR_PORT}:5000" registry:2 >/dev/null
  timeout 60 sh -c "until curl -sf -o /dev/null http://127.0.0.1:${MIRROR_PORT}/v2/; do sleep 1; done"
}

plugin_declared_in_mirror() {
  local accept='application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json'
  local base="http://127.0.0.1:${MIRROR_PORT}/v2/${PLUGIN_REPO}" digest
  digest="$(curl -sf -H "Accept: $accept" "$base/manifests/${VIRTUAL_DEVICES_VERSION}" \
    | tr -d ' \n' | sed -n 's/.*"config":{[^}]*"digest":"\([^"]*\)".*/\1/p')" || return 1
  [[ -n "$digest" ]] || return 1
  curl -sf "$base/blobs/$digest" | grep -q '"declared"'
}

mirror_artifacts() {
  local accept='application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json, application/vnd.oci.image.index.v1+json'
  local app="$PLUGIN_REPO/virtual-devices-app"
  plugin_declared_in_mirror \
    || "$repo/deploy/e2e/declare-artifact.sh" "${SRC_REGISTRY}/${PLUGIN_REPO}:${VIRTUAL_DEVICES_VERSION}" "127.0.0.1:${MIRROR_PORT}/${PLUGIN_REPO}:${VIRTUAL_DEVICES_VERSION}"
  curl -sfI -H "Accept: $accept" "http://127.0.0.1:${MIRROR_PORT}/v2/${app}/manifests/${VIRTUAL_DEVICES_VERSION}" >/dev/null \
    || oras_cp "${SRC_REGISTRY}/${app}:${VIRTUAL_DEVICES_VERSION}" "127.0.0.1:${MIRROR_PORT}/${app}:${VIRTUAL_DEVICES_VERSION}"
}

port_in_use() { ss -ltn "( sport = :$1 )" | grep -q LISTEN; }

pinned_now() { sed -n "s/^export const NOW = new Date('\([^']*\)').*/\1/p" "$repo/frontend/e2e/visual/stack/household.ts"; }

SCENE_ACTIONS=3

scene_instant() {
  local step
  step="$(sed -n 's/^export const SCENE_STEP = \([0-9]*\).*/\1/p' "$repo/frontend/e2e/visual/stack/household.ts")"
  [[ -n "$step" ]] || { echo "SCENE_STEP not found in household.ts" >&2; exit 1; }
  date -u -d "$1 - $((24 - step)) hours" +%Y-%m-%dT%H:%M:%SZ
}

seed_check() {
  local failed=0 name value now scene sql
  now="$(pinned_now)"
  [[ -n "$now" ]] || { echo "NOW not found in household.ts" >&2; exit 1; }
  scene="$(scene_instant "$now")"
  sql="$(cat <<'SQL'
select 'telemetry_outside_window', count(*) from telemetry.device_telemetry where "RecordedAtUtc" > '@NOW@' or "RecordedAtUtc" < ('@NOW@'::timestamptz - interval '24 hours');
select 'rows_after_now', (select count(*) from core.logical_devices where "CreatedAtUtc" > '@NOW@' or "UpdatedAtUtc" > '@NOW@')
  + (select count(*) from core.device_sources where "LastSeenAtUtc" > '@NOW@')
  + (select count(*) from core.device_current_states where "CapturedAtUtc" > '@NOW@' or "LastSeenAtUtc" > '@NOW@');
select 'instants_with_two_values', count(*) from (select logical_device_id, "MetricName", "RecordedAtUtc" from telemetry.device_telemetry group by 1,2,3 having count(distinct coalesce("NumericValue"::text,"TextValue","BoolValue"::text)) > 1) t;
select 'sourceless_commands_off_the_scene', abs((select count(*) from core.device_command_logs where device_source_id is null and "CreatedAtUtc" = '@SCENE@') - @SCENE_ACTIONS@)
  + (select count(*) from core.device_command_logs where device_source_id is null and "CreatedAtUtc" <> '@SCENE@');
select 'sources', count(*) from core.device_sources;
SQL
)"
  sql="${sql//@NOW@/$now}"
  sql="${sql//@SCENE@/$scene}"
  sql="${sql//@SCENE_ACTIONS@/$SCENE_ACTIONS}"
  while IFS='|' read -r name value; do
    [[ -n "$name" ]] || continue
    if [[ "$name" == sources ]]; then echo "seed check: $value physical devices"; continue; fi
    echo "seed check: $name = $value"
    [[ "$value" == 0 ]] || failed=1
  done < <(docker exec -i "${E2E_STACK_PREFIX}-timescaledb" sh -c 'psql -U "${POSTGRES_USER:-postgres}" -d "${POSTGRES_DB:-reeve}" -X -A -t -v ON_ERROR_STOP=1' <<<"$sql")
  ((failed == 0)) || { echo "the seed left rows outside its window or an instant with two values: tear the stack down and bring it up again" >&2; exit 1; }
}

case "${1:-}" in
  up)
    if [[ -z "${E2E_BACKEND_IMAGE:-}" ]]; then tag="$(backend_tag)"; E2E_BACKEND_IMAGE="${BACKEND_IMAGE_REPO}:${tag}"; fi
    export E2E_BACKEND_IMAGE
    if [[ -z "$("${compose[@]}" ps -q 2>/dev/null)" ]]; then
      for port in "$BACKEND_PORT" "$POSTGRES_PORT" "$MQTT_PORT" "$REDIS_PORT" "$MAILHOG_UI_PORT" "$MAILHOG_SMTP_PORT" "$JAEGER_UI_PORT" "$JAEGER_OTLP_PORT" "$MIRROR_PORT" "$SIMULATOR_PORT" "$VISUAL_PORT"; do
        [[ "$port" == "$MIRROR_PORT" ]] && docker ps --format '{{.Names}}' | grep -qx "$MIRROR_CONTAINER" && continue
        ! port_in_use "$port" || { echo "port $port is taken; set VISUAL_PORT_BASE to another block of 12" >&2; exit 1; }
      done
    fi
    mkdir -p deploy/e2e/notifications-source
    if docker image inspect "$E2E_BACKEND_IMAGE" >/dev/null 2>&1; then
      echo "backend image $E2E_BACKEND_IMAGE: reused"
    else
      echo "backend image $E2E_BACKEND_IMAGE: building"
      DOCKER_BUILDKIT=1 docker build -f backend/Dockerfile --target e2e -t "$E2E_BACKEND_IMAGE" .
    fi
    docker build -q -t "${E2E_STACK_PREFIX}-mosquitto:latest" deploy/test-broker >/dev/null
    start_mirror
    mirror_artifacts
    "${compose[@]}" up -d --no-build timescaledb mosquitto redis jaeger backend
    deadline=$((SECONDS + 300))
    until curl -sf -o /dev/null -m 5 "http://127.0.0.1:${BACKEND_PORT}/api/auth/login-options"; do
      [[ -n "$("${compose[@]}" ps -q --status running backend)" ]] || { "${compose[@]}" logs --tail 60 backend >&2; exit 1; }
      ((SECONDS < deadline)) || { echo "the backend did not answer within 300 s" >&2; exit 1; }
      sleep 3
    done
    echo "backend answers on http://127.0.0.1:${BACKEND_PORT}, running image $E2E_BACKEND_IMAGE"
    ;;
  seed)
    "$repo/tools/visual.sh" seed
    seed_check
    ;;
  check)
    seed_check
    ;;
  down)
    workloads="$(docker ps -aq --filter "network=${E2E_STACK_PREFIX}_default")"
    volumes=""
    for c in $workloads; do volumes+=" $(docker inspect -f '{{range .Mounts}}{{if eq .Type "volume"}}{{.Name}} {{end}}{{end}}' "$c")"; done
    [[ -z "$workloads" ]] || docker rm -f $workloads >/dev/null
    "${compose[@]}" down -v --remove-orphans
    docker rm -f "$MIRROR_CONTAINER" >/dev/null 2>&1 || true
    docker rmi "${E2E_STACK_PREFIX}-mosquitto:latest" >/dev/null 2>&1 || true
    for volume in $volumes; do docker volume rm "$volume" >/dev/null 2>&1 || true; done
    ;;
  image)
    if [[ -n "${E2E_BACKEND_IMAGE:-}" ]]; then echo "$E2E_BACKEND_IMAGE"; else tag="$(backend_tag)"; echo "${BACKEND_IMAGE_REPO}:${tag}"; fi
    ;;
  prune)
    used="$(docker ps -aq | xargs -r docker inspect -f '{{.Image}}' 2>/dev/null || true)"
    while read -r ref id; do
      grep -qx "$id" <<<"$used" && continue
      docker rmi "$ref" >/dev/null && echo "removed $ref"
    done < <(docker image ls "$BACKEND_IMAGE_REPO" --format '{{.Repository}}:{{.Tag}} {{.ID}}' --no-trunc)
    ;;
  *)
    echo "usage: tools/visual-stack.sh up|seed|check|down|image|prune|env" >&2
    exit 2
    ;;
esac
