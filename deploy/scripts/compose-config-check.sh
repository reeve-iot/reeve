#!/bin/sh
set -eu

cd "$(dirname "$0")/.."
DOCKER_ENV=$(mktemp)
HARNESS_ENV=$(mktemp)
RENDERED=$(mktemp)
trap 'rm -f "$DOCKER_ENV" "$HARNESS_ENV" "$RENDERED"' EXIT HUP INT TERM
printf 'DOCKER_GID=4242\n' > "$DOCKER_ENV"
cat > "$HARNESS_ENV" <<'EOF'
DOCKER_GID=4242
E2E_POOL_IMAGE_DIGEST=sha256:0000000000000000000000000000000000000000000000000000000000000000
ROLL_IMAGE_1=a
ROLL_IMAGE_2=a
ROLL_IMAGE_3=a
ROLL_POOL_IMAGE=a
ROLL_POOL_ENV_FILE=/dev/null
ROLL_SECRET_POSTGRES_PASSWORD=x
ROLL_SECRET_JWT_SIGNING_KEY=x
ROLL_SECRET_BOOTSTRAP_ADMIN_PASSWORD=x
ROLL_SECRET_OIDC_STATE_SIGNING_KEY=x
ROLL_SECRET_REDIS_PASSWORD=x
ROLL_SECRET_CLUSTER_ASK_KEY=x
EOF

NO_COMPOSE_MEDIA_PLANE='
import json, sys
label = sys.argv[1]
refused = {"cameras__mediaplane__" + key.casefold() for key in (
    "Enabled", "ControlAddress", "SignallingAddress", "RemuxAddress", "RtspAddress", "Username", "Password",
    "Password_FILE", "Password_REF", "IngestSecret", "IngestSecret_FILE", "IngestSecret_REF", "PlaneReadTimeout",
    "IngestBudget", "WhepWait",
    "EncoderHardware")}
config = json.load(sys.stdin)
for name, service in sorted(config["services"].items()):
    if name in ("media-plane", "media-remux"):
        sys.exit("%s: Compose runs %s, but Reeve deploys the media plane as an application" % (label, name))
    image = (service.get("image") or "").casefold()
    if "mediamtx" in image or "go2rtc" in image:
        sys.exit("%s: %s runs %s, but Reeve deploys the media plane as an application" % (label, name, image))
    leftovers = sorted(key for key in service.get("environment") or {} if key.casefold() in refused)
    if leftovers:
        sys.exit("%s: %s sets %s, which the backend refuses at start" % (label, name, ", ".join(leftovers)))
stale = sorted(name for name in config.get("secrets") or {} if "media_plane" in name.casefold())
if stale:
    sys.exit("%s: the stack declares media plane secrets %r, which Reeve now generates" % (label, stale))
'

INGEST_CHECK='
import json, sys
services = json.load(sys.stdin)["services"]
for pair in sys.argv[1:]:
    name, host = pair.split("=")
    got = services[name]["environment"].get("Cameras__MediaPlane__IngestAddress")
    if got != "http://%s:8080/" % host:
        sys.exit("%s does not give the media plane its own ingest address http://%s:8080/: %r" % (name, host, got))
'

check() {
  label=$1
  shift
  printf 'Checking Compose configuration: %s\n' "$label"
  docker compose --env-file .env.example "$@" --profile '*' config --format json > "$RENDERED"
  python3 scripts/check-compose-secret-sources.py < "$RENDERED"
  python3 -c "$NO_COMPOSE_MEDIA_PLANE" "$label" < "$RENDERED"
}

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

printf 'Checking no multi-replica backend gets the docker socket, and the provider overlay still mounts its CA\n'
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

POOL_COMMON='
import json, sys
config = json.load(sys.stdin)
services = config["services"]
built = config["name"] + "-backend"
pool_tokens = {"default_pool_token", "plugin_pool_token"}
stale_pools = {"default-pool", "plugin-pool"}


def only_default_network(name):
    if set(services[name].get("networks") or {"default": None}) != {"default"}:
        sys.exit("%s is on networks other than default: %r" % (name, list(services[name]["networks"])))


