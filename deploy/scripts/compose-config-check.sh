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
export REEVE_POOL_ID=probe-pool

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

printf 'Checking the plugin pool overlay refuses an unset REEVE_POOL_ID\n'
if pool_refusal=$(env -u REEVE_POOL_ID docker compose --env-file .env.example -f docker-compose.yml \
  -f docker-compose.plugin-pool.yml config --quiet 2>&1); then
  echo 'the plugin pool overlay rendered without REEVE_POOL_ID' >&2
  exit 1
fi
case $pool_refusal in
  *REEVE_POOL_ID*) ;;
  *)
    echo 'the plugin pool overlay failed without naming REEVE_POOL_ID' >&2
    exit 1
    ;;
esac

printf 'Checking the plugin pool overlay runs the backend image on a network of its own, under any project name\n'
docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml \
  -f docker-compose.plugin-pool.yml config --format json \
  | python3 -c '
import json, sys
config = json.load(sys.stdin)
services = config["services"]
pool = services["plugin-pool"]
built = config["name"] + "-backend"
if "build" not in services["backend"] or pool.get("image") != built:
    sys.exit("the pool does not run the image the base backend builds (%r): %r" % (built, pool.get("image")))
if list(pool["networks"]) != ["plugin-pools"]:
    sys.exit("the pool is on networks other than plugin-pools: %r" % list(pool["networks"]))
if not config["networks"]["plugin-pools"].get("internal"):
    sys.exit("the plugin-pools network is not internal")
if sorted(services["backend"]["networks"]) != ["default", "plugin-pools"]:
    sys.exit("the backend is not on both default and plugin-pools: %r" % list(services["backend"]["networks"]))
if any(port.get("target") != 8080 for port in services["backend"].get("ports", [])):
    sys.exit("the backend publishes a port besides its HTTP port")
'

printf 'Checking the default pool overlay needs no REEVE_POOL_ID and runs the backend image as the pool that connects as default\n'
env -u REEVE_POOL_ID docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml \
  -f docker-compose.default-pool.yml config --format json \
  | python3 -c '
import json, sys
config = json.load(sys.stdin)
services = config["services"]
backend = services["backend"]
pool = services["default-pool"]
built = config["name"] + "-backend"
if "build" not in backend or pool.get("image") != built:
    sys.exit("the default pool does not run the image the base backend builds (%r): %r" % (built, pool.get("image")))
if list(pool["networks"]) != ["plugin-pools"]:
    sys.exit("the default pool is on networks other than plugin-pools: %r" % list(pool["networks"]))
if not config["networks"]["plugin-pools"].get("internal"):
    sys.exit("the plugin-pools network is not internal")
if sorted(backend["networks"]) != ["default", "plugin-pools"]:
    sys.exit("the backend is not on both default and plugin-pools: %r" % list(backend["networks"]))
if any(port.get("target") != 8080 for port in backend.get("ports", [])):
    sys.exit("the backend publishes a port besides its HTTP port")
if backend["environment"]["Plugins__Pools__Default__Launch"] != "None":
    sys.exit("the backend still launches the default pool")
token_file = "/run/secrets/default_pool_token"
if backend["environment"]["Plugins__Pools__Default__Token_FILE"] != token_file:
    sys.exit("the backend does not read the default pool token from its secret file")
if "Plugins__Pools__Default__Token" in backend["environment"]:
    sys.exit("the backend holds the default pool token in a value")
if pool["environment"]["REEVE_POOL_ID"] != "default" or pool["environment"]["REEVE_POOL_TOKEN_FILE"] != token_file:
    sys.exit("the default pool does not connect as default with the same token file: %r" % pool["environment"])
if "REEVE_POOL_TOKEN" in pool["environment"]:
    sys.exit("the default pool holds its token in a value")
for name, service in (("backend", backend), ("default-pool", pool)):
    if "default_pool_token" not in [secret["source"] for secret in service["secrets"]]:
        sys.exit("%s does not mount the default pool token" % name)
if not pool.get("read_only") or pool.get("cap_drop") != ["ALL"]:
    sys.exit("the default pool is not read-only without capabilities")
'

printf 'Checking the default pool overlay and the plugin pool overlay combine, with one egress proxy section\n'
docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml \
  -f docker-compose.default-pool.yml -f docker-compose.plugin-pool.yml config --format json \
  | python3 -c '
import json, sys
config = json.load(sys.stdin)
services = config["services"]
if not {"default-pool", "plugin-pool"} <= set(services):
    sys.exit("the combined overlays lack a pool service: %r" % sorted(services))
if sorted(services["backend"]["networks"]) != ["default", "plugin-pools"]:
    sys.exit("the backend is not on both default and plugin-pools: %r" % list(services["backend"]["networks"]))
held = {name: sorted(secret["source"] for secret in services[name]["secrets"])
        for name in ("backend", "default-pool", "plugin-pool")}
if "default_pool_token" not in held["backend"] or "plugin_pool_token" in held["backend"]:
    sys.exit("the combined backend does not hold exactly the default pool token: %r" % held["backend"])
if held["default-pool"] != ["default_pool_token"] or held["plugin-pool"] != ["plugin_pool_token"]:
    sys.exit("a pool holds a token that is not its own: %r" % held)
if services["plugin-pool"]["environment"]["REEVE_POOL_ID"] != "probe-pool":
    sys.exit("the plugin pool lost its id")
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
check 'Plugin pool' \
  -f docker-compose.yml -f docker-compose.plugin-pool.yml
check 'Default pool' \
  -f docker-compose.yml -f docker-compose.default-pool.yml
check 'Default pool with a plugin pool' \
  -f docker-compose.yml -f docker-compose.default-pool.yml -f docker-compose.plugin-pool.yml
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
check_values 'Plugin pool' \
  -f docker-compose.yml -f docker-compose.plugin-pool.yml
check_values 'Default pool' \
  -f docker-compose.yml -f docker-compose.default-pool.yml
check_values 'Default pool with a plugin pool' \
  -f docker-compose.yml -f docker-compose.default-pool.yml -f docker-compose.plugin-pool.yml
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
