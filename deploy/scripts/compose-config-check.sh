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
  | python3 -c "$DOCKER_SOCKET_CHECK" absent 'Default' backend default-pool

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

POOL_COMMON='
import json, sys
config = json.load(sys.stdin)
services = config["services"]
built = config["name"] + "-backend"
token_file = "/run/secrets/default_pool_token"


def only_default_network(name):
    if set(services[name].get("networks") or {"default": None}) != {"default"}:
        sys.exit("%s is on networks other than default: %r" % (name, list(services[name]["networks"])))


def backend_serves_its_pool(name, advertised):
    backend = services[name]
    environment = backend["environment"]
    if environment["Plugins__Pools__Default__Launch"] != "None":
        sys.exit("%s still launches the default pool" % name)
    if environment["Plugins__Pools__Default__Token_FILE"] != token_file or "Plugins__Pools__Default__Token" in environment:
        sys.exit("%s does not read the default pool token from its secret file only" % name)
    if "default_pool_token" not in [secret["source"] for secret in backend["secrets"]]:
        sys.exit("%s does not mount the default pool token" % name)
    section = {key: environment.get("Plugins__Pools__EgressProxy__" + key) for key in ("ListenAddress", "Port", "AdvertisedHost")}
    if section != {"ListenAddress": "0.0.0.0", "Port": "1080", "AdvertisedHost": advertised}:
        sys.exit("%s does not advertise its own egress proxy: %r" % (name, section))
    if "default-pool" not in (backend.get("depends_on") or {}):
        sys.exit("%s does not depend on the default pool, so a stop would end the pool first" % name)
    only_default_network(name)
    if any(port.get("target") != 8080 for port in backend.get("ports", [])):
        sys.exit("%s publishes a port besides its HTTP port" % name)
'

printf 'Checking the base stack runs the default pool as a hardened service on the backend image that dials the backend\n'
docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml config --format json \
  | python3 -c "${POOL_COMMON}"'
pool = services["default-pool"]
if "build" not in services["backend"] or pool.get("image") != built:
    sys.exit("the default pool does not run the image the base backend builds (%r): %r" % (built, pool.get("image")))
if pool.get("pull_policy") != "never":
    sys.exit("the default pool may pull an image that only the backend build produces")
only_default_network("default-pool")
if "plugin-pools" in config.get("networks", {}):
    sys.exit("the stack still has a network of its own for the pools")
backend_serves_its_pool("backend", "backend")
if pool["environment"]["REEVE_POOL_ID"] != "default" or pool["environment"]["REEVE_POOL_TOKEN_FILE"] != token_file:
    sys.exit("the default pool does not connect as default with the same token file: %r" % pool["environment"])
if "REEVE_POOL_TOKEN" in pool["environment"]:
    sys.exit("the default pool holds its token in a value")
if pool["environment"]["REEVE_POOL_URL"] != "http://backend:8080":
    sys.exit("the default pool does not dial the backend: %r" % pool["environment"]["REEVE_POOL_URL"])
if [secret["source"] for secret in pool["secrets"]] != ["default_pool_token"]:
    sys.exit("the default pool holds more than its own token")
if not pool.get("read_only") or pool.get("cap_drop") != ["ALL"] or "no-new-privileges:true" not in pool.get("security_opt", []):
    sys.exit("the default pool is not read-only without capabilities and privilege gain")
if not pool.get("init") or pool.get("restart") != "unless-stopped" or not pool["deploy"]["resources"]["limits"]["memory"]:
    sys.exit("the default pool lacks init, its restart policy or a memory limit")
if pool.get("depends_on"):
    sys.exit("the default pool depends on a service, which makes a cycle with the backend")
'

printf 'Checking the plugin pool overlay runs the backend image on the default network and the backend waits for it on stop\n'
docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml \
  -f docker-compose.plugin-pool.yml config --format json \
  | python3 -c "${POOL_COMMON}"'
pool = services["plugin-pool"]
if "build" not in services["backend"] or pool.get("image") != built:
    sys.exit("the pool does not run the image the base backend builds (%r): %r" % (built, pool.get("image")))
if pool.get("pull_policy") != "never":
    sys.exit("the pool may pull an image that only the backend build produces")
