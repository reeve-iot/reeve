# Reeve Helm chart

Deploys Reeve to Kubernetes: the backend, the web frontend, a database migration Job and, optionally, a built-in
Redis, the Matter bridge and the camera media plane. The chart runs against a PostgreSQL you provide. Reeve ships no
MQTT broker; MQTT integrations connect to one you run (see [MQTT integrations](../../../docs/operations/helm-values.md#mqtt-integrations)).

The chart is published as an OCI artifact, `oci://ghcr.io/reeve-iot/charts/reeve`. Its version equals the Reeve
version. Every value is listed in [Helm chart values](../../../docs/operations/configuration.md#helm-chart-values);
this page covers installation and the settings that need explaining.

## Prerequisites

- Kubernetes 1.30 or newer (the chart's `kubeVersion`) and Helm 3.8 or newer. The backend pod uses the native
  `preStop` sleep action, which needs 1.30, and runs the default pool as a native sidecar container, which is enabled by
  default since 1.29.
- A PostgreSQL 18 database with the TimescaleDB extension (the Community edition, not `-oss`). The chart deploys no
  database. By default it connects to a CloudNativePG cluster named `reeve-db` in the release namespace: the
  read-write Service `reeve-db-rw` and the application Secret `reeve-db-app`, from which it reads host, port, database
  name, user and password. Until the database answers, the backend pods and the migration Job wait in
  `wait-for-postgres`.
- An ingress controller, if you want to reach Reeve from outside the cluster. The chart's ingress annotations and
  network policy defaults assume ingress-nginx.

## Installation

### 1. Create the database

With the [CloudNativePG](https://cloudnative-pg.io) operator installed, create the cluster the chart's defaults point
at. The example uses Timescale's `timescale/timescaledb-ha` image (PostgreSQL 18 with TimescaleDB); any
CloudNativePG-compatible PostgreSQL 18 image that ships TimescaleDB works. Three details follow from that image:

- Use an `ImageCatalog`, not `imageName`. CloudNativePG reads the PostgreSQL major version from the image tag and
  rejects `pg18.7-ts2.32.1` in `imageName` with `invalid version tag`; a catalog entry states the major itself.
- Set `postgresUID` and `postgresGID` to 1000. The image runs PostgreSQL as UID 1000, where CloudNativePG assumes 26.
  An existing cluster cannot switch to an image with another user in place, because its data directory stays owned
  by the old one. Move the data into a new cluster instead.
- Pin a precise tag. `pg18.7-ts2.32.1` names both the PostgreSQL minor and the TimescaleDB version, while `pg18` and
  `pg18-ts2.32` move. Do not use an `-oss` tag: Reeve's database uses continuous aggregates and retention policies,
  which the Apache-only build lacks. After moving to a newer TimescaleDB, run `ALTER EXTENSION timescaledb UPDATE`;
  see [Upgrading](../../../docs/operations/upgrading.md).

The extension is created once as the superuser, because the application role cannot create it:

```yaml
apiVersion: postgresql.cnpg.io/v1
kind: ImageCatalog
metadata:
  name: timescaledb
  namespace: reeve
spec:
  images:
    - major: 18
      image: docker.io/timescale/timescaledb-ha:pg18.7-ts2.32.1
---
apiVersion: postgresql.cnpg.io/v1
kind: Cluster
metadata:
  name: reeve-db
  namespace: reeve
spec:
  instances: 1
  imageCatalogRef:
    apiGroup: postgresql.cnpg.io
    kind: ImageCatalog
    name: timescaledb
    major: 18
  postgresUID: 1000
  postgresGID: 1000
  postgresql:
    shared_preload_libraries:
      - timescaledb
  bootstrap:
    initdb:
      database: reeve
      owner: reeve
      postInitApplicationSQL:
        - CREATE EXTENSION IF NOT EXISTS timescaledb
  storage:
    size: 20Gi
```

```bash
kubectl create namespace reeve
kubectl apply -f reeve-db.yaml
```

CloudNativePG then creates `reeve-db-app`. For a standby, see
[PostgreSQL with a standby](../../../docs/operations/deployment.md#postgresql-with-a-standby-cloudnativepg). To use a
PostgreSQL you already run, see [Using another PostgreSQL](../../../docs/operations/helm-values.md#using-another-postgresql).

### 2. Create the application secrets

The chart refuses empty and placeholder secrets. Generate them into a Secret of your own:

```bash
kubectl -n reeve create secret generic reeve-app-secrets \
  --from-literal=jwt-signing-key="$(openssl rand -base64 64)" \
  --from-literal=oidc-state-signing-key="$(openssl rand -base64 64)" \
  --from-literal=bootstrap-admin-password="$(openssl rand -base64 18)"
```

### 3. Create a values file

```yaml
redis:
  builtin:
    enabled: true

secrets:
  jwtSigningKey:
    existingSecret: { name: reeve-app-secrets, key: jwt-signing-key }
  oidcStateSigningKey:
    existingSecret: { name: reeve-app-secrets, key: oidc-state-signing-key }
  bootstrapAdminPassword:
    existingSecret: { name: reeve-app-secrets, key: bootstrap-admin-password }

bootstrapAdmin:
  username: admin
  displayName: Administrator
  email: admin@example.com

ingress:
  enabled: true
  className: nginx
  hosts:
    - host: reeve.example.com
      paths:
        - path: /
          pathType: Prefix
        - path: /api
          pathType: Prefix
        - path: /hubs
          pathType: Prefix
        - path: /ws/workloads
          pathType: Prefix
        - path: /ws/pools
          pathType: Prefix
  tls:
    - secretName: reeve-tls
      hosts:
        - reeve.example.com
```

`/hubs` carries the real-time connections, `/ws/workloads` the plugin workloads' gateway and `/ws/pools` the gateway of
the extra plugin pools. The chart sends all three to the backend through a second Ingress with one-hour timeouts.
Without `/hubs`, the real-time connections go through the frontend and are cut at the ordinary 120-second Ingress
timeout. Without `/ws/pools`, a pool's connection reaches the backend through the frontend's nginx, which proxies it
with the long timeouts, one hop more. The frontend does not proxy `/ws/workloads`, so without that path workloads
cannot connect. If your values keep their own `hosts[].paths`, add `/ws/pools` yourself so that the Ingress sends it
straight to the backend.
`values.example.yaml` next to the chart is a larger starting point.

The values file sets no image tags. The chart runs the images of its own `appVersion`, so installing a newer chart
version upgrades the images with it (see [Images](../../../docs/operations/helm-values.md#images)).

### 4. Install the chart

```bash
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve \
  --version 1.1.0 \
  --namespace reeve \
  -f values.yaml
```

Render the chart with your real values (`helm template`) before every install and upgrade. The chart fails the render
when a required secret is missing or holds a placeholder, which makes the render a good first check.

### 5. Verify

```bash
kubectl get pods -n reeve
kubectl logs -n reeve -l app.kubernetes.io/component=backend --tail=100
```

Sign in as `admin` with the password stored under `bootstrap-admin-password` in `reeve-app-secrets`. Reeve asks you to
change it at the first sign-in.

## Configuration

The chart's settings are explained in [Helm chart settings](../../../docs/operations/helm-values.md), and every value with
its default is in the [Helm chart values](../../../docs/operations/configuration.md#helm-chart-values) reference. The
values most installs set:

| Value | Meaning |
|---|---|
| `ingress.hosts`, `ingress.tls` | The public host name and its certificate |
| `postgresql.external.*` | A PostgreSQL other than the default CloudNativePG cluster |
| `redis.builtin.enabled`, `redis.external.*` | The built-in Redis or your own |
| `secrets.*`, `database.password.*` | Where the signing keys and the passwords come from |
| `replicaCount`, `coordination.clustered` | More than one backend replica |
| `persistence.plugins.mode` | Where installed plugins are stored |
| `networkPolicy.*` | Network policy and the address ranges it opens |
| `defaultPool.*` | Where the default pool runs (a sidecar of the backend pod or a child of the backend), its token, environment and resources |
| `pools`, `backend.poolEgressProxy.port` | Extra plugin pools the chart runs, and the port of the proxy the pools that connect use |

## The default pool

The default pool, where every plugin type runs unless it is assigned elsewhere, runs as a container of its own in the
backend pod: a native sidecar that connects to the backend as every pool that connects, so the plugins no longer share
the backend container, its files, its processes or its ServiceAccount token. The pod sets
`automountServiceAccountToken: false` and only the backend container mounts the token, the CA bundle and the namespace
at `/var/run/secrets/kubernetes.io/serviceaccount`. The sidecar's container runs a loop that starts the pool program
again when it ends (the pool program ends with every session it has), and mounts a token Secret, an `emptyDir` for the
plugin files and one for `/tmp`, and nothing of the backend's.

`defaultPool.mode` is empty by default, which means `sidecar`, or `child` for a clustered backend (`replicaCount` above 1
or `coordination.clustered`), where the backend launches its own pool on every replica. `child` leaves the
pool to the backend, which launches it as a process of its own container; `sidecar` with a clustered backend is refused. `defaultPool.tokenSource`
holds the token the backend and the sidecar share (`value`, `existingSecret` or `externalSecret`; with none the chart
generates one and keeps it in `<fullname>-default-pool-token`, which `argocd.enabled` refuses, so set a source or
`child`). `defaultPool.extraEnv` is the sidecar's environment, where `DOTNET_*` settings go, and `defaultPool.resources`
its resources. The chart refuses a `Plugins__Pools__Default__*` or `Plugins__Pools__EgressProxy__*` entry in
`backend.extraEnv` while the default pool is a sidecar. The details are in
[Helm chart settings](../../../docs/operations/helm-values.md#the-default-pool).

## Extra plugin pools

An extra plugin pool runs plugins in a process of its own. Create the pool in the panel (the Pools tab), which shows its
token and a Helm snippet, and list it in `pools`:

```yaml
pools:
  - id: edge
    token: rpt_<the token the panel showed>
  - id: lab
    existingSecret:
      name: reeve-pool-lab
      key: token
```

An entry is the pool's `id` and exactly one of `token` (the chart keeps it in the Secret `<fullname>-pool-<id>-token`; a
new value restarts the pool's pod) and `existingSecret` (the name and the key of a Secret you made; after a rotation
update it and run `kubectl rollout restart deployment/<fullname>-pool-<id>`). The chart renders one Deployment per entry
that runs the backend's own image and tag, and does not declare the pool to the backend. It refuses to render an id that
is not a pool id (1 to 63 lowercase letters, digits and hyphens, beginning and ending with a letter or digit), makes a
name of more than 63 characters with the release's name, or is `default` (the default pool is run by `defaultPool`), a duplicate id, both or neither of `token` and
`existingSecret`, a clustered backend, and a `backend.poolEgressProxy.port` (default 1080) that equals 8080 or
`service.backend.port`. With `pools` set the backend offers that port as the proxy the pools reach the network through,
and the backend Service carries it. With `networkPolicy.enabled` the pool pods may reach only the backend and DNS. A
pool pod is ready while the backend has accepted its handshake
([`REEVE_POOL_READY_FILE`](../../../docs/operations/plugin-pools.md#settings-of-the-pool)), so the pod of a pool the
backend does not know is never ready and `helm install --wait` with such an entry does not finish: create the pool
first. The details are in [Helm chart settings](../../../docs/operations/helm-values.md#extra-plugin-pools).

## Updating

```bash
helm upgrade reeve oci://ghcr.io/reeve-iot/charts/reeve \
  --version <new version> \
  --namespace reeve \
  -f values.yaml
```

Changing a ConfigMap-backed setting (`managed.existingConfigMap`, `tls.trustedCaCertificatesFrom`) does not roll the
pods. Restart the backend workload yourself.

## Uninstalling

```bash
helm uninstall reeve --namespace reeve
```

The database and the persistent volume claims of the built-in Redis, the plugin volumes and the Matter bridge are not
removed with the release.

## Troubleshooting

```bash
kubectl describe pod -n reeve <pod-name>
kubectl logs -n reeve <pod-name>

# migration Job
kubectl get jobs -n reeve
kubectl logs -n reeve -l app.kubernetes.io/component=db-migration

# reach the backend from your machine
kubectl port-forward -n reeve svc/reeve-backend 8080:80
```

More in [Troubleshooting](../../../docs/operations/troubleshooting.md).

## More examples

High availability, three replicas and a disruption budget:

```bash
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve --version 1.1.0 \
  --namespace reeve \
  -f values.yaml \
  --set replicaCount=3 \
  --set podDisruptionBudget.enabled=true
```

An external PostgreSQL and Redis:

```bash
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve --version 1.1.0 \
  --namespace reeve \
  -f values.yaml \
  --set postgresql.external.useCnpgSecret=false \
  --set postgresql.external.host=postgres.example.com \
  --set postgresql.external.existingSecret= \
  --set database.password.existingSecret.name=reeve-db-password \
  --set database.password.existingSecret.key=password \
  --set redis.builtin.enabled=false \
  --set redis.external.enabled=true \
  --set redis.external.host=redis.example.com
```
