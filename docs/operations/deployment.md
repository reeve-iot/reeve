# Deployment

Reeve runs on Docker Compose on a single machine, or on Kubernetes through its Helm chart. Both read
the same settings; [Configuration](configuration.md) names every one of them, and
[Requirements](requirements.md) lists what the host must provide.

Reeve is published as container images and one Helm chart:

| Artifact | Location |
|---|---|
| Backend image | `ghcr.io/reeve-iot/reeve-backend` |
| Frontend image | `ghcr.io/reeve-iot/reeve-frontend` |
| Plugin pool image | `ghcr.io/reeve-iot/reeve-plugin-pool` |
| Matter bridge image | `ghcr.io/reeve-iot/reeve-matter-bridge` |
| Media plane image | `ghcr.io/reeve-iot/reeve-media-plane` |
| Helm chart | `oci://ghcr.io/reeve-iot/charts/reeve` |

A release is tagged with its full version, its minor and major (`1.0.0`, `1.0`, `1`) and `latest`. The chart
version equals the application version, and the chart's default image tags are the images of that release, so
pinning the chart version pins the images. Pin a full version in production, never `latest`.

## What a minimal working install needs

These must be set before the backend starts for the first time. The backend checks the signing key for presence
and a length of at least 32 characters, and the initial password for presence only, so choose strong values.