only_default_network("plugin-pool")
backend_serves_its_pool("backend", "backend")
if "plugin-pool" not in services["backend"]["depends_on"] or pool.get("depends_on"):
    sys.exit("the backend does not depend on the plugin pool alone")
if pool["environment"]["REEVE_POOL_URL"] != "http://backend:8080":
    sys.exit("the plugin pool does not dial the backend: %r" % pool["environment"]["REEVE_POOL_URL"])
'

printf 'Checking the default pool and a plugin pool hold only their own tokens beside one egress proxy section\n'
docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml \
  -f docker-compose.plugin-pool.yml config --format json \
  | python3 -c '
import json, sys
services = json.load(sys.stdin)["services"]
if not {"default-pool", "plugin-pool"} <= set(services):
    sys.exit("the stack lacks a pool service: %r" % sorted(services))
held = {name: sorted(secret["source"] for secret in services[name]["secrets"])
        for name in ("backend", "default-pool", "plugin-pool")}
if "default_pool_token" not in held["backend"] or "plugin_pool_token" in held["backend"]:
    sys.exit("the backend does not hold exactly the default pool token: %r" % held["backend"])
if held["default-pool"] != ["default_pool_token"] or held["plugin-pool"] != ["plugin_pool_token"]:
    sys.exit("a pool holds a token that is not its own: %r" % held)
if services["plugin-pool"]["environment"]["REEVE_POOL_ID"] != "probe-pool":
    sys.exit("the plugin pool lost its id")
'

printf 'Checking every multi-replica backend has the pool token and its own egress address, and the pools dial the balancer when told to\n'
docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml -f docker-compose.multi.yml \
  config --format json \
  | python3 -c "${POOL_COMMON}"'
for name in ("backend", "backend2", "backend3"):
    backend_serves_its_pool(name, name)
for name in ("backend2", "backend3"):
    if services[name].get("image") != built or services[name].get("pull_policy") != "never":
        sys.exit("%s does not run the built image without pulling: %r" % (name, services[name].get("image")))
if services["default-pool"]["environment"]["REEVE_POOL_URL"] != "http://backend:8080":
    sys.exit("the default pool does not dial the backend by default")
if services["default-pool"].get("depends_on") or "default-pool" in (services["balancer"].get("depends_on") or {}):
    sys.exit("the default pool and the balancer depend on each other")
'
REEVE_POOL_GATEWAY_URL=http://balancer:8080 docker compose --env-file .env.example -p reeve-config-probe \
  -f docker-compose.yml -f docker-compose.multi.yml config --format json \
  | python3 -c '
import json, sys
url = json.load(sys.stdin)["services"]["default-pool"]["environment"]["REEVE_POOL_URL"]
if url != "http://balancer:8080":
    sys.exit("the default pool does not follow REEVE_POOL_GATEWAY_URL: %r" % url)
'

printf 'Checking a plugin pool beside several backends follows REEVE_POOL_GATEWAY_URL and only the first backend waits for it\n'
REEVE_POOL_GATEWAY_URL=http://balancer:8080 docker compose --env-file .env.example -p reeve-config-probe \
  -f docker-compose.yml -f docker-compose.multi.yml -f docker-compose.plugin-pool.yml config --format json \
  | python3 -c '
import json, sys
services = json.load(sys.stdin)["services"]
pool = services["plugin-pool"]
if pool["environment"]["REEVE_POOL_URL"] != "http://balancer:8080":
    sys.exit("the plugin pool does not follow REEVE_POOL_GATEWAY_URL: %r" % pool["environment"]["REEVE_POOL_URL"])
if pool.get("depends_on"):
    sys.exit("the plugin pool depends on a service")
waiting = sorted(name for name, service in services.items() if "plugin-pool" in (service.get("depends_on") or {}))
if waiting != ["backend"]:
    sys.exit("the services that depend on the plugin pool are %r, not backend alone" % waiting)
'

printf 'Checking the e2e stack runs the default pool as a connecting service with a restart policy and a readiness healthcheck\n'
DOCKER_GID=4242 docker compose --env-file .env.example -f docker-compose.e2e.yml config --format json \
  | python3 -c '
import json, sys
services = json.load(sys.stdin)["services"]
backend, pool = services["backend"], services["default-pool"]
if backend["environment"]["Plugins__Pools__Default__Launch"] != "None":
    sys.exit("the e2e backend still launches the default pool")
