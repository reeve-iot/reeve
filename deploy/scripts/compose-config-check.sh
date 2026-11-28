#!/bin/sh
set -eu

cd "$(dirname "$0")/.."
VALUES_ENV=$(mktemp)
DOCKER_ENV=$(mktemp)
trap 'rm -f "$VALUES_ENV" "$DOCKER_ENV"' EXIT HUP INT TERM
cat > "$VALUES_ENV" <<'EOF'
MATTER_BRIDGE_WORKLOAD_TOKEN=probe-token
CAMERAS_MEDIA_PLANE_PASSWORD=probe-password
CAMERAS_MEDIA_PLANE_INGEST_SECRET=probe-ingest-secret
EOF
printf 'DOCKER_GID=4242\n' > "$DOCKER_ENV"

check() {
  label=$1
  shift
  printf 'Checking Compose configuration: %s\n' "$label"
  docker compose --env-file .env.example "$@" --profile '*' config --format json \
    | python3 scripts/check-compose-secret-sources.py
}

check_values() {
  label=$1
  shift
  printf 'Checking Compose configuration with profile values set: %s\n' "$label"
  docker compose --env-file .env.example --env-file "$VALUES_ENV" "$@" --profile '*' config --format json \
    | python3 scripts/check-compose-secret-sources.py
}

printf 'Checking the media plane timers share one variable\n'
CAMERAS_MEDIA_PLANE_READ_TIMEOUT_SECONDS=12 docker compose --env-file .env.example -f docker-compose.yml \
  --profile '*' config --format json | python3 -c '
import json, sys
services = json.load(sys.stdin)["services"]
plane = services["media-plane"]["environment"]
backend = services["backend"]["environment"]
got = [plane["MTX_READTIMEOUT"], plane["MTX_WEBRTCHANDSHAKETIMEOUT"],
       plane["MTX_PATHDEFAULTS_SOURCEONDEMANDSTARTTIMEOUT"], backend["Cameras__MediaPlane__PlaneReadTimeout"]]
if got != ["12s", "12s", "12s", "00:00:12"]:
    sys.exit("media plane timers do not follow CAMERAS_MEDIA_PLANE_READ_TIMEOUT_SECONDS: %r" % got)
'

DOCKER_SOCKET_CHECK='
import json, sys
expected, label, names = sys.argv[1] == "present", sys.argv[2], sys.argv[3:]
services = json.load(sys.stdin)["services"]
for name in names:
    service = services[name]
    access = {
        "the docker socket mount": "/var/run/docker.sock" in [v.get("target") for v in service.get("volumes", [])],
        "group_add": bool(service.get("group_add")),
        "the reeve-workloads network": "reeve-workloads" in (service.get("networks") or {}),
    }
    for what, present in access.items():
        if present != expected:
            sys.exit("%s: %s %s %s" % (label, name, "lacks" if expected else "has", what))
'

printf 'Checking the base stack gives the backend no docker socket\n'
docker compose --env-file .env.example -f docker-compose.yml --profile '*' config --format json \
  | python3 -c "$DOCKER_SOCKET_CHECK" absent 'Default' backend

printf 'Checking the docker workloads overlay gives the backend the socket, its group and the workloads network\n'
DOCKER_GID=4242 docker compose --env-file .env.example -f docker-compose.yml -f docker-compose.docker-workloads.yml \
  --profile '*' config --format json \
  | python3 -c "$DOCKER_SOCKET_CHECK" present 'Docker workloads overlay' backend
DOCKER_GID=4242 docker compose --env-file .env.example -f docker-compose.yml -f docker-compose.docker-workloads.yml \
  --profile '*' config --format json \
  | python3 -c '
import json, sys
if json.load(sys.stdin)["services"]["backend"]["group_add"] != ["4242"]:
    sys.exit("the docker workloads overlay does not take its group from DOCKER_GID")
'

printf 'Checking the docker workloads overlay refuses an unset DOCKER_GID\n'
if env -u DOCKER_GID docker compose --env-file .env.example -f docker-compose.yml \
  -f docker-compose.docker-workloads.yml config --quiet 2>/dev/null; then
  echo 'the docker workloads overlay rendered without DOCKER_GID' >&2
  exit 1
fi

printf 'Checking no clustered replica gets the docker socket, and the provider overlay still mounts its CA\n'
docker compose --env-file .env.example -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.multi.yml -f docker-compose.multi.secret-providers.yml --profile '*' config --format json \
  | python3 -c "$DOCKER_SOCKET_CHECK" absent 'Multi provider' backend backend2 backend3
docker compose --env-file .env.example -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.multi.yml -f docker-compose.multi.secret-providers.yml --profile '*' config --format json \
  | python3 -c '