| Must be set | Why |
|---|---|
| `Authentication:Jwt:SigningKey` | Signs the internal access-token envelope with HMAC-SHA256. At least 32 characters; `openssl rand -base64 64` gives a good one. Identical on every replica |
| `BootstrapAdmin:InitialPassword` | The first administrator. Flagged must-change, so the first sign-in issues a password-change token rather than a session |
| The database connection and its password | The only persistent store. PostgreSQL 18 or newer with TimescaleDB, with `transaction_timeout` and `statement_timeout` at 0 for the role, the database and the session (see below) |
| `ConnectionStrings:ClusterStore` (optional) | Another database for the cluster store (the plugin pools' clusters and the backend cluster); without it the store is the schema `cluster` of the application database ([the cluster store](#the-cluster-store)) |
| `REPLICA_ID` (or `Workflow:Engine:ReplicaId`) | Names this process in the cluster library's membership and the workflow store. Required on every start, a single replica included; a host without one exits before it is built. The chart sets it from the pod name; Compose sets it already |
| An MQTT broker, if an integration needs one | Reeve ships none. Run your own (any MQTT 3.1.1 or 5 broker) and name it in each MQTT plugin instance's settings. Sidecar workloads need none and must not be given broker credentials |

The cluster library checks every database connection it opens and refuses a non-zero
`transaction_timeout` or `statement_timeout` with `TransactionTimeoutNotZero` or
`StatementTimeoutNotZero`. That fails the boot migration, and a replica that does not migrate never
joins. A server-level value counts too, and the application role is held to `statement_timeout` as
well: its fenced and claim transactions refuse at begin.

Reeve needs one writable PostgreSQL primary that every backend replica connects to. Standbys are for failover and for the
optional read-only connection (`ConnectionStrings:ReplicaDatabase`). Multi-primary PostgreSQL is not supported, and
neither is a proxy that sends reads of the main connection to a standby, such as Pgpool-II with load balancing.

Everything else has a working default. The chart holds the backend pod in an init container until PostgreSQL accepts
connections, and Compose starts the backend after PostgreSQL's healthcheck passes. After a host reboot the Docker
daemon restarts containers in no particular order, so the backend also retries PostgreSQL for
`Database:StartupWaitSeconds` (90 s by default) before it exits with code 75. Once the database has answered, an error during
start, such as losing the connection while the migration advisory lock is held, ends the process; the
container restart policy or the pod brings it back.

To run more than one replica, see
[Running multiple replicas](running-multiple-replicas.md). Tracing is off until a collector endpoint is
configured. The Kubernetes workload provider, the Matter bridge, the camera media plane, external
secret providers and GitOps annotations are all off.

Leave the frontend's API base address empty so the single-page application calls the API on its own origin.

The frontend container's nginx proxies `/api/` and `/hubs/` to `REEVE_BACKEND_UPSTREAM` (`host:port`,
`backend:8080` by default) and re-resolves that name every 5 seconds through the nameservers in the
container's own `/etc/resolv.conf`, so a backend recreated on another address is reached again without
restarting the frontend. The name is looked up through DNS only, never `/etc/hosts`: a backend known only
from `extra_hosts`, `--add-host`, Kubernetes `hostAliases` or a `--link` on Docker's default bridge must
be given as an address. nginx's resolver applies no search domains, so the name must be fully qualified
unless the nameserver answers the short name, as Docker's embedded DNS and Podman's aardvark-dns do; the
chart sets the backend Service's full name. To use your own nginx configuration, see
[the frontend container](configuration.md#the-frontend-container).

## Docker Compose

The Compose stack runs the application and its dependencies and nothing else: no identity provider, no
TLS terminator, no metrics stack, no tracing backend. Federate to your own provider, terminate TLS at your
own edge, and point the trace endpoint at any collector.

### Quick start

On a Linux machine with Docker and the Compose plugin, as a user who may use Docker:

```bash
git clone --depth 1 --branch v1.6.0 https://github.com/reeve-iot/reeve.git
cd reeve/deploy
./scripts/setup.sh
docker compose up -d --wait
```

`setup.sh` creates `.env` and the secret files, and never replaces a value or a file that exists. Compose pulls the
published images of the release. Then, in the browser:

1. Open <http://localhost:5173> and sign in as `admin` with the password from
   `secrets/bootstrap-admin-password`, then set your own. A short wizard asks for the time zone, the language and the
   currency.
2. Switch the menu from **Basic** to **Advanced**, open **Extensions > Plugins > Pools** and choose **Deploy pool**. Give
   it an id and a name (`main` and `Main`, for example) and keep the settings it offers. The pool shows **Connected**
   within a minute.
3. Choose **Make default** on the pool.
4. Install plugins from the **Marketplace** tab on the same page. It fills within a few minutes of the first start.

Nothing else has to be configured: Reeve finds the machine's Docker by itself, and pools and plugin containers reach it
on their own network.

### What the stack runs

TimescaleDB, the backend and the frontend, which serves the application on port 5173 and proxies the API to the
backend. `REEVE_VERSION` in `.env` runs the images of another release than the one checked out. To run
images built from the checkout, see [getting started](../development/getting-started.md#running-the-stack).

`setup.sh` generates the files under `deploy/secrets/`, in a directory only its owner can enter, and writes two
settings to `.env`: `COMPOSE_FILE`, which adds [the Docker workloads overlay](#the-docker-socket), and `DOCKER_GID`, the
group that owns the Docker socket.

`docker compose up -d --wait` returns once every service is healthy; without `--wait` it returns while the backend is
still starting, and the page shows an error until the backend answers. `docker compose ps` shows the state at any time:
the backend's health check asks `/health/ready`, gives the first start five minutes, and reports `unhealthy` after three
failed checks in a row. Compose restarts a backend that exits, not one that is `unhealthy`.

The loopback ports (`POSTGRES_PORT`, `BACKEND_PORT`, `FRONTEND_PORT`) can be moved in `.env` when another stack holds
them. The Swagger UI is served only by a backend in the Development environment, not by this stack.

For a furnished home to try things in, choose **Seed demo content** in **System > Home settings** once a pool is the
default. It adds rooms, simulated devices, scenes and workflows, and needs a pool because it installs the virtual devices
plugin.

### Reaching it from other devices

The services bind their ports to loopback. Set `FRONTEND_BIND` in `.env` to the address the frontend is to be published
on, for your reverse proxy or for the whole network (`0.0.0.0`). Publish the frontend, never the backend: embedded pages
need one shared origin.

- Behind a reverse proxy set `FORWARDEDHEADERS__FORWARDLIMIT=2` in `.env` (`3` with the multi-replica overlay), or the
  per-address sign-in lock counts every client as the proxy, and narrow `TRUST_SUBNETS` to the frontend's network and
  your proxy; see [forwarded headers](configuration.md#forwarded-headers-and-the-counted-client-address).
- An HTTPS proxy must send `X-Forwarded-Proto: https`, or cookies are not marked `Secure`. Caddy and Traefik send it; in
  nginx set `proxy_set_header X-Forwarded-Proto $scheme;`. A browser that signed in over HTTPS cannot sign in over plain
  HTTP on the same host name, because it keeps the `Secure` cookie.
- Browsers offer passkeys only over HTTPS, apart from `localhost`. For passkeys on your host name, set
  `AUTHENTICATION__WEBAUTHN__RPID` and `AUTHENTICATION__WEBAUTHN__ORIGIN` as well; see
  [Authentication](configuration.md#authentication).
- The media plane, when Reeve deploys it as an [application](media-plane.md#deploying-it) with
  `network.externalService` set to `host`, publishes port 8189 on all interfaces. The Matter bridge
  ([application](matter-bridge.md#deploying-it)) runs on the host network, so its ports (5540, 5541 and 8090) are on
  every interface.

### Checking the stack

`./scripts/smoke-quickstart.sh` boots the default stack as its own Compose project, `reeve-smoke`, and checks
the URLs an operator reaches after the first `docker compose up -d`, exiting non-zero if a service does not
become healthy or any check fails. On exit it removes that project with `docker compose down -v`, deleting its
volumes, unless `--keep` is passed. It never touches a stack started with a plain `docker compose up -d`, but
that stack's ports must be free while it runs. No CI job runs it.

| Request | Expected |
|---|---|
| `GET http://localhost:5173` | 200 with the Reeve page title |
| `GET http://localhost:5173/healthz` | 200 (nginx liveness) |
| `GET http://localhost:5173/api/devices` | 401: the proxy reaches the backend, which requires sign-in |
| `GET http://localhost:5173/settings/tokens` | 200 with the application shell (deep links resolve) |

It uses `deploy/.env`, creating it from `demo.env.example` when missing; `--build` builds the images from the checkout
instead of pulling them.

### The cluster store

The backend keeps the state of its Orleans clusters in the PostgreSQL schema `cluster`: each plugin pool's membership and
grain state, and the membership and reminders of the backend cluster, whose silos are the backend replicas themselves
([the backend cluster](../architecture/cluster.md#the-backend-cluster)). By default that schema is in the application database, beside the application's own tables, and
`ConnectionStrings:ClusterStore` is not set. The backend creates the schema if it is missing and installs everything the store
needs into it (the tables and functions of Microsoft.Orleans' PostgreSQL scripts and one version table) by itself at
boot under the boot lock, so the store needs no migration. The application's role needs `CREATE` on the database; in
the default layout it owns the database, which is enough.

Set `ConnectionStrings:ClusterStore` to keep the store in another database, on this server or another one. The schema is
still `cluster`. The role in that string needs `CREATE` on that database, and it has a password of
its own, never the application's:

```sql
CREATE ROLE reeve_cluster_store LOGIN PASSWORD '<password>';
CREATE DATABASE reeve_cluster_store OWNER reeve_cluster_store TEMPLATE template0;
```

Without a password in the connection string, set `ClusterStore:Password`; it accepts the same sources as the other secret
settings (`ClusterStore__Password`, `_FILE` or `_REF`) and is merged into `ConnectionStrings:ClusterStore` only.

Whatever is in the schema `cluster` belongs to the store: when the store changes, the backend drops the schema with
`CASCADE` and creates it again. Only that schema is dropped, with whatever was made to depend on it (views, foreign keys), and the backend checks nothing else in the
database: what else the database holds is yours to decide.

The store is disposable, so it needs no backup. The backup script leaves the schema out, and after a restore the
backend installs it again at its start ([after a restore](backup-and-restore.md#restoring)).

The Compose stacks use the default layout and set nothing for the store. On Helm the default is the same; a database of
its own is `postgresql.clusterStore.database` ([the cluster store on Helm](helm-values.md#the-cluster-store)).

Every replica is a silo and listens on `BackendCluster:SiloPort` (11111), which the replicas must reach on each other. The
Compose stacks need nothing, because the replicas share a network and each advertises its container address; the chart sets the
pod address and `backend.silo.port`. Set `BackendCluster:AdvertisedAddress` to an IP address (never a host name) when a replica has
more than one non-loopback address and the first is not the one its peers reach.

A change of Microsoft.Orleans' PostgreSQL scripts or of Reeve's store revision changes the store, and the release that carries it is a
full stop ([upgrading](upgrading.md#the-full-stop)): a backend that finds the store at another version while other
replicas are running refuses to change it.

### Two traps on Compose

- **Point the database data directory at a subdirectory of the mount**, not at the mount root. The
  PostgreSQL 18 image refuses to initialise at the root and exits non-zero, while a long-lived volume
  created under another layout keeps working, so the failure appears only on a from-nothing boot. The
  shipped file sets `PGDATA=/var/lib/postgresql/data/pgdata`.
- **Raise `max_connections` together with the pools.** The shipped database runs with
  `max_connections=100`. `Database:Pool:MaxSize` draws on that budget; raise both together.

### The Docker socket

Reeve runs pools, plugin containers, the Matter bridge and the media plane on the machine's own Docker, which it reaches
through the Docker socket. `docker-compose.docker-workloads.yml` mounts the socket into the backend, adds the socket's
group to it and joins it to the network `reeve-workloads`. `setup.sh` turns the overlay on.

Neither installing nor running Reeve needs root: the backend, the frontend and the pools run as unprivileged users. The
socket itself is powerful, though. With Docker in its default mode, whoever controls the backend can start a privileged
container and so control the machine. Plugins and workflow scripts run in the pool, which does not get the socket. See
[the Docker socket](../architecture/security/plugin-trust.md#the-docker-socket) for the details.

**Without root on the machine at all.** Install [rootless Docker](https://docs.docker.com/engine/security/rootless/) and
run the same quick start as the user it belongs to. `setup.sh` recognises it and sets `DOCKER_SOCKET` and `DOCKER_GID` for
it. The socket then grants what that user may do, not root. Workloads that need the host's devices or are privileged are
limited there.

**Without the socket.** Remove `COMPOSE_FILE` from `.env` before the first start. Reeve then uses the Manual provider: it
renders each pool and plugin container, and you run them ([the Manual
provider](plugin-pools.md#with-the-manual-provider)).

- `COMPOSE_FILE` in `.env` makes every `docker compose` command in `deploy/` include the overlay. With it, Compose does not
  merge a `docker-compose.override.yml` on its own; list that file too if you keep one. A command with `-f
  docker-compose.yml` alone recreates the backend without the socket, and Docker workloads stop being managed until the
  overlay is back.
- `DOCKER_GID` is the group that owns the socket. The overlay refuses to start without it.
- If Compose reports that the network `reeve-workloads` already exists with other properties, remove it once with
  `docker network rm reeve-workloads` and start the stack again.
- One stack per host can use the overlay, because the network has a fixed name.
- The Docker provider drives the one daemon its backend reaches. The multi-replica overlay mounts no socket on its
  replicas, so do not combine the two; see [Workload providers](#workload-providers).

### Supplying secrets from files

Each secret setting accepts the setting itself or its `_FILE` counterpart. Compose mounts a Docker secret
and passes only its path:

```yaml
services:
  backend:
    secrets: [jwt_signing_key, bootstrap_admin_password]
    environment:
      Authentication__Jwt__SigningKey_FILE: /run/secrets/jwt_signing_key
      BootstrapAdmin__InitialPassword_FILE: /run/secrets/bootstrap_admin_password
secrets:
  jwt_signing_key: { file: ./secrets/jwt-signing-key }
  bootstrap_admin_password: { file: ./secrets/bootstrap-admin-password }
```

- The stack reads `deploy/secrets/postgres-password`, `jwt-signing-key`, `bootstrap-admin-password` and
  `oidc-state-signing-key`. The database password file is
  shared by PostgreSQL and the backend; the backend receives a non-secret connection string plus
  `Database__Password_FILE`. The script creates no pool token: Reeve generates each pool's token and keeps it
  ([plugin pools](plugin-pools.md#the-token-and-its-rotation)).
- `bootstrap-secrets.sh` keeps `deploy/secrets/` at mode 0700 and the files at 0644, so the non-root
  backend user can read the bind-mounted secrets while other host users cannot enter the directory. It
  corrects the modes of an existing directory without changing contents. `deploy/secrets/` is ignored by
  git.
- A file source drops one final line break. If a file is rendered after start, the host waits up to
  120 seconds for it (`REEVE_SECRET_FILE_TIMEOUT_SECONDS` changes the limit).
- Never set both a value and its `_FILE` source. `scripts/compose-config-check.sh` renders every supported file
  combination and refuses a service that has two sources for one secret ([the
  script](secrets.md#supported-compose-file-combinations)).
- Keep the same files available to every backend in the multi-replica overlay.

Key-ring wrapping with a key-encryption key (KEK) is opt-in. Add the secret to every backend service
(including each one in `docker-compose.multi.yml`) and point the setting at it:

```yaml
services:
  backend:
    secrets: [dataprotection_kek]
    environment:
      DataProtection__Kek_FILE: /run/secrets/dataprotection_kek
secrets:
  dataprotection_kek:
    file: ./secrets/dataprotection-kek
```

The file holds the base64 encoding of 32 random bytes. Wrapping is one-way for a binary that does not
understand the recorded decryptor; read [Secrets](secrets.md#data-protection-kek) and
[Configuration](configuration.md#data-protection-key-encryption-key) before turning it on.

Vault or OpenBao references, the OpenBao Agent variant and the optional profile credential overlays are
in [Secrets](secrets.md).

### Applications instead of profiles

No Compose file has a profile. The Matter bridge and the camera media plane are applications Reeve deploys through its
workload provider ([Matter bridge](matter-bridge.md#deploying-it), [media plane](media-plane.md#deploying-it)); the
media plane needs [the Docker workloads overlay](#the-docker-socket).

### The plugin pool

The stack starts without a pool, and no plugin can be installed until you have deployed one in the panel ([quick
start](#quick-start)). What a pool runs with is in [plugin pools](plugin-pools.md#the-pool-of-the-compose-stack). A
multi-replica stack deploys its pools with the Manual provider ([plugin
pools](plugin-pools.md#with-the-manual-provider)).

### Stopping the stack

The backend stops within 45 s (`Hosting:ShutdownTimeoutSeconds`), and its `stop_grace_period` is 55 s. Docker's default of
10 s is shorter than the host's stop window, so a stack without it is killed part-way through stopping. Set both on a
backend you add or in a Compose file you write.

### Single-replica coordination costs

A single-replica installation runs as a cluster like any other. The
cluster library's lease, its unit kinds and its held mutexes run at every replica count: a single node
starts its unit kinds one placement pass after it serves, grants no mutex before it serves or while it is
fenced, and a PostgreSQL outage long enough to fence it stops its unit kinds. Read
[Running multiple replicas](running-multiple-replicas.md) before scaling out.

## Kubernetes and Helm

### Quick start on Kubernetes

On a cluster with Kubernetes 1.30 or newer and a default StorageClass, with Helm 3.8 or newer:

```bash
BASE=https://raw.githubusercontent.com/reeve-iot/reeve/v1.6.0/deploy/helm/quickstart

kubectl create namespace reeve
kubectl -n reeve create secret generic reeve-secrets \
  --from-literal=database-password="$(openssl rand -hex 32)" \
  --from-literal=jwt-signing-key="$(openssl rand -hex 64)" \
  --from-literal=oidc-state-signing-key="$(openssl rand -hex 48)" \
  --from-literal=bootstrap-admin-password="$(openssl rand -hex 16)"
kubectl -n reeve apply -f $BASE/database.yaml
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve --version 1.6.0 \
  --namespace reeve -f $BASE/values.yaml
```

This runs PostgreSQL with TimescaleDB in a single pod, the backend and the frontend, all as unprivileged users. Wait for
the backend, read the administrator's password and open the application:

```bash
kubectl -n reeve rollout status deployment/reeve-backend
kubectl -n reeve get secret reeve-secrets -o jsonpath='{.data.bootstrap-admin-password}' | base64 -d; echo
kubectl -n reeve port-forward service/reeve-frontend 5173:80
```

1. Open <http://localhost:5173> and sign in as `admin` with the password the second command printed, then set your
   own. A short wizard asks for the time zone, the language and the currency.
2. Switch the menu from **Basic** to **Advanced**, open **Extensions > Plugins > Pools** and choose **Deploy pool**. Give
   it an id and a name (`main` and `Main`, for example) and keep the settings it offers. The pool shows **Connected**
   within a minute.
3. Choose **Make default** on the pool.
4. Install plugins from the **Marketplace** tab on the same page. It fills within a few minutes of the first start.

Nothing else has to be configured: the values file switches the [workload provider](#enabling-the-workload-provider) on,
and Reeve finds the cluster it runs in and runs the pools and plugin containers in its own namespace.

To reach Reeve under a host name, add an [Ingress](#ingress). The database of the quick start has one instance and no
backup: for a standby and automatic failover use [CloudNativePG](#postgresql-with-a-standby-cloudnativepg) instead of
`database.yaml`. For more than one replica see [running multiple replicas](running-multiple-replicas.md).

### Installing the chart with your own values

```bash
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve --version 1.6.0 \
  --namespace <namespace> --create-namespace \
  -f values.yaml
```

`helm show values oci://ghcr.io/reeve-iot/charts/reeve --version 1.6.0` prints every value with its default, and the
[chart README](../../deploy/helm/reeve/README.md) builds a `values.yaml` for a production install step by step.
Every value is described in [Helm chart values](configuration.md#helm-chart-values). The chart bundles no
PostgreSQL: it points at a database you run. To install from a checkout instead, pass `./deploy/helm/reeve`
in place of the OCI reference.

The chart fails the render when a production-critical secret is missing or still holds a shipped
placeholder. Render the chart with the real values before every upgrade; the render catches that
before anything changes.

The backend is one Deployment. An update stops every backend pod before the new ones start
(`backend.strategy: Recreate`, the default); `RollingUpdate` replaces the pods one by one and is for a release without a
migration ([updates of the backend](helm-values.md#updates-of-the-backend)). The first new pod migrates the database
under a lock, and the others wait for it ([database migration](helm-values.md#database-migration)).

```bash
kubectl get pods -n <namespace>
kubectl logs -n <namespace> deployment/reeve-backend
```

### Secrets in the chart

For the JWT signing key, the bootstrap administrator password, the OIDC state signing key and the database
password, set exactly one source under the setting: `value`, `existingSecret`, `externalSecret`, `file` or
a provider `ref`.

```yaml
secrets:
  jwtSigningKey:
    externalSecret:
      storeRef: { name: vault-backend, kind: ClusterSecretStore }
      remoteRef: { key: reeve/jwt-signing-key, property: value }
database:
  password:
    externalSecret:
      storeRef: { name: vault-backend, kind: ClusterSecretStore }
      remoteRef: { key: reeve/database, property: password }
```

The chart mounts the source and hands the backend the `_FILE` form. A `file` path must be available
through `backend.extraVolumes` and `backend.extraVolumeMounts`, for example a Secrets Store CSI volume.
Two configured sources fail `helm template` with the setting and the conflicting source names. OIDC
provider credentials, client secrets included, are configured in the administration UI and stored in the
database, or declared as `Managed:Oidc` managed configuration; the chart has no OIDC provider values.

The Data Protection current and previous KEKs use the same source shapes under `dataProtection.kek` and
`dataProtection.kekPrevious`, limited to an operator-created `existingSecret`, a mounted `file` or a
provider `ref`. Helm refuses `value` and `externalSecret` there, because the chart renders no Secret for a
key-encryption key.

```yaml
dataProtection:
  kek:
    ref: vault:reeve/dataprotection#kek
  kekPrevious:
    existingSecret: reeve-dataprotection-kek-previous
```

### Enabling the workload provider

Pools, and so every plugin, need the Kubernetes workload provider. It is off by default in the chart, because it is a real
expansion of what the backend may do in the cluster; the quick start switches it on. Enabling it
(`workloads.kubernetes.enabled: true`) renders a Role and RoleBinding for the
backend's ServiceAccount, in the release namespace unless `workloads.kubernetes.namespace` names another.
The chart creates no network policy; under a default-deny policy of your own the backend pods need egress to the API
server (ports 443 and 6443 for an in-cluster one, see [Network policy](#network-policy)), or every provider call fails
with "cannot reach API server".

The Role grants exactly what the provider uses:

| Resource | Verbs | Used for |
|---|---|---|
| Deployments, DaemonSets | create, patch, get, list, delete | One controller per plugin workload, written by server-side apply |
| Pods, pods/log | get, list, watch | Status, health, log tailing, event-driven reconcile on the workload-instance label |
| Jobs | create, patch, get, list, delete | One per Ready node for per-node scans; leftovers are reaped |
| Services | create, patch, get, list, delete | The metrics port and the gateway and adapter endpoints |
| Secrets | create, patch, get, list, delete | The workload token and adapter configuration. Create, list and delete cannot be scoped by name, so this is read and delete over every Secret in the namespace |
| PersistentVolumeClaims | get, create, patch, delete | Existence, hand-over, online resize (grow only) and ownership metadata |
| Events | list | Shown in the workload detail pane |
| ConfigMaps | get | Reading an operator-created ConfigMap for a curated mount |
| ResourceQuotas | get, list | Deciding whether a workload needs default requests and limits, and how much room the quota leaves |
| LimitRanges | get, list | Honouring the namespace's default requests and limits when a quota requires them; without it a LimitRange is assumed absent |
| NetworkAttachmentDefinitions | get, list | The network-attachment picker reads every one in the namespace |

A ClusterRole that grants `get` and `list` on nodes always renders with the provider, because per-node
scans enumerate Ready nodes. The optional read-only ClusterRole behind
`workloads.kubernetes.clusterRole.enabled` adds `get` on namespaces (the pod-security preflight reads their
enforcement labels) and on PersistentVolumes (relocate reads a bound volume's node affinity); the
connection test needs it. The backend ServiceAccount stays in the release namespace even when the Role
lives in a dedicated workloads namespace.

Name the workloads namespace in Integrations, Workloads before moving Reeve's own release to another
namespace. Left empty, it follows the release, and Reeve then recreates every workload in the new namespace
while the old objects keep running.

For an out-of-cluster backend use the remote-connection mode with a self-contained kubeconfig: embedded
certificate and token data, no file references, no exec or auth-provider plugins, and no skip-verify even
alongside a certificate authority. Anything else is a named validation error at save time. Save first,
then test the connection: the test builds from the stored settings. Apply the workloads Role and binding
on the remote cluster, bound to the kubeconfig identity.

### Installed plugin artifacts

Installed plugins live in the cluster's object storage, and the database records what is installed. No plugin ships inside
the image, and none needs a volume: a pod that starts with an empty disk offers every installed plugin
([where an installed artifact lives](../reference/plugin-installs.md#where-an-installed-artifact-lives)).

### Node preparation

Label the nodes that carry hardware, then pin the workloads that need it: `reeve-iot.dev/ble`,
`reeve-iot.dev/has-thread-radio`, `reeve-iot.dev/lan-reachable`.

- A privileged adapter needs the namespace's pod-security level to permit privileged pods. Keep the
  stricter warn and audit levels.
- Host prerequisites are the node's job: the Bluetooth daemon running, the tun module loaded and
  persisted, a stable serial link for a USB radio, unfiltered multicast on the LAN. An adapter that comes
  up degraded names the requirement it is missing.
- A declared image platform is hard node affinity. An architecture mismatch is an install error rather
  than a crash loop.
- A topology-bound storage class pins a radio volume to the node it first landed on, and it can never
  move. Back critical volumes with a class that survives node loss, or expect to move that data yourself
  after a node dies: relocate warns about such a volume but never moves or deletes it.
- Device paths are discovered on demand: a per-node discovery workload on Kubernetes, a one-shot helper
  you approve under Docker. Manual entry is the fallback.

### Network policy

The chart creates no NetworkPolicy. Its pods are therefore open to each other and to every destination outward
unless you add policies of your own. The chart cannot write them for you: what a policy has to allow depends on
the plugins you run, the cameras and devices they dial and the ports those use, and an on/off switch cannot
express that. A policy takes effect only where the cluster's network plugin enforces NetworkPolicy; a cluster whose
plugin does not accepts the objects and ignores them, so check enforcement on your cluster before you rely on a
policy.

Setting any `networkPolicy.*` value is refused at render, with a message that points here.

Every pod the chart ships wears the same `app.kubernetes.io/name` and `app.kubernetes.io/instance` labels (the
instance is the release name), and a label selector matches any superset of the labels it lists. Select by
`app.kubernetes.io/component` as well, or a policy captures every pod of the release. The components are
`backend` (the backend pods) and `frontend`. A
plugin pool, the media plane and the Matter bridge are not pods of the chart: the Kubernetes workload provider runs it, like
every workload, in the workloads namespace (`workloads.kubernetes.namespace`, the release namespace by default).

Every Kubernetes resource of a Reeve workload (its pods, Service and the rest) wears two labels of its own:
`reeve-iot.dev/module`, the id of the module the workload belongs to, and `reeve-iot.dev/workload`, the workload's id
in that module's manifest. An application's module id is its application type (`plugin-pool`, `media-plane`,
`matter-bridge`) and a plugin's is its plugin type id. A workload id is unique only within its module, so select with
both labels. The pool of the native plugins is `reeve-iot.dev/module: plugin-pool` with `reeve-iot.dev/workload:
plugin-pool`, the media plane `media-plane` with `media-plane`, and the Matter bridge `matter-bridge` with
`matter-bridge`. An installation upgraded to a release that sets these labels applies every workload again once, so each
restarts once.

#### Who dials whom

The ports follow the chart's values; the defaults are shown. A policy that selects a pod for ingress or egress
refuses everything it does not list, so each row below is a hop your policy has to keep if it selects the pods on
either end.

| From | To | Port | Applies when |
|---|---|---|---|
| Ingress controller | Backend pods | TCP 8080 (the pod's port; the backend Service's `service.backend.port`, default 80, targets it) | Ingress in use |
| Ingress controller | Frontend pods | TCP 8080 | Ingress in use |
| Frontend pods | Backend pods | TCP 8080 (the frontend proxies to the backend Service, whose `service.backend.port` targets it) | Always |
| Frontend pods | Cluster DNS | UDP and TCP 53 | Always |
| Matter bridge | Backend pods | TCP 8080 (the bridge dials the backend; it runs on the host network, so the traffic leaves from the node and pod-selector rules do not match it) | The bridge application is deployed |
| Matter bridge | Cluster DNS | UDP and TCP 53 | The bridge application is deployed |
| Prometheus | Backend pods | TCP 8080, path `/metrics` | `prometheus.enabled` and `prometheus.serviceMonitor.enabled` |
| Backend pods | Other backend pods | TCP 11111 (`backend.silo.port`): the backend cluster's silo, mutual TLS, dialled by every replica to every other, to the pod address | Always |
| Backend pods | PostgreSQL | The port in the CNPG Secret with `useCnpgSecret`, else `postgresql.external.port` (default TCP 5432) | Always |
| Backend pods | MQTT broker the integrations name | TCP 1883 and 8883 (a broker on another port needs its own rule) | An MQTT integration |
| Backend pods | Cluster DNS (the `kube-system` namespace) | UDP and TCP 53 | Always |
| Backend pods | OIDC provider | TCP 443 | External OIDC |
| Backend pods | Secret provider | The port of its `address`: 443 for `https` and 80 for `http` unless the address names one | `secretProviders` set; a policy matches addresses, not DNS names, so a provider named by DNS needs its resolved addresses |
| Backend pods | Error-reporting host of the backend DSN | The DSN's port: 443 for `https` and 80 for `http` unless it names one | `errorReporting.backend.enabled` |
| Backend pods | Kubernetes API server | TCP 443 and 6443 (a server on another port needs its own rule) | `workloads.kubernetes.enabled` |
| Backend pods | Media plane workload pod | TCP 9997 (control), 8889 (signalling) and 1984 (remux) | The media plane application is deployed |
| Media plane workload pod | Backend pods | TCP 8080 on the pod address (`Cameras__MediaPlane__IngestAddress`) | The media plane application is deployed |
| Media plane workload pod | Cluster DNS | UDP and TCP 53 | The media plane application is deployed |
| Viewers and cameras | Media plane workload pod | 8189, UDP and TCP, from any source | The media plane application is deployed and published |
| Media plane workload pod | Cameras and STUN servers | Addresses and ports your plugins and the plane's `stunUrls` choose; STUN queries are UDP egress and the answers return on 8189 | The media plane application is deployed |
| Pool workload pods | Backend pods | TCP 8080 on the Service's target, and `backend.poolEgressProxy.port` (default TCP 1080) on the pod address of the backend replica that holds the binding | A pool is deployed |
| Backend pods | Pool workload pods | TCP 30000, the pool's Orleans gateway port | A pool is deployed |
| Pool workload pods | Pool workload pods of the same pool | TCP 11111, the silo port, and TCP 30000, the gateway port | A pool is deployed |
| Pool workload pods | Cluster DNS | UDP and TCP 53 | A pool is deployed |
| Pool workload pods | Devices and services a plugin dials directly | Whatever the plugin uses on the site network | A pool is deployed |
| Sidecar workload pods | Backend pods (the workload gateway) | TCP 8080; a policy matches the pod port the Service targets, not `service.backend.port` | Orchestrated sidecar workloads |

The backend pods dial the gateway port of every pool pod and the pool pods of one pool dial each other's silo and gateway ports; both ports speak mTLS ([the pool's silo and its ports](plugin-pools.md#the-pools-silo-and-its-ports)). The readiness probe of a pool pod on TCP 8081 comes from the kubelet of its node, which a network policy does not block, so it needs no rule. The proxy listens on every address of each backend pod and a pool dials the pod address of
the backend replica that holds the binding, so the pool hop is to a backend pod's address on the proxy port, not to the backend
Service, which does not carry the port. A host-network pod (the Matter bridge, a host-network adapter) egresses from the
node's own namespace, and pod-selector rules do not cover it. The chart ships no policy and sets none.

#### Examples to adapt

The policies below are examples, not a recommended configuration. Each one cuts off traffic that your
installation may need, as stated with it. Replace `my-release` with your release name and check the namespace.

Allow the workload pods to reach only the backend and DNS, and accept no connection, which also blocks the backend's calls to the pools' gateway port: the pool policy below opens that port and the pool rows of the table above add the rest. It assumes a workloads namespace
of its own, `reeve-workloads` here, with the release in `my-namespace`, and selects every pod in it: the pools, so every native plugin runs under it, and
the sidecar workloads. It cuts off every socket a plugin or a sidecar opens itself to a device or service on the site
network, and any name server other than the cluster's: what such a plugin needs has to go through the backend's egress
proxy or be added as a rule. It also cuts off the media plane, which the backend and viewers dial and which dials cameras
and STUN servers: with the plane deployed, add its rows from the table above.

```yaml
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: my-release-workloads
  namespace: reeve-workloads
spec:
  podSelector: {}
  policyTypes:
    - Ingress
    - Egress
  egress:
    - to:
        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: my-namespace
          podSelector:
            matchLabels:
              app.kubernetes.io/name: reeve
              app.kubernetes.io/instance: my-release
              app.kubernetes.io/component: backend
      ports:
        - protocol: TCP
          port: 8080
        - protocol: TCP
          port: 1080
    - to:
        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: kube-system
      ports:
        - protocol: UDP
          port: 53
        - protocol: TCP
          port: 53
```

Select the pool alone and give it the traffic it needs. A pool dials the backend pods' port and the backend's egress
proxy (`backend.poolEgressProxy.port`, 1080 by default) on the pod address of the backend replica that holds the
binding, cluster DNS, the silo and gateway ports of the other pool pods, and every device and MQTT broker its plugins
talk to directly, so a default-deny installation adds a rule for each of them: the example opens the MQTT ports to a
broker address and leaves the plugins' device ports to you. It accepts the backend pods on the gateway port and the
other pool pods on both ports; the pool's certificates keep the pods of another pool out.

```yaml
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: my-release-plugin-pool
  namespace: reeve-workloads
spec:
  podSelector:
    matchLabels:
      reeve-iot.dev/module: plugin-pool
      reeve-iot.dev/workload: plugin-pool
  policyTypes:
    - Ingress
    - Egress
  ingress:
    - from:
        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: my-namespace
          podSelector:
            matchLabels:
              app.kubernetes.io/name: reeve
              app.kubernetes.io/instance: my-release
              app.kubernetes.io/component: backend
      ports:
        - protocol: TCP
          port: 30000
    - from:
        - podSelector:
            matchLabels:
              reeve-iot.dev/module: plugin-pool
              reeve-iot.dev/workload: plugin-pool
      ports:
        - protocol: TCP
          port: 11111
        - protocol: TCP
          port: 30000
  egress:
    - to:
        - podSelector:
            matchLabels:
              reeve-iot.dev/module: plugin-pool
              reeve-iot.dev/workload: plugin-pool
      ports:
        - protocol: TCP
          port: 11111
        - protocol: TCP
          port: 30000
    - to:
        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: my-namespace
          podSelector:
            matchLabels:
              app.kubernetes.io/name: reeve
              app.kubernetes.io/instance: my-release
              app.kubernetes.io/component: backend
      ports:
        - protocol: TCP
          port: 8080
        - protocol: TCP
          port: 1080
    - to:
        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: kube-system
      ports:
        - protocol: UDP
          port: 53
        - protocol: TCP
          port: 53
    - to:
        - ipBlock:
            cidr: 192.0.2.10/32
      ports:
        - protocol: TCP
          port: 1883
        - protocol: TCP
          port: 8883
```

Accept traffic to the backend pods from the ingress controller only. This cuts off everything else that dials the
backend: the frontend, the Matter bridge, the pool workload pods (add rules for the
ports in the table), the media plane when it ingests from the backend, sidecar workloads and a Prometheus scrape.
Add the frontend and the Matter bridge as sources when they run. Adjust the namespace and pod labels
to your controller's.

```yaml
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: my-release-backend-ingress
spec:
  podSelector:
    matchLabels:
      app.kubernetes.io/name: reeve
      app.kubernetes.io/instance: my-release
      app.kubernetes.io/component: backend
  policyTypes:
    - Ingress
  ingress:
    - from:
        - namespaceSelector:
            matchLabels:
              kubernetes.io/metadata.name: ingress-nginx
          podSelector:
            matchLabels:
              app.kubernetes.io/name: ingress-nginx
      ports:
        - protocol: TCP
          port: 8080
```

Sidecar pods that the backend orchestrates are not pods of the chart. Under a default-deny policy of your own they
need exactly one application egress, the backend Service, plus name resolution. Select them by the installation or
workload-instance label. Never open broker egress for a sidecar: its control plane is a backend-terminated
WebSocket session, not a broker topic.

### Ingress

The chart renders two Ingress objects, because ingress-nginx reads timeouts per Ingress: one for the
application and `/api`, one for `/hubs` and `/ws/workloads`, which stay open for hours. A path without a
`service` sends the backend-owned prefixes (`/api`, `/hubs`, `/ws/workloads`) to the backend and
everything else to the frontend. Your `ingress.annotations` win on both.

- **No session affinity is needed, but WebSocket upgrades are.** Clients open the hub WebSocket without a
  negotiate call, so plain round-robin across replicas works and nothing falls back to long polling; see
  [Running multiple replicas](running-multiple-replicas.md#load-balancing-without-session-affinity).
- **Raise the reverse proxy's read and idle timeout above the heartbeat interval.** The workload gateway
  pings about every 25 seconds, inside a stock 60-second default, but a shorter proxy timeout drops
  sessions at a fixed interval.
- **Skip a backend that does not answer, and never repeat a slow request.** The rules below are for any proxy
  between a client and the backend, the one you supply yourself included.
- **Camera streams need the application's origin, response buffering off and long read timeouts**: a
  motion-JPEG response never ends.
- **Do not enable compression on the API or hub paths** (`use-gzip`, `enable-brotli`, or a proxy's own
  gzip). The backend compresses JSON itself and leaves secret-bearing responses uncompressed; see
  [Secrets and audit](../architecture/security/secrets-and-audit.md).
- **Count the proxies in front of the backend.** Client addresses come from `X-Forwarded-For` only through
  trusted hops; with the wrong trust every client appears as one address and rate limits and the sign-in
  lock hit everyone. See [Forwarded headers](configuration.md#forwarded-headers-and-the-counted-client-address).

#### What a proxy in front of the backend must do

| Rule | Why |
|---|---|
| Give a backend about 2 s to accept a connection | A backend on a machine that lost its power refuses nothing, it only stays silent. Common defaults wait 5 to 60 s |
| Send the request to another backend when the connection failed, or when the answer is a 503 and the method is idempotent (a GET) | In both cases nothing was done yet: the request never arrived, or the backend refused it. Three tries are enough |
| Never send a request again after a few seconds (the shipped files use 5 s), and never after a read timeout | A slow request may still be running, and one that timed out may have been carried out. Sent again, it happens twice |
| Wait for an answer on `/api` for at least `cluster.proxyReadTimeoutSeconds` (120 s), and keep `/hubs` and `/ws/workloads` open for an hour | A shorter wait cuts off a change that was saved |

The balancer of the multi-replica Compose overlay (`deploy/balancer/nginx.conf`) follows these rules. The nginx of the
frontend has a single backend address, so it has the 2 s and nothing to send a request to again.

The chart sets the rules as annotations of ingress-nginx on both of its Ingress objects:

| Annotation (`nginx.ingress.kubernetes.io/`) | Value |
|---|---|
| `proxy-connect-timeout` | `2` |
| `proxy-next-upstream` | `error timeout http_503` |
| `proxy-next-upstream-tries` | `3` |
| `proxy-next-upstream-timeout` | `5` |
| `proxy-read-timeout` | `cluster.proxyReadTimeoutSeconds`; `3600` for `/hubs` and `/ws/workloads` |

ingress-nginx is no longer maintained, and every other controller ignores its annotations. With another controller, or a
load balancer of your own, set the same rules in the way that product offers.

### PostgreSQL with a standby (CloudNativePG)

The chart ships no `Cluster` manifest; point it at a database you run, such as a CloudNativePG cluster.
With a standby, choose one of two ways to replicate:

- **Asynchronous**, which is CloudNativePG's default and needs no setting. A commit never waits for the standby. A
  crash of the primary may lose the last second of changes.
- **Synchronous with `dataDurability: preferred`.** A commit waits for the standby while there is a healthy one, and
  goes on without it while there is none. A crash of the primary may lose the last second of changes only while the
  standby is away.

```yaml
spec:
  instances: 2
  postgresql:
    synchronous:
      method: any
      number: 1
      dataDurability: preferred
    parameters:
      wal_receiver_status_interval: "1s"
```

Do not use `dataDurability: required` with two instances: every write then blocks while the only standby is
unavailable, including CloudNativePG's own restart of it during an operator upgrade or a node drain.

- **`wal_receiver_status_interval: "1s"`** belongs to synchronous replication. With PostgreSQL's default of 10 seconds
  a synchronous commit stalls for about that long, and every write waits behind it.
- **The replication warning.** With asynchronous replication every replica logs a warning and shows it in its
  `replication` status section, because `synchronous_standby_names` is empty. It changes nothing else, readiness
  included. Set `cluster.checkSynchronousReplication: false` to turn it off.
- **No extra role for the application.** The library's synchronous-replication check reads only what every
  role may read; the application role needs no `pg_read_all_stats` and should not hold it.
- **A failover is a short pause.** The library detects the promotion within about the renewal interval
  plus its timeout, 6 s with the defaults, then fences and rejoins; the pause lasts until
  it has rejoined.
- **A network split can lose more than a crash.** When the primary's node is cut off from the other nodes but clients
  still reach it, changes confirmed in about the first 10 seconds after the cut may be lost when the standby takes
  over. This holds for asynchronous replication and for `dataDurability: preferred`, because the cut-off primary has
  no healthy standby to wait for.

A read replica for the read context is optional (`ConnectionStrings:ReplicaDatabase`, the `-ro` Service);
see [Database](configuration.md#database).

### MQTT integrations

The chart deploys no MQTT broker. An MQTT integration
connects to the broker named in its plugin instance's settings. Under a network policy of your own, the backend
pods need egress to that broker's port; see [Network policy](#network-policy).

### Argo CD

Argo CD installs the chart straight from the OCI registry. Save the following as an `Application`, replace
the `<...>` placeholders and apply it to the cluster that runs Argo CD:

```yaml
apiVersion: argoproj.io/v1alpha1
kind: Application
metadata:
  name: reeve
  namespace: argocd
  annotations:
    argocd.argoproj.io/compare-options: ServerSideDiff=true
spec:
  project: default
  source:
    repoURL: ghcr.io/reeve-iot/charts
    chart: reeve
    targetRevision: 1.1.0
    helm:
      valuesObject:
        argocd:
          enabled: true
        # Add your database, secrets, ingress and the rest of your values here.
        # Every value is described under "Helm chart values" in the configuration reference.
  destination:
    server: https://kubernetes.default.svc
    namespace: <namespace>
  syncPolicy:
    automated:
      prune: true
      selfHeal: true
    syncOptions:
      - CreateNamespace=true
      - ServerSideApply=true
```

The repository URL has no `oci://` prefix in an Application. If the registry needs credentials, register
`ghcr.io/reeve-iot/charts` in Argo CD as a repository of type Helm with `enableOCI` set; the public images and
chart need none. To keep your values in a Git repository instead of inline, use a multi-source Application:
the chart as one source, your repository as a second source with `ref: values`, and
`valueFiles: [$values/<path>/values.yaml]` on the chart source.

Set `argocd.enabled: true` in the values, as above. The chart then carries sync-wave annotations: the secrets come
first, then the backend and frontend, then the ingress. Without it the order is left to Argo CD's defaults.

Three details matter for a Reeve Application:

- **Server-side apply and diff.** The Application syncs with `ServerSideApply=true` and compares with
  `argocd.argoproj.io/compare-options: ServerSideDiff=true`, so a field the API server fills in or drops is not
  reported as a difference. Argo CD 3.6 and later does this by itself with `ServerSideApply=true`.
- **Replica counts.** Do not ignore differences on `/spec/replicas`: a sync then reverts a replica count
  changed by hand. Pause automated sync while you scale for a [full stop](upgrading.md#the-full-stop).
- **Workload objects.** Every object the workload orchestrator creates carries prune-suppressing metadata, so
  a sync never deletes workload objects it does not know.

To upgrade, change `targetRevision` to the next release and let the sync update the backend; see
[Upgrading](upgrading.md#gitops-argo-cd).

## Passkeys on the Android app

Passkeys in the Android app depend on `https://<your-host>/.well-known/assetlinks.json`, which the frontend
serves. The statement shares the app's sign-in credentials with your host. The published app does not handle
`https` links, so App Links do not apply to it; they matter only for a build that adds its own `https` intent
filter. On Kubernetes the chart builds it from `assetlinks.releaseFingerprint` (always
first) and `assetlinks.extraFingerprints` (appended), validates every fingerprint at render time (the
default included, so a typo fails the render instead of on a phone), mounts it as a single file and rolls
the frontend when it changes. On Compose the frontend binds the repository's copy;
`ASSETLINKS_OVERRIDE_FILE` points it at your own.

The file must be served as `application/json` with status 200 and no redirect. A path swallowed by the
application's HTML fallback returns 200 with `text/html`, which every uptime check reads as healthy while
passkeys fail their origin check with nothing logged. A one-line
monitor check:

```bash
curl -sS -D- -o/dev/null -w '\n--> http_code=%{http_code} content_type=%{content_type}\n' \
  https://<your-host>/.well-known/assetlinks.json
```

A pass is 200, `application/json` and no `Location:` header.

`deploy/scripts/verify-assetlinks.sh https://<your-host> [--apk path/to.apk] [--no-google]` checks the file
the way Android's verifier needs it: no path in the base URL, port 443, https, a TLS chain that validates
without `-k`, 200 fetched without following redirects, the content type, the statement's package, relations
and fingerprint form, cache ages that hide a stale answer, `robots.txt`, and Google's public Digital Asset
Links verifier. That last check is the primary one, because it is the only observer that shares Android's
vantage point; a same-origin request sits on the privileged side of what can block Android (an access
gateway with an operator bypass, a VPN without a public route, split-horizon DNS, bot protection, a stale
edge cache). `--no-google` is for offline runs only. All checks run whatever failed before, and any failure
exits non-zero.

With `--apk` the script also compares the APK's signing certificate with the fingerprints the statement
trusts, and checks the host the APK's manifest declares in an `https` intent filter. That host is fixed at build time:
Android fetches the statement from the host the installed build declares, so a build whose declared hosts
do not cover the host under test is a failure no change to your server can fix, and a build declaring no
`https` intent filter (the published app) is a warning. Fingerprints are 32 uppercase colon-separated hex pairs.
`--selftest` runs offline known-answer tests.

The server's WebAuthn allowed origins carry the Android signing certificate's SHA-256 as unpadded
base64url (43 characters), never as hex. Derive it from the APK with `mobile/tools/apk-key-hash.sh`,
which reads the certificate with `apksigner` and shape-checks each step; the host refuses to start on a
hex value in `AllowedOrigins`. Passkeys survive a move to a new host only when it serves the same
relying-party identifier, the same domain. The settings are in
[Authentication](configuration.md#authentication).

## Workload providers

A workload declared in a plugin's deployment manifest runs under one of three providers. One is active
per installation, overridable per instance, and all three consume the same typed manifest.

| Provider | Scope | Notes | User namespace |
|---|---|---|---|
| `kubernetes` | In-cluster or a remote kubeconfig | The only multi-node provider. Server-side apply, never forced outside evidence-verified adoption | Yes (`hostUsers: false`, Kubernetes 1.33+) |
| `docker` | One local socket, no replicas | Host-local volumes | No |
| `manual` | Reeve renders artifacts, you run them | Needs an externally reachable gateway address, preflighted for a WebSocket upgrade | No |

A manifest feature the provider lacks does not block the workload: it runs with a fallback, the workload's panel lists
what was left out, and the install wizard's Preflight step shows a `feature-degraded:<feature>` note or warning for it.
Each provider's fallbacks are listed in
[three providers, one manifest](../architecture/workloads.md#three-providers-one-manifest). The orchestrator settings
list each provider's feature support. Managed providers pull by immutable digest: a registry mirror that cannot serve the pinned digest fails
the apply, and one that does not keep the previous release's digests makes rollback impossible.

The Docker provider manages the one daemon its backend reaches and has no identity for that daemon, so a
leader that moves to another machine would talk to another daemon and fork the containers and their gateway
sessions: either every backend replica reaches the same Docker socket, or only one replica runs. Docker has no replicas, so a plugin pool on
Docker runs one process. A remote daemon over the network is not supported; Podman works best-effort through its
Docker-compatible socket.

### What the workload controls do

| Control | Effect |
|---|---|
| Observe-only | Reeve stops correcting drift for the instance. The container keeps running. With it off, Reeve also recreates a Kubernetes Deployment or DaemonSet, or a Docker container, deleted outside Reeve on its next pass; with it on, the workload shows Failed and says that Reeve does not recreate it |
| Pause | Scales the workload to zero; the sidecar stops |
| Re-apply | Applies the held specification again without the restart nonce, so an unchanged workload converges in place. On Kubernetes it replaces only an unbound, not adopted claim whose storage class differs |
| Relocate | Kubernetes only (other providers answer 409 `RelocateIsKubernetesOnly`). Plans first, read-only, then executes. Deletes no volume; a node-bound volume the new selector excludes is warned about, and moving its data is yours |
| Resize a volume | Upward only. A shrink, an unparsable value, a milli-quantity or a class that cannot expand is a 400 with a reason; an equal size changes nothing |
| Rotate token | Mints a credential shown exactly once. A manual-provider artifact rendered before still embeds the old token: render and apply it again |
| Render (manual) | Never cached. Revealing the token in it needs `workloads.approve` and issues a new live token on every reveal; the ones issued before stay valid until you rotate the token. A 400 names the reason, usually an unset external gateway URL |
| Device-path discovery (Docker) | Runs a host helper only after you acknowledge the danger disclosure |

A workload only talks to Reeve, so on Docker it stays on the container network.

### Retained data

Critical retained data (Matter and Thread fabric material, Bluetooth bind keys) is never
deleted automatically. Volumes carry a criticality label so a backup selector can pick them up. Adoption,
drift detection and teardown key on the workload-instance label, never on a reconstructed name. An adopted
claim must exist or the operation fails (no path provisions a fresh empty volume in its place), and at most
one instance may adopt a given retained name.

Uninstalling a plugin keeps its retained volumes. For each retained volume:

- **Restore** is offered per volume when the plugin is installed again.
- **Purge** deletes the data. It is destructive and needs `workloads.approve`.
- **Dismiss** leaves the data (the claim stays) but marks the row inactive, which removes it from the
  Restore step of a reinstall. A dismissed volume cannot be picked there afterwards.

An old detached retained volume is flagged for attention (the `workload.volumes_awaiting_decision` alert).

### Orphans and switching providers

Containers that outlived their rows are found by inspecting the Docker daemon, so only the Docker provider
can be asked. The Orphans card is hidden when nothing is stranded but always shows an error, so "could not
look" never reads as "all clear"; the server answers 503, never an empty list, when the runtime cannot be
inspected, and the card does not retry on its own. Removing a group that belongs to another Reeve
installation needs an extra confirmation that shows its installation id, and the server answers 409 until
it is acknowledged: reclaiming your own stranded containers and leaving another installation's alone are
opposite correct actions.

There is no in-place provider migration. With live instances, uninstall with retention, switch the
provider, reinstall and restore. Adoption detects resources across the cluster, not per instance, so it is
a settings-level action, and force-adopt needs `workloads.approve`.

### Network posture for a workload

`network.mode` is `cluster`, `hostNetwork` or `operatorNetwork`, with optional attachments. These are
reserved parameters rather than manifest fields, so any published plugin is attachable without a new
release. Under `operatorNetwork` the attachments are the reserved `network.attachments` list plus the networks
named in the manifest's attachment slots (such as `camerasNetwork` and `lanNetwork`); both appear on the consent
screen. A slot filled under another mode is not applied.

Reeve never creates or deletes a network. Under an attachment the provider's own network stays beside it,
never replaced, because replacing it would cut the workload off from a backend on the same host. Reeve
checks that each named attachment exists and, on Kubernetes, that a workload which runs on every node has
a node-eligibility selector. What the network contains (driver, IPAM, routes, IPv6, isolation) is yours,
and changing it behind the same name parks nothing, refuses nothing and asks for no new consent. Any
existing Docker network can be named, Reeve's own network and the shared workload network included; the
consent dialog shows the names and the choice is yours. Reeve does not check a published host port
against the network, macvlan or ipvlan on a non-Linux Docker host, or IPv6: a setup that cannot work
fails when the container starts, and a connect the Docker daemon refuses fails the apply with the
daemon's reason. Bind health listeners to all interfaces or to the primary interface, never to the
attachment address, which the node cannot reach.

The user-namespace setting is one value per deployment. Host-networked workloads skip it and produce a
`feature-degraded:security.userNamespace` warning on the install wizard's Preflight step; sibling workloads still use
it. Preflight
also warns below Kubernetes 1.33 and names schedulable matching nodes whose runtime reports no support. It
does not check kernel idmap mounts (tmpfs needs Linux 6.3+), volume filesystems or device permissions. A
pod failing with `FailedCreatePodSandBox` may need the switch turned off for that workload.

## The camera media plane

An optional shared media server (MediaMTX with the go2rtc remux) that every camera publishes into and every viewer
reads from, so a browser needs one reachable port instead of a route to each camera's workload. Neither the chart nor
Compose runs it: Reeve deploys it as the `media-plane` application from Integrations, Media Plane, through the
Kubernetes provider or, on Compose, the Docker workloads overlay. Deploying it, publishing port 8189, reaching it from
outside the home and every parameter are in [Media plane](media-plane.md); how it works is in
[the media plane reference](../reference/media-plane.md).

## The Matter bridge

The Matter bridge exposes Reeve's devices to Apple Home, Google Home, Amazon Alexa and Home Assistant.
It is a Reeve application: the operator deploys it from its tab, and it runs as a workload under the consent
recorded for it, on the workload provider the installation uses. Deploying it, its network needs and its settings
are in [Matter bridge](matter-bridge.md); how it works is in
[the Matter bridge reference](../reference/matter-bridge.md).