if backend["environment"]["Plugins__Pools__Default__Token"] != pool["environment"]["REEVE_POOL_TOKEN"]:
    sys.exit("the e2e backend and the e2e pool hold different tokens")
if backend["environment"]["Plugins__Pools__EgressProxy__AdvertisedHost"] != "backend":
    sys.exit("the e2e backend does not advertise its egress proxy")
if pool["image"] != backend["image"] or pool.get("pull_policy") != "never":
    sys.exit("the e2e pool does not run the e2e backend image without pulling")
if pool["environment"]["REEVE_POOL_ID"] != "default" or pool["environment"]["REEVE_POOL_URL"] != "http://backend:8080":
    sys.exit("the e2e pool does not connect as default to the backend")
if pool.get("restart") != "unless-stopped" or not pool.get("init") or not pool["deploy"]["resources"]["limits"]["memory"]:
    sys.exit("the e2e pool lacks its restart policy, init or a memory limit")
if not pool.get("read_only") or pool.get("cap_drop") != ["ALL"] or "no-new-privileges:true" not in pool.get("security_opt", []):
    sys.exit("the e2e pool is not read-only without capabilities and privilege gain")
if pool["tmpfs"] != ["/tmp"] or "/var/lib/reeve" not in [volume["target"] for volume in pool["volumes"]]:
    sys.exit("the e2e pool lacks its tmpfs or its files volume")
ready = pool["environment"]["REEVE_POOL_READY_FILE"]
if pool["healthcheck"]["test"][-1] != "test -f " + ready:
    sys.exit("the e2e pool healthcheck does not read the readiness file: %r" % pool["healthcheck"]["test"])
if "default-pool" not in backend["depends_on"] or pool.get("depends_on"):
    sys.exit("the e2e backend does not depend on the pool alone")
'

printf 'Checking the roll stack runs the pool from the harness image and token file and dials the balancer\n'
ROLL_IMAGE_1=a ROLL_IMAGE_2=a ROLL_IMAGE_3=a ROLL_POOL_IMAGE=roll-pool-image ROLL_POOL_TOKEN_FILE=/tmp/roll-pool-token \
  REEVE_POOL_GATEWAY_URL=http://balancer:8080 ROLL_SECRET_POSTGRES_PASSWORD=x ROLL_SECRET_JWT_SIGNING_KEY=x \
  ROLL_SECRET_BOOTSTRAP_ADMIN_PASSWORD=x ROLL_SECRET_OIDC_STATE_SIGNING_KEY=x ROLL_SECRET_REDIS_PASSWORD=x \
  ROLL_SECRET_CLUSTER_ASK_KEY=x docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml \
  -f docker-compose.multi.yml -f docker-compose.roll.yml config --format json \
  | python3 -c '
import json, sys
config = json.load(sys.stdin)
pool = config["services"]["default-pool"]
if pool["image"] != "roll-pool-image" or pool.get("pull_policy") != "never":
    sys.exit("the roll pool does not run the harness image without pulling: %r" % pool["image"])
if config["secrets"]["default_pool_token"].get("file") != "/tmp/roll-pool-token":
    sys.exit("the roll pool token is not the harness file: %r" % config["secrets"]["default_pool_token"])
if pool["environment"]["REEVE_POOL_URL"] != "http://balancer:8080":
    sys.exit("the roll pool does not dial the balancer: %r" % pool["environment"]["REEVE_POOL_URL"])
'

printf 'Checking the docker workloads overlay keeps the pool off the docker socket and the workloads network\n'
DOCKER_GID=4242 docker compose --env-file .env.example -f docker-compose.yml -f docker-compose.docker-workloads.yml \
  --profile '*' config --format json \
  | python3 -c "$DOCKER_SOCKET_CHECK" absent 'Docker workloads overlay' default-pool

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
check 'Multi-replica' \
  -f docker-compose.yml -f docker-compose.multi.yml
check 'Multi-replica with a plugin pool' \
  -f docker-compose.yml -f docker-compose.multi.yml -f docker-compose.plugin-pool.yml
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
check_values 'Multi-replica' \
  -f docker-compose.yml -f docker-compose.multi.yml
check_values 'Multi-replica with a plugin pool' \
  -f docker-compose.yml -f docker-compose.multi.yml -f docker-compose.plugin-pool.yml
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