import json, sys
services = json.load(sys.stdin)["services"]
mounts = [v.get("target") for v in services["backend"]["volumes"]]
if "/run/secrets/vault-ca.pem" not in mounts:
    sys.exit("the multi-replica overlay dropped the secret-provider CA mount from backend: %r" % mounts)
'

printf 'Checking the multi-replica overlay runs the image the base backend builds, under any project name\n'
docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml -f docker-compose.multi.yml \
  config --format json \
  | python3 -c '
import json, sys
config = json.load(sys.stdin)
services = config["services"]
built = config["name"] + "-backend"
replicas = {name: services[name].get("image") for name in ("backend2", "backend3")}
if "build" not in services["backend"] or any(image != built for image in replicas.values()):
    sys.exit("the replicas do not run the image the base backend builds (%r): %r" % (built, replicas))
'

check 'Default' \
  -f docker-compose.yml
check 'Docker workloads' \
  --env-file "$DOCKER_ENV" -f docker-compose.yml -f docker-compose.docker-workloads.yml
check 'Docker workloads with profiles' \
  --env-file "$DOCKER_ENV" -f docker-compose.yml -f docker-compose.docker-workloads.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml
check 'Single provider with Docker workloads' \
  --env-file "$DOCKER_ENV" -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.docker-workloads.yml
check 'Matter DAC key overlay' \
  -f docker-compose.yml -f docker-compose.matter-bridge-secrets.yml -f docker-compose.matter-dac-key-secrets.yml
check 'Multi-replica' \
  -f docker-compose.yml -f docker-compose.multi.yml
check 'Profiles' \
  -f docker-compose.yml -f docker-compose.matter-bridge-secrets.yml \
  -f docker-compose.media-plane-secrets.yml
check 'Multi-replica profiles' \
  -f docker-compose.yml -f docker-compose.multi.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml \
  -f docker-compose.multi.profile-secrets.yml
check 'Single provider' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml
check 'Multi provider' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.multi.yml -f docker-compose.multi.secret-providers.yml
check 'Single provider with profiles' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml
check 'Multi provider with profiles' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml -f docker-compose.multi.yml \
  -f docker-compose.multi.secret-providers.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml \
  -f docker-compose.multi.profile-secrets.yml
check 'Single Agent' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.secret-providers-agent.yml
check 'Multi Agent' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml -f docker-compose.multi.yml \
  -f docker-compose.multi.secret-providers.yml -f docker-compose.secret-providers-agent.yml \
  -f docker-compose.multi.secret-providers-agent.yml
check 'Single Agent with profiles' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.secret-providers-agent.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml
check 'Multi Agent with profiles' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml -f docker-compose.multi.yml \
  -f docker-compose.multi.secret-providers.yml -f docker-compose.secret-providers-agent.yml \
  -f docker-compose.multi.secret-providers-agent.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml \
  -f docker-compose.multi.profile-secrets.yml

check_values 'Default' \
  -f docker-compose.yml
check_values 'Docker workloads with profiles' \
  --env-file "$DOCKER_ENV" -f docker-compose.yml -f docker-compose.docker-workloads.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml
check_values 'Matter DAC key overlay' \
  -f docker-compose.yml -f docker-compose.matter-bridge-secrets.yml -f docker-compose.matter-dac-key-secrets.yml
check_values 'Multi-replica' \
  -f docker-compose.yml -f docker-compose.multi.yml
check_values 'Profiles' \
  -f docker-compose.yml -f docker-compose.matter-bridge-secrets.yml \
  -f docker-compose.media-plane-secrets.yml
check_values 'Multi-replica profiles' \
  -f docker-compose.yml -f docker-compose.multi.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml \
  -f docker-compose.multi.profile-secrets.yml
check_values 'Single provider with profiles' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml
check_values 'Single provider' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml
check_values 'Multi provider with profiles' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml -f docker-compose.multi.yml \
  -f docker-compose.multi.secret-providers.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml \
  -f docker-compose.multi.profile-secrets.yml
check_values 'Multi provider' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.multi.yml -f docker-compose.multi.secret-providers.yml
check_values 'Single Agent' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.secret-providers-agent.yml
check_values 'Multi Agent' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml -f docker-compose.multi.yml \
  -f docker-compose.multi.secret-providers.yml -f docker-compose.secret-providers-agent.yml \
  -f docker-compose.multi.secret-providers-agent.yml
check_values 'Single Agent with profiles' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.secret-providers-agent.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml
check_values 'Multi Agent with profiles' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml -f docker-compose.multi.yml \
  -f docker-compose.multi.secret-providers.yml -f docker-compose.secret-providers-agent.yml \
  -f docker-compose.multi.secret-providers-agent.yml \
  -f docker-compose.matter-bridge-secrets.yml -f docker-compose.media-plane-secrets.yml \
  -f docker-compose.multi.profile-secrets.yml

printf 'All documented Compose configurations are valid.\n'