def backend_serves_its_pool(name, advertised, networks=True):
    backend = services[name]
    environment = backend["environment"]
    if any(key.startswith("Plugins__Pools__Default__Token") for key in environment):
        sys.exit("%s is given a default pool token, which the backend refuses at start" % name)
    if pool_tokens & {secret["source"] for secret in backend["secrets"]}:
        sys.exit("%s mounts a pool token: Reeve gives each pool its token as a workload credential" % name)
    section = {key: environment.get("Plugins__Pools__EgressProxy__" + key) for key in ("ListenAddress", "Port", "AdvertisedHost")}
    if section != {"ListenAddress": "0.0.0.0", "Port": "1080", "AdvertisedHost": advertised}:
        sys.exit("%s does not advertise its own egress proxy: %r" % (name, section))
    if (backend.get("depends_on") or {}).keys() & stale_pools:
        sys.exit("%s waits for a pool service, which Reeve deploys as a workload instead" % name)
    if networks:
        only_default_network(name)
    if any(port.get("target") != 8080 for port in backend.get("ports", [])):
        sys.exit("%s publishes a port besides its HTTP port" % name)
'

printf 'Checking the base stack runs no plugin pool and the backend holds no pool token\n'
docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml config --format json \
  | python3 -c "${POOL_COMMON}"'
if stale_pools & set(services):
    sys.exit("the base stack runs a pool: %r" % sorted(services))
if "plugin-pools" in config.get("networks", {}):
    sys.exit("the stack still has a network of its own for the pools")
if pool_tokens & set(config.get("secrets", {})):
    sys.exit("the base stack declares a pool token secret: %r" % sorted(config["secrets"]))
backend_serves_its_pool("backend", "backend")
'
docker compose --env-file .env.example -f docker-compose.yml config --format json \
  | python3 -c "$INGEST_CHECK" backend=backend

printf 'Checking the Docker workloads overlay advertises the egress proxy on the workload network\n'
DOCKER_GID=4242 docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml \
  -f docker-compose.docker-workloads.yml config --format json \
  | python3 -c "${POOL_COMMON}"'
backend_serves_its_pool("backend", "reeve-backend", networks=False)
if "reeve-backend" not in services["backend"]["networks"]["reeve-workloads"].get("aliases", []):
    sys.exit("the backend is not reeve-backend on the workload network, where the pools reach its egress proxy")
'
DOCKER_GID=4242 docker compose --env-file .env.example -f docker-compose.yml -f docker-compose.docker-workloads.yml \
  config --format json \
  | python3 -c "$INGEST_CHECK" backend=reeve-backend

printf 'Checking every multi-replica backend advertises its own egress address and no backend holds a pool token\n'
docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml -f docker-compose.multi.yml \
  config --format json \
  | python3 -c "${POOL_COMMON}"'
if stale_pools & set(services):
    sys.exit("the multi-replica stack runs a pool: %r" % sorted(services))
for name in ("backend", "backend2", "backend3"):
    backend_serves_its_pool(name, name)
for name in ("backend2", "backend3"):
    if services[name].get("image") != built or services[name].get("pull_policy") != "never":
        sys.exit("%s does not run the built image without pulling: %r" % (name, services[name].get("image")))
'
docker compose --env-file .env.example -p reeve-config-probe -f docker-compose.yml -f docker-compose.multi.yml \
  config --format json \
  | python3 -c "$INGEST_CHECK" backend=backend backend2=backend2 backend3=backend3
printf 'Checking the e2e stack runs the default pool as a connecting service with a restart policy and a readiness healthcheck\n'
DOCKER_GID=4242 E2E_POOL_IMAGE_DIGEST=sha256:0000000000000000000000000000000000000000000000000000000000000000 \
  docker compose --env-file .env.example -f docker-compose.e2e.yml config --format json \
  | python3 -c '
import json, sys
services = json.load(sys.stdin)["services"]
backend, pool = services["backend"], services["default-pool"]
if "Plugins__Pools__Default__Token" in backend["environment"]:
    sys.exit("the e2e backend is given a default pool token, which it refuses at start")
