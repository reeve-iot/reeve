# Reeve Helm chart

Deploys Reeve to Kubernetes: the backend and the web frontend. The chart runs against a PostgreSQL you provide. The Matter bridge and the camera media plane are not part of
the chart: Reeve deploys each as an application, the bridge as described in
[the Matter bridge guide](../../../docs/operations/matter-bridge.md#deploying-it) and the media plane from
Integrations > Media Plane. Reeve ships no MQTT broker; MQTT integrations connect to one you run (see
[MQTT integrations](../../../docs/operations/helm-values.md#mqtt-integrations)).

The chart is published as an OCI artifact, `oci://ghcr.io/reeve-iot/charts/reeve`. Its version equals the Reeve
version. Every value is listed in [Helm chart values](../../../docs/operations/configuration.md#helm-chart-values);
this page covers installation and the settings that need explaining.

## Prerequisites

- Kubernetes 1.30 or newer (the chart's `kubeVersion`) and Helm 3.8 or newer. The backend pod uses the native
  `preStop` sleep action, which needs 1.30.
- A PostgreSQL 18 database with the TimescaleDB extension (the Community edition, not `-oss`). The chart deploys no
  database. By default it connects to a CloudNativePG cluster named `reeve-db` in the release namespace: the
  read-write Service `reeve-db-rw` and the application Secret `reeve-db-app`, from which it reads host, port, database
  name, user and password. Until the database answers, the backend pods wait in
  `wait-for-postgres`.
- An ingress controller, if you want to reach Reeve from outside the cluster. The chart's ingress annotations assume
  ingress-nginx.

## Quick start

The shortest way to a working Reeve, with a single-instance database and no Ingress, is the [quick start on
Kubernetes](../../../docs/operations/deployment.md#quick-start-on-kubernetes). It uses the files in
[deploy/helm/quickstart](../quickstart). The steps below build a production install.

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

The cluster store (the plugin pools' clusters, and the membership and reminders of the backend cluster) needs nothing more here: the backend creates the schema `cluster` in the `reeve`
database with the application role, which owns it. To keep the store in a database of its own instead, see
[the cluster store](../../../docs/operations/helm-values.md#the-cluster-store).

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
workloads:
  kubernetes:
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
  tls:
    - secretName: reeve-tls
      hosts:
        - reeve.example.com
```

`/hubs` carries the real-time connections and `/ws/workloads` the plugin workloads' gateway. The chart sends both to the backend through a second Ingress with one-hour timeouts.
Without `/hubs`, the real-time connections go through the frontend and are cut at the ordinary 120-second Ingress
timeout. The frontend does not proxy `/ws/workloads`, so without that path workloads
cannot connect.
`workloads.kubernetes.enabled` lets Reeve run the plugin pools and the containers of plugins; without it no plugin can be
installed. `values.example.yaml` next to the chart is a larger starting point.

The values file sets no image tags. The chart runs the images of its own `appVersion`, so installing a newer chart
version upgrades the images with it (see [Images](../../../docs/operations/helm-values.md#images)).

### 4. Install the chart

```bash
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve \
  --version 1.7.1 \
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
change it at the first sign-in. Then switch the menu to **Advanced**, open **Extensions > Plugins > Pools**, deploy a pool
and make it the default; plugins are installed from the **Marketplace** tab.

## Configuration

The chart's settings are explained in [Helm chart settings](../../../docs/operations/helm-values.md), and every value with
its default is in the [Helm chart values](../../../docs/operations/configuration.md#helm-chart-values) reference. The
values most installs set:

| Value | Meaning |
|---|---|
| `ingress.hosts`, `ingress.tls` | The public host name and its certificate |
| `postgresql.external.*` | A PostgreSQL other than the default CloudNativePG cluster |
| `secrets.*`, `database.password.*` | Where the signing keys and the passwords come from |
| `replicaCount` | More than one backend replica |
| `backend.strategy` | How an update replaces the backend pods: `Recreate` (default) or `RollingUpdate` |
| `backend.silo.port` | The port of the backend cluster's silo, which the replicas reach on each other (default 11111) |
| `backend.poolEgressProxy.port` | The port of the proxy the plugin pools reach the network through |
| `backend.environment` | The ASP.NET Core environment of the backend pods, `Production` by default |

## Plugin pools

The chart runs no plugin pool. Reeve deploys each pool from Extensions > Plugins > Pools as an application, through the
Kubernetes workload provider (`workloads.kubernetes.enabled`), and gives it its token. The chart refuses `pools` and
`defaultPool`, and a `Plugins__Pools__Default__*` or `Plugins__Pools__EgressProxy__*` entry in `backend.extraEnv`. Every
backend pod offers `backend.poolEgressProxy.port` (default 1080, never 8080) on every address as the proxy the pools
reach the network through, advertised as its own pod address; the backend Service does not carry it. The chart creates
no network policy; the hops one of yours has to keep are in
[Network policy](../../../docs/operations/deployment.md#network-policy). The details are in
[Helm chart settings](../../../docs/operations/helm-values.md#plugin-pools).

## Updating

```bash
helm upgrade reeve oci://ghcr.io/reeve-iot/charts/reeve \
  --version <new version> \
  --namespace reeve \
  -f values.yaml
```

An update stops every backend pod before the new ones start, and the first new pod migrates the database. Reeve is away
for that time. For a release without a migration, `backend.strategy: RollingUpdate` replaces the pods one by one
([updates of the backend](../../../docs/operations/helm-values.md#updates-of-the-backend)).

The chart refuses a value that it no longer has, with a message that names the value and what to do instead.

Changing a ConfigMap-backed setting (`managed.existingConfigMap`, `tls.trustedCaCertificatesFrom`) does not roll the
pods. Restart the backend yourself: `kubectl rollout restart deployment/reeve-backend`.

## Uninstalling

```bash
helm uninstall reeve --namespace reeve
```

The database is not part of the release and stays.

## Troubleshooting

```bash
kubectl describe pod -n reeve <pod-name>
kubectl logs -n reeve <pod-name>

# the backend pods, one of which migrates the database at its start
kubectl logs -n reeve -l app.kubernetes.io/component=backend --prefix --tail=200

# reach the backend from your machine
kubectl port-forward -n reeve svc/reeve-backend 8080:80
```

More in [Troubleshooting](../../../docs/operations/troubleshooting.md).

## More examples

High availability, three replicas (each on its own node where possible, with a disruption budget):

```bash
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve --version 1.7.1 \
  --namespace reeve \
  -f values.yaml \
  --set replicaCount=3
```

An external PostgreSQL:

```bash
helm install reeve oci://ghcr.io/reeve-iot/charts/reeve --version 1.7.1 \
  --namespace reeve \
  -f values.yaml \
  --set postgresql.external.useCnpgSecret=false \
  --set postgresql.external.host=postgres.example.com \
  --set postgresql.external.existingSecret= \
  --set database.password.existingSecret.name=reeve-db-password \
  --set database.password.existingSecret.key=password
```

The cluster store lives in the schema `cluster` of the application database unless `postgresql.clusterStore.database` names
another one ([the cluster store](../../../docs/operations/helm-values.md#the-cluster-store)).