if backend["environment"]["E2E__PoolToken"] != pool["environment"]["REEVE_POOL_TOKEN"]:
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
if pool["environment"]["REEVE_POOL_SILO_PORT"] == pool["environment"]["REEVE_POOL_GATEWAY_PORT"]:
    sys.exit("the e2e pool listens on one port for its silo and its gateway")
health = pool["environment"]["REEVE_POOL_HEALTH_PORT"]
if health in (pool["environment"]["REEVE_POOL_SILO_PORT"], pool["environment"]["REEVE_POOL_GATEWAY_PORT"]):
    sys.exit("the e2e pool serves its health on the port of its silo or its gateway")
if "/dev/tcp/127.0.0.1/" + health + " " not in pool["healthcheck"]["test"][-1] or "/healthz" not in pool["healthcheck"]["test"][-1]:
    sys.exit("the e2e pool healthcheck does not ask the health endpoint on its port: %r" % pool["healthcheck"]["test"])
if "default-pool" in backend["depends_on"] or pool.get("depends_on"):
    sys.exit("compose ties the e2e backend and the pool together: up.sh starts the pool only after it seeds the pool row")
image = {key: backend["environment"].get("Workloads__ProductImages__Components__plugin-pool__" + key) for key in ("Ref", "Digest")}
if image["Ref"] != "ghcr.io/reeve-iot/reeve-plugin-pool" or image["Digest"] != "sha256:" + "0" * 64:
    sys.exit("the e2e backend does not pin the pool image it deploys to the digest up.sh pushed: %r" % image)
'

printf 'Checking the roll stack runs its one pool from the environment file the harness writes\n'
docker compose --env-file .env.example --env-file "$HARNESS_ENV" -p reeve-config-probe -f docker-compose.yml \
  -f docker-compose.multi.yml -f docker-compose.roll.yml config --format json \
  | python3 -c '
import json, sys
config = json.load(sys.stdin)
services = config["services"]
if {"default-pool", "plugin-pool"} & set(services) or "plugin_pool_token" in config.get("secrets", {}):
    sys.exit("the roll stack runs a pool besides roll-pool or holds a pool token")
pool = services["roll-pool"]
if pool.get("environment"):
    sys.exit("roll-pool sets its own environment: it takes all of it from the artifact the harness writes: %r" % sorted(pool["environment"]))
if pool.get("pull_policy") != "never" or pool.get("restart") != "unless-stopped":
    sys.exit("roll-pool does not run a local image with a restart policy")
if "/var/lib/reeve" not in [volume["target"] for volume in pool.get("volumes", [])]:
    sys.exit("roll-pool lacks its files volume")
for name in ("backend", "backend2", "backend3"):
    if "roll-pool" in (services[name].get("depends_on") or {}):
        sys.exit("%s waits for the pool, which connects to the backends and not the other way round" % name)
if "registry" not in services:
    sys.exit("the roll stack has no registry for the fixture plugins")
'

check 'Default' \
  -f docker-compose.yml
check 'Docker workloads' \
  --env-file "$DOCKER_ENV" -f docker-compose.yml -f docker-compose.docker-workloads.yml
check 'Single provider with Docker workloads' \
  --env-file "$DOCKER_ENV" -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.docker-workloads.yml
check 'Multi-replica' \
  -f docker-compose.yml -f docker-compose.multi.yml
check 'Single provider' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml
check 'Multi provider' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.multi.yml -f docker-compose.multi.secret-providers.yml
check 'Single Agent' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml \
  -f docker-compose.secret-providers-agent.yml
check 'Multi Agent' \
  -f docker-compose.yml -f docker-compose.secret-providers.yml -f docker-compose.multi.yml \
  -f docker-compose.multi.secret-providers.yml -f docker-compose.secret-providers-agent.yml \
  -f docker-compose.multi.secret-providers-agent.yml
check 'Observation' \
  -f docker-compose.yml -f docker-compose.multi.yml -f docker-compose.observation.yml
check 'Roll' \
  --env-file "$HARNESS_ENV" -f docker-compose.yml -f docker-compose.multi.yml -f docker-compose.roll.yml
check 'End-to-end' \
  --env-file "$HARNESS_ENV" -f docker-compose.e2e.yml
check 'Test' \
  -f docker-compose.test.yml

printf 'All documented Compose configurations are valid.\n'
