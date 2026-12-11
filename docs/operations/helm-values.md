# Helm chart settings

The settings of the Reeve Helm chart that need an explanation beyond the value's name. The install steps are in the
[chart README](../../deploy/helm/reeve/README.md), and every value with its default is in the
[Helm chart values](configuration.md#helm-chart-values) reference.

The chart sets `REPLICA_ID` from each pod name at every replica count, and the migration Job uses `reeve-migrate`. The
backend refuses to start without one. Entries you add under `backend.extraEnv` must not assign duplicate ids, because
membership records and exclusive ownership use the id of each live replica.

## Resource names

Object names in this page use `<fullname>`: the release name, or `<release>-reeve` when the release name does not
contain `reeve`. `fullnameOverride` replaces it. The backend Service of a release called `home` is
`home-reeve-backend`.

## Images

```yaml
image:
  backend:
    repository: ghcr.io/reeve-iot/reeve-backend
    tag: ""
    pullPolicy: IfNotPresent
  frontend:
    repository: ghcr.io/reeve-iot/reeve-frontend
    tag: ""
    pullPolicy: IfNotPresent
adapters:
  matterBridge:
    image:
      repository: ghcr.io/reeve-iot/reeve-matter-bridge
```

An empty tag runs the release the chart belongs to (the chart's `appVersion`). Do not run `latest`: it is the newest
release, which can move past the chart. `image.backend.digest`, `image.frontend.digest` and
`adapters.matterBridge.image.digest` (`sha256:<64 hex>`) name an image by digest instead of by tag. The pod image, and
the migration Job's, is then `repository@digest`, and a digest wins over a tag that is also set. A malformed digest
fails the render.

Installing or upgrading the chart does not roll anything you did not ask for. You move to a release by moving your
pin to its chart version (`helm upgrade --version`, or the chart version in your GitOps application). With
`cluster.fullStopUpgrade` off, the new release then rolls replica by replica.

## Database

### The CloudNativePG cluster (default)

The defaults read everything from the CloudNativePG application Secret, so nothing needs setting when the cluster is
named `reeve-db` in the release namespace. For another cluster name:

```yaml
postgresql:
  external:
    host: "my-db-rw"
    existingSecret: "my-db-app"
    useCnpgSecret: true
```

`postgresql.external.port` must equal the port in that Secret, because the NetworkPolicy egress rule opens it.

### Using another PostgreSQL

Turn `useCnpgSecret` off and name the server. The password comes from a Secret of your own:

```yaml
postgresql:
  external:
    useCnpgSecret: false
    host: postgres.example.com
    port: 5432
    username: reeve
    database: reeve
    existingSecret: ""
database:
  password:
    existingSecret: { name: reeve-db-password, key: password }
```

A superuser must create the TimescaleDB extension before the first start.

### Read-replica routing

Off by default. With `postgresql.external.readReplica.enabled`, the backend also receives a
`ConnectionStrings__ReplicaDatabase` variable. Services that tolerate replica lag (analytics, history, listings) read
from the CloudNativePG `-ro` Service, while all writes and reads that need the latest state (authentication, tokens,
second factors, permissions) stay on the primary. The replica differs from the primary by host only: port, database,
user and password are reused.

```yaml
postgresql:
  external:
    existingSecret: "reeve-db-app"
    useCnpgSecret: true
    readReplica:
      enabled: true
      host: "reeve-db-ro"
```

The CloudNativePG `Cluster` needs `spec.instances` of 2 or more. Otherwise the `-ro` Service has no standby and falls
back to the primary. The `postgresql-replica` health check, tagged `degraded`, confirms with `pg_is_in_recovery()`
that the endpoint is a standby and never fails the pod. See [Data and persistence](../architecture/data.md)
for which reads may use the standby.

## Redis

Configure exactly one Redis mode. The render fails if neither `redis.builtin.enabled` nor `redis.external.enabled` is
true, and if both are.

### Built-in Redis

```yaml
redis:
  builtin:
    enabled: true
    persistence:
      size: 2Gi
```

The built-in Redis accepts unauthenticated connections unless you give it a password. It holds the session store, and
plugin workloads run in the release namespace by default, so set a password together with `networkPolicy.enabled`:

```yaml
redis:
  builtin:
    enabled: true
    passwordSource:
      existingSecret:
        name: redis-credentials
        key: password
```

`passwordSource` also takes `value` or `externalSecret`. `file` and `ref` are refused, because the Redis pod mounts
the same Secret. The server reads the password as `requirepass` once at start and its probes use that copy. The
backend's `wait-for-redis` authenticates with it, and the backend reads it as `Redis__Password_FILE`. An empty value
stops Redis from starting.

Turning the password on or off over a running release causes a short Redis outage until the backend has rolled. A
changed `value` rolls Redis and the backend together. Rotating an `existingSecret` or `externalSecret` needs a restart
of Redis and then of the backend, as [Configuration](configuration.md#redis-redis) describes.

### External Redis

An external Redis must be 8.4 or newer. The backend refuses to start against an older server.

```yaml
redis:
  external:
    enabled: true
    host: redis.example.com
    port: 6379
    password: "your-password"
```

To read the password from a Kubernetes Secret, leave `password` empty and name the Secret:

```yaml
redis:
  external:
    enabled: true
    host: redis.example.com
    port: 6379
    existingSecret: redis-credentials
    existingSecretPasswordKey: auth-token   # defaults to "password"
```

The Secret must exist in the release namespace and contain the key. Set either `existingSecret` or the inline
`password`, not both.

### Start-up ordering

The backend pod starts only once Redis answers. A `wait-for-redis` init container, beside `wait-for-postgres`, repeats
`PING` against the configured Redis until it gets `PONG` and logs each failed reply. With a password it authenticates
from the same Secret or file as the backend (a `file` source reaches it through `backend.extraVolumeMounts`). A wrong
password keeps the pod in its init phase with `WRONGPASS` in that container's log. The init container uses
`redis.waitImage` (it needs `redis-cli`). The chart has no Redis TLS setting, so the `PING` is plain TCP like the
backend's connection.

The init container runs only when the pod is created, not when the backend container restarts inside it. For those
restarts, and for a Redis that restarts during an upgrade, the backend retries the `PING` itself for
`Redis:StartupWaitSeconds` (90 s by default) before it fails the boot, waiting 2 s after each failed `PING`, which
takes up to its 5 s timeout. The start-up watchdog (`Bootstrap__MaxStartupSeconds`) does not count that wait. This
relies on the `abortConnect=false` that the chart adds to the connection string.

PostgreSQL is waited for in the same way: by `wait-for-postgres` when the pod is created, and by the backend on every
start before anything else touches the database. The wait is `backend.postgresStartupWaitSeconds` (90 s by default,
0 to 600), rendered as `Database__StartupWaitSeconds` on the backend and the migration Job. `backend.extraEnv` cannot
override it. A start that runs out of the wait exits with code 75 and does not count toward safe mode.

## Starting and stopping the backend

The backend bounds its own start with `Hosting__StartupTimeoutSeconds` (300; it accepts 30 to 3600). Past it the
process exits with code 75. The Redis wait and the cluster join both run inside that bound. The Kubernetes probe counts
from the container's start and the timeout from the host's, so the probe must also cover what runs before the host
starts: the PostgreSQL wait (up to `backend.postgresStartupWaitSeconds` plus one connect timeout, about 107 s by
default), and with the migration Job a few seconds more. The enabled `startupProbe` (10 s plus 41 x 10 s, about 420 s)
covers that and the 300 s together, so the kubelet and the process agree on when a start has failed. A backend that
migrates on start can wait up to 2 minutes for the migration lock as well, so raise the probe for it. Raising only one
of the two leaves the lower in force. Set the timeout with `backend.extraEnv`.

`backend.shutdown` holds the two deadlines that bound a stopping replica:

| Value | Default | Meaning |
|---|---|---|
| `timeoutSeconds` | `199` | Reaches the backend as `Hosting__ShutdownTimeoutSeconds` (it accepts 5 to 600). One budget for the whole stop |
| `gracePeriodSeconds` | `214` | The pod's `terminationGracePeriodSeconds` (15 to 3600). The kubelet kills what is left when it runs out |
| `preStopSleepSeconds` | `5` | A native `preStop` sleep before anything else (0 to 60; 0 renders no `preStop`) |

The timeout is one budget, not one per service. The host stops its hosted services one after another under it, so what
the earlier ones spend is gone. The services that spend it include the trigger-run dispatcher draining its workers,
plugin shutdown stopping every running instance in turn, the blocked-egress writer draining its buffer, and the
workflow library's durable-sleep waker saving the runs it resumed. Several reach third-party code, so size the window
against the plugins and triggers you actually run.

A service that honours the shutdown token is cut off when the budget runs out, but stopping and disposing a trigger
plugin does not, and a unit stop can run past its own budget. The stop can therefore outlast `timeoutSeconds`, and the
grace period is what bounds it. A save that begins at the host's deadline would otherwise land on the kill.

The `preStop` sleep gives the gateway time to learn that the endpoint was removed. Endpoint removal and `SIGTERM`
start together, so without the sleep new requests can reach a pod that has already stopped accepting. The kubelet
counts the sleep inside the grace period.

The render fails unless:

- The three values are whole numbers inside their ranges.
- The grace period less the `preStop` sleep exceeds the timeout by at least 10 s.
- The grace period exceeds, and the timeout reaches, the cluster library's drain. That drain starts after the
  member-request drain (5/16 of `timeoutSeconds`, rounded up) and takes `cluster.stopBudgetSeconds` +
  `cluster.proxyReadTimeoutSeconds` + 2 x `cluster.renewTimeoutSeconds`. With the defaults that is 63 s + 131 s, 194 s
  in all.

A pod that finishes stopping exits at once, so a longer grace period costs a rollout nothing. `backend.extraEnv`
renders after these values and wins: a `Hosting__ShutdownTimeoutSeconds` set there is not checked against the grace
period.

`automations.durableSleep.parkWhenAtLeastSeconds` (1 to 86400, default 30) makes a wait at least that long park its run
as a database row instead of holding it in memory. Set it on every replica in one rollout, because a replica without
parking support admits fires blind to parked runs. To turn parking off, set the value to `null` or `""` (the chart then
sends an empty value). To do that safely, first set `86400`, wait until no parked sleep is left, then set `null`; see
[automation and workflows](../reference/automation-and-workflows.md).

## Cluster timings and upgrades

The `cluster` block carries the cluster library's timings as `Cluster__*` variables on every replica (seconds in the
values, `hh:mm:ss` on the wire). The defaults are sized for a Raspberry Pi 4 and work unchanged on faster nodes.

`cluster.checkSynchronousReplication` (default `true`) warns in the log and in the `replication` status section when a
standby's settings do not make a commit wait for it, because an acknowledged write could then be lost on a failover.
The check never changes readiness and needs no extra database role.

`cluster.proxyReadTimeoutSeconds` (default 120) is the single source of the read timeout. It is sent to the cluster
library and rendered as the `/api` Ingress `proxy-read-timeout`. The render fails above 120, the fixed read timeout of
the frontend nginx and the Compose balancer, and when `ingress.annotations` sets a `proxy-read-timeout` below it.

`cluster.fullStopUpgrade` (default `false`) controls how a release rolls. Off, the backend Deployment uses `strategy:
RollingUpdate` with `maxSurge: 0` and `maxUnavailable: 1` (a clustered backend only, a single replica always renders
`Recreate`), and the backend StatefulSet (`persistence.plugins.mode: perReplica`) uses `updateStrategy: RollingUpdate`.
A release inside the running build's window then rolls replica by replica with no full stop, see
[Upgrading](upgrading.md#upgrading-a-release-rolls-replica-by-replica). The controller replaces the next StatefulSet pod
only after the new one is ready, and readiness is the cluster library's serving state; the default pool's sidecar has no
probe, so a pool that is away does not hold the roll. `cluster.rollingUpdate.partition` (default `0`) becomes the
StatefulSet's `rollingUpdate.partition`, so only pods with an ordinal at or above it take the new template. It is
ignored under the full stop. `podDisruptionBudget` renders by default above one replica.

Set `cluster.fullStopUpgrade: true` for a release that needs the full stop, or a jump from a build below the new
build's window. The Deployment then renders `Recreate` and the StatefulSet `OnDelete`. Under `OnDelete`, a new chart or
image changes no pod, and neither does `kubectl rollout restart`: a pod takes the new template whenever it is
re-created. The full stop scales the StatefulSet to 0, waits until every backend pod has terminated, applies the chart,
then scales back ([Upgrading](upgrading.md#the-full-stop)):

```bash
kubectl scale statefulset/<fullname>-backend --replicas=0
kubectl wait --for=delete pod -l app.kubernetes.io/instance=<release>,app.kubernetes.io/component=backend --timeout=240s
# upgrade the chart or sync, then restore the replica count
kubectl scale statefulset/<fullname>-backend --replicas=<replicaCount>
```

With the migration Job on (`databaseMigration.enabled`, the default), the Job is a hook that runs before any pod is
replaced. It meets the old pods and is refused (exit 76) unless they are already gone or inside its window. Wait
`LeaseTtl` (30 s) after they are gone, and repeat the upgrade if a lease still refused the Job. With the Job off
(`databaseMigration.enabled: false`, `databaseMigration.runMigrationsOnStartup: true`), apply the chart first and then
delete every backend pod at once: a new pod refuses to start while an old one still drains, and is restarted until it
has gone.

Flipping `cluster.fullStopUpgrade` needs no manual patch, under a client-side apply (Helm 3) or a server-side apply
(Argo CD with `ServerSideApply=true`, Helm 4). A GitOps controller has to compare the chart with the live StatefulSet
on the API server, because the API server may drop a field the chart renders. In Argo CD that is server-side diff: the
annotation `argocd.argoproj.io/compare-options: ServerSideDiff=true` on the Application (Argo CD 2.10 and later), or
`ServerSideApply=true` on Argo CD 3.6 and later. Below 3.6, `ServerSideApply=true` alone compares locally, and the
StatefulSet stays OutOfSync on an API server that drops `maxUnavailable`.

One server-side apply is refused with `only allowed for updateStrategy 'RollingUpdate'`: the first one that turns the
full stop on over a StatefulSet whose `rollingUpdate` fields no server-side apply of this chart owns yet. Sync once
server-side with the full stop off, then turn it on in a later sync. Where the release itself needs the full stop,
pause automated sync first, as
[Upgrading](upgrading.md#full-stop-per-deployment) shows for an Application and an
ApplicationSet, and run once before the sync:

```bash
kubectl patch statefulset/<fullname>-backend --type=json \
  -p '[{"op":"remove","path":"/spec/updateStrategy/rollingUpdate"}]'
```

A deployment whose values set `cluster.fullStopUpgrade: true` keeps the full stop until it sets `false`.

## Workload gateway address

Adapter pods the Kubernetes provider deploys connect back to the backend at
`ws://<backend Service>.<namespace>.svc.cluster.local`, unless the Gateway URL under Integrations, Workloads says
otherwise. The chart passes its own backend Service name (`<fullname>-backend`, so `custom-backend` under
`fullnameOverride: custom`) as `Workloads__GatewayEndpoint__BackendServiceName`. The namespace is the backend pod's
own. Any release name works without setting the Gateway URL by hand.

The derived URL carries no port. If you change `service.backend.port` from 80, set the Gateway URL by hand, with the
port in it. `backend.extraEnv` renders after the chart's value and can override the Service name.

## Default StorageClass for workloads

On a cluster with no default StorageClass, a workload volume (the demo simulator's included) stays `Pending` unless
the workload settings name a class. `workloads.defaultStorageClassName` seeds that setting (Integrations, Workloads,
default StorageClass) on a fresh install: the backend writes it once, and only while the workload settings have never
been saved. From the first save on, the UI is the source of truth, and a later change to this value has no effect.
While `Managed:WorkloadProviders` is declared the value is ignored and reported as `configuration.invalid`; set
`DefaultStorageClassName` in the `Kubernetes` entry instead (see [Workload settings](#workload-settings)).

The chart's default namespaced Role cannot read StorageClasses. Demo content therefore needs a class named here or in
the UI, or `workloads.kubernetes.clusterRole.enabled: true` so Reeve can check that the cluster has a default class.

```yaml
workloads:
  defaultStorageClassName: longhorn
```

## Observation replication

`workloads.observationReplication` configures the budgets and reader timing of the observation streams. The chart
renders each knob as `Workloads__ObservationReplication__<Key>` on the backend, and a knob set to `null` is not
rendered. Every number is a default you may override, not a fixed limit. The defaults match the backend's.

| Value | Default | Meaning |
|---|---|---|
| `enabled` | `null` | Follows `Coordination__Clustered`. Set `true` or `false` to override, including on one replica |
| `perStreamBudgetBytes` | `8388608` (8 MiB) | Most history one adapter stream keeps |
| `totalBudgetBytes` | `null` | All streams together. `null` derives it from Redis maxmemory (capped at 64 MiB) |
| `totalBudgetPercentOfMaxmemory` | `20` | Share of Redis maxmemory the derived total may use |
| `handoverGraceMilliseconds` | `5000` | How long a new owner waits for the previous session to close |
| `pollIntervalMilliseconds` | `250` | How often a non-owning replica polls Redis (50 to 10000) |
| `readerMode` | `null` (Adaptive) | `Polling`, `Interrupt` or `Adaptive`, spelled exactly like that. How a non-owning replica decides when to read |
| `idlePollIntervalMilliseconds` | `5000` | Full-round interval of `Interrupt`, and of `Adaptive` while quiet (250 to 30000) |
| `checkpointIntervalSeconds` | `60` | How often the owner writes a checkpoint |
| `dormantAfterHours` | `24` | How long a closed stream is kept before the sweep removes it |
| `redisMaxmemoryBytes` | `null` | Redis maxmemory in bytes, from which the derived total is computed |

With `redis.builtin.enabled`, the chart passes `redis.builtin.maxmemory` through as `RedisMaxmemoryBytes`, converted
to bytes the way Redis reads it (`k`, `m` and `g` are powers of 1000, `kb`, `mb` and `gb` powers of 1024, so the
default `256mb` is `268435456`). A value Redis would reject fails the render. A size string reaches `redis.conf` as
written, and a bare number reaches it as a whole number of bytes, so Redis and the backend always get the same size.

The render also refuses a knob outside the range the backend accepts at start-up, instead of leaving the backend to
crash-loop. A built-in `maxmemory` above 1 TiB is refused, and so is an `idlePollIntervalMilliseconds` below
`pollIntervalMilliseconds`, but only when `readerMode` is `Interrupt` or `Adaptive` (the backend never compares the
two while `Polling`). For an external Redis the chart cannot see the server's configuration and leaves
`redisMaxmemoryBytes` unset, so the derived total falls back to its ceiling. Set `redisMaxmemoryBytes` to that Redis's
maxmemory. An explicit `redisMaxmemoryBytes` always wins. Options the chart does not surface can be set through
`backend.extraEnv`.

## Plugin roll target

On a clustered host the chart emits `Workloads__PluginRoll__FleetSize` from `replicaCount`. A roll needs a fixed fleet
size, so the chart supports no autoscaling. Membership below the target
delays the roll, while every current census member is processed. Set `workloads.pluginRoll.fleetSize` when the fleet
is not `replicaCount`.

## MQTT integrations

The chart deploys no MQTT broker and the backend needs none. An MQTT integration (Zigbee2MQTT, Home Assistant
discovery, Frigate events and the like) connects to the broker named in its plugin instance's configuration. Any
MQTT 3.1.1 or 5 broker works. With `networkPolicy.enabled`, plugin egress reaches a broker on TCP 1883 or 8883 inside
`networkPolicy.egressExternalServicesCidr`. A broker on another port, or one inside the cluster on a CNI whose
`ipBlock` rules do not match pod traffic (Cilium, for example), needs a NetworkPolicy of your own that allows the
backend pods to reach it.

## Ingress

The chart renders two Ingress objects. The first carries `/` and `/api` with `proxy-next-upstream: error http_503`,
`proxy-next-upstream-tries: "3"` and a `proxy-read-timeout` of `cluster.proxyReadTimeoutSeconds`. The controller's
default also retries on a timeout, which breaks the cluster library's rule, and ingress-nginx never retries a `POST`
or `PATCH`. The second object, `<fullname>-long`, carries `/hubs`, `/ws/workloads` and `/ws/pools` with the same retry
settings and a 3600 s read and send timeout. A key set in `ingress.annotations` wins on both objects.

Paths whose prefix is `/api`, `/hubs`, `/ws/workloads` or `/ws/pools` go to the backend Service, and every other path
goes to the frontend. `/ws/workloads/{instanceId}` is the raw-WebSocket workload gateway: sidecars connect to
`wss://<host>/ws/workloads/{instanceId}` on the same origin as the API. nginx-ingress performs the WebSocket upgrade
without extra configuration, and the gateway pings every 25 s or so, far inside the 3600 s read timeout.
`/ws/pools` is the gateway of the extra plugin pools that connect from outside the backend, and the chart's default
paths list it. An install with its own `hosts[].paths` adds it itself so that the Ingress sends the path straight to
the backend. Without it the pool's connection reaches the backend through the frontend's nginx (`location /ws/pools/`,
with the same one-hour timeouts as `/hubs/`), one hop more.

A request that reaches the frontend Service directly is proxied by the frontend's nginx to the backend Service by its
fully qualified name, `<fullname>-backend.<namespace>.svc.<clusterDomain>`, re-resolved every 5 seconds. Set
`clusterDomain` (default `cluster.local`) when the cluster's DNS domain differs.

## Client addresses behind the ingress

```yaml
forwardedHeaders:
  enabled: true
  trustedNetworks: []                    # empty: loopback, 10/8, 172.16/12, 192.168/16, fc00::/7
  forwardLimit: 1                        # count the entry the ingress controller appended
  forwardedForHeader: X-Forwarded-For    # or a CDN's single-value header such as CF-Connecting-IP
```

The ingress sends `/api` straight to the backend, so every request's peer is the ingress controller. The chart
therefore turns forwarded headers on by default, and the backend counts the client named in `X-Forwarded-For`. That
keeps the per-address rate limits and the failed-sign-in lock from counting every user as one address, where one
attacker's wrong passwords would block sign-in for everyone.

The consequence is that anything on a trusted network that reaches the backend without the ingress can name the
address it is counted as. If the backend is reachable other than through your ingress (a `LoadBalancer` or `NodePort`
backend Service, pods of other tenants on the same cluster network), set `forwardedHeaders.trustedNetworks` to the
ingress controller's pod CIDR or addresses. The list replaces the default. `enabled: false` turns the feature off.

The backend counts the `X-Forwarded-For` entry `forwardLimit` hops from the right, stopping early at an untrusted hop.
With the default of 1 that is the address the ingress controller saw, which is the client only when the ingress
controller is the first hop to see it. So:

- Add one to `forwardLimit` for each HTTP proxy in front of the ingress, and make each one trusted.
- A TCP (layer 4) proxy or load balancer in front of the ingress hides the client unless it speaks PROXY protocol to
  the ingress controller. So does a cloud load balancer with `externalTrafficPolicy: Cluster`, which replaces the
  client with a node's address. Every client is then counted as that one address with no warning in the log, and a
  few wrong passwords from anyone block every password sign-in.
- Behind a CDN, set `forwardLimit` to reach the entry the CDN's edge appended, and let only the CDN's published
  address ranges reach the origin. Whatever reaches it directly writes that entry and chooses its own address.
- Behind a CDN that sets a single-value client header, you can read that header instead: `forwardedForHeader:
  CF-Connecting-IP` with `forwardLimit: 1`. The same rules hold: the hop in front of the backend must be trusted, and
  the origin must accept only the CDN's ranges, or anyone reaching it directly forges the header. `X-Forwarded-For`
  is then not read at all, so a request that reached the origin without the CDN and without the header is counted as
  the backend's own peer (the ingress controller).

To check, read the blocked address in the `auth.login.blocked` audit entry or in the backend's "Password sign-ins from
{address} are blocked" log line. If it is a proxy or a node, a hop is uncounted, untrusted or hiding the client. See
[Configuration](configuration.md#forwarded-headers-and-the-counted-client-address) for the
backend options.

## Secrets

The chart validates secrets at render time (`helm template`, `helm install`, `helm upgrade`). The render fails when a
required secret is missing, empty or a known placeholder, so a release cannot go out with an insecure default.

The JWT signing key, the bootstrap administrator password, the OIDC state signing key and the database password each
take exactly one source:

| Source | Meaning |
|---|---|
| `value` | The secret inline. Use at least 32 random bytes for the signing keys, for example `openssl rand -base64 64` |
| `existingSecret` | A Secret you created, as `{ name: ..., key: ... }` |
| `externalSecret` | An External Secrets Operator resource: `storeRef` and `remoteRef`, for example `{storeRef: {name: vault, kind: ClusterSecretStore}, remoteRef: {key: reeve/jwt-signing-key, property: value}}` |
| `file` | A path already mounted into the backend container through `backend.extraVolumes` and `backend.extraVolumeMounts`, such as a CSI secret volume. Reeve waits for the file at start and reloads it when it changes |
| `ref` | A reference to a secret provider, see [Secrets from a provider](#secrets-from-a-provider) |

```yaml
secrets:
  jwtSigningKey:
    externalSecret:
      storeRef: { name: vault-backend, kind: ClusterSecretStore }
      remoteRef: { key: reeve/jwt-signing-key, property: value }
database:
  password:
    existingSecret: { name: reeve-db-password, key: password }
```

Secret-backed sources are mounted read-only and passed to Reeve as `<NAME>_FILE`. The chart never puts these values in
container environment variables. Two configured sources for one setting fail the render.

The auxiliary secrets take the same four non-reference sources (`value`, `existingSecret`, `externalSecret`, `file`):
`adapters.matterBridge.workloadTokenSource`, `adapters.matterBridge.dacKeySource`,
`cameras.mediaPlane.auth.passwordSource` and `cameras.mediaPlane.ingest.secretSource`. A `file` source for the Matter
bridge or the media plane must also be mounted into that pod through its `extraVolumes` and `extraVolumeMounts`, and
the backend needs it too where it reads the same value (`backend.extraVolumes`, `backend.extraVolumeMounts`).

- The Matter bridge and the backend receive the workload token as `REEVE_WORKLOAD_TOKEN_FILE` and
  `MatterBridge__WorkloadToken_FILE`.
- The bridge's DAC key is delivered as `MATTER_DAC_KEY_FILE`. `dacKeySource.file` names a path already mounted into the
  sidecar.
- MediaMTX's password is read from a mounted file by an init container that writes the runtime configuration into an
  `emptyDir`. It is never set in the MediaMTX environment.
- The media plane's ingest secret is read only by the backend. MediaMTX receives a per-camera credential derived from
  it.

`ref` is refused for `redis.external.password`, `metrics.bearerToken`, the Matter bridge workload token and DAC key,
and the media plane's password and ingest secret. The Matter bridge and MediaMTX do not resolve provider references,
and the other values have no consumer that does. With the ServiceMonitor enabled, Prometheus reads the metrics bearer
token from a Kubernetes Secret, so the chart rejects a `file` source there.

### Placeholders the chart rejects

An inline `secrets.jwtSigningKey.value` is rejected when it is one of `changeme`, `your-secret-here`,
`your-jwt-signing-key`, `your-jwt-signing-key-min-32-chars`, `your-secure-password`, `placeholder`, `replace-me`,
`todo`, `<changeme>` or `<placeholder>`, compared case-insensitively. An inline `secrets.bootstrapAdminPassword.value`
is rejected for the same strings except the two `your-jwt-signing-key` ones, and also for `admin`, `admin123`,
`admin123!`, `password`, `devpassword` and `devpassword123`. An inline `database.password.value` is rejected for `changeme`,
`your-secret-here`, `your-secure-password`, `placeholder`, `replace-me`, `todo`, `<changeme>` and `<placeholder>`. The
other secrets are not compared with these lists, so generate every value.

To check that the gate is active, render with a placeholder. The command must exit non-zero with
`SECURITY: secrets.jwtSigningKey.value is set to a known placeholder value.`:

```bash
helm template reeve deploy/helm/reeve \
  --values deploy/helm/reeve/values.example.yaml \
  --set secrets.jwtSigningKey.existingSecret= \
  --set secrets.jwtSigningKey.value=CHANGEME
```

### Data Protection key-encryption keys

`dataProtection.kek` and `dataProtection.kekPrevious` take the same source shapes, limited to an operator-created
`existingSecret`, a mounted `file` or a provider `ref`. The chart supplies them to the backend and to the pre-upgrade
migration Job. It rejects `value` and `externalSecret` there, because those resources are created during the normal
sync, after the migration hook has to start.

```yaml
dataProtection:
  kek:
    ref: vault:reeve/dataprotection#kek
  kekPrevious:
    existingSecret: reeve-dataprotection-kek-previous
```

To rotate a provider-backed key, write a new provider version and restart Reeve with the same unpinned reference. Keep
older versions until no key-ring row refers to them.

### Secrets from a provider

The database password, the JWT signing key, the bootstrap administrator password, the OIDC state signing key and the
optional plugin index token accept provider references. Configure the providers with `secretProviders`. The chart
mounts authentication material as files and passes the index token through `backend.extraEnv`:

```yaml
secretProviders:
  - id: vault
    type: vault
    parameters:
      address: https://bao.example.net:8200
      kvMount: kv
      auth:
        method: token
        token:
          existingSecret: { name: vault-token, key: token }
      allowedPrefixes: [reeve/]

secrets:
  jwtSigningKey:
    ref: vault:reeve/jwt#signing_key
  bootstrapAdminPassword:
    ref: vault:reeve/bootstrap#password
  oidcStateSigningKey:
    ref: vault:reeve/oidc-state#signing_key
cluster:
  ask:
    keySource:
      ref: vault:reeve/cluster#ask_key
database:
  password:
    ref: vault:reeve/db#password
```

Mount provider authentication files with `backend.extraVolumes` and `backend.extraVolumeMounts`. The backend resolves
references before it starts listening. It retries transient outages for at most
`backend.secretReferenceTimeoutSeconds` (240 s by default) and logs the retries to the console logger before the host
logging pipeline starts. When the timeout expires the process exits, and Kubernetes restarts the pod into
`CrashLoopBackOff` until the provider returns. Invalid references, access denials and TLS validation failures stop at
once with a diagnostic naming the setting, the provider and the failure kind. When any backend or migration Job
environment name ending in `_REF` is configured, `backend.extraEnv` included, the render requires that
`backend.secretReferenceTimeoutSeconds` plus `backend.postgresStartupWaitSeconds` plus a 60 s margin fits into the
enabled `startupProbe`.

### External Secrets

An `externalSecret` source (`{storeRef: {name, kind}, remoteRef: {key, property}}`) renders an
[External Secrets Operator](https://external-secrets.io) `ExternalSecret` for that setting. The operator syncs it every
`externalSecrets.refreshInterval` (default `1h`) into a Secret that the chart wires to the setting. The optional
`targetName` names that Secret. The operator must be installed.

## TLS trust for a private CA

```yaml
tls:
  trustedCaCertificates: ""        # one or more inline PEM certificates
  trustedCaCertificatesFrom:       # or a ConfigMap key; set only one of the two
    configMap: ""
    key: ""
```

The list is rendered as `Tls__TrustedCaCertificates` on the backend. After the system roots, the backend trusts it for
its own outbound TLS, and a workload that declares `bootstrap:trustedCaCertificates` receives it as
`REEVE_TRUSTED_CA_CERTIFICATES`. A block that does not parse stops the backend at start. The chart fails to render
when both forms are set.

An inline change rolls a backend Deployment by itself, and a StatefulSet unless `cluster.fullStopUpgrade` is on. A
ConfigMap change rolls neither, so restart the backend workload: `kubectl rollout restart
deployment/<fullname>-backend`, or with `persistence.plugins.mode=perReplica` delete the backend pods one at a time.
Either way, the change never reaches a running workload: redeploy each workload that should see the new list (on the
Manual provider, render the artifacts again and deploy them). Npgsql, Redis, Kubernetes, Docker and the Loki sink are
not covered; see
[Network egress](../architecture/security/network-egress.md#tls-trust-for-a-private-ca).

## OIDC

The chart has no `oidc` values for providers. Identity providers (authority, client ID, scopes, role claim and client
secret) are configured through the administration UI or API and stored in the database. A deployment can instead
declare them as the `Managed:Oidc`
[managed configuration](managed-configuration.md) through `managed.files` or
`managed.existingConfigMap`. A client secret is then the `ClientSecret`, `ClientSecret_FILE` or `ClientSecret_REF` of
a declared provider, and a file or reference is resolved when the backend starts.

`authentication.oidc.callbackBaseUrl` is the public address of the frontend (the callback is built from it), and
`authentication.oidc.allowInsecureMetadata` and `allowPrivateMetadata` relax the checks on provider metadata
addresses. Both default to `false`.

## Workload settings

The chart has no workload-settings values. The deployment declares the provider entries and the selection as the
`Managed:WorkloadProviders` and `Managed:WorkloadOrchestrator`
[managed configuration](workloads-configuration.md#managed-workload-settings) through `managed.files` or
`managed.existingConfigMap`. They apply only when every backend replica declares the same content. Without these
sections the settings stay the administration panel's.

```yaml
managed:
  files:
    workloads.json:
      Managed:
        WorkloadProviders:
          Kubernetes:
            Namespace: reeve-workloads
        WorkloadOrchestrator:
          Provider: kubernetes
```

A kubeconfig or registry token is given as `Kubeconfig_FILE` or `Token_FILE`, with the file mounted through
`backend.extraVolumes` and `backend.extraVolumeMounts`, or as `Kubeconfig_REF` or `Token_REF` for a secret provider. A
change to the ConfigMap does not roll the pods; see [Updating](../../deploy/helm/reeve/README.md#updating).

Enabling the Kubernetes workload provider with `workloads.kubernetes.enabled` renders a Role and RoleBinding for the
backend's ServiceAccount. That Role can read and delete every Secret in its namespace, because RBAC cannot scope
create and list to names. The namespace is the release namespace unless `workloads.kubernetes.namespace` names another.
If you share the release namespace with other applications, name a dedicated namespace there and set the same
namespace under Integrations, Workloads: the chart value moves only the RBAC, and if the two disagree every API call
returns 403. The workload pods are not covered by this chart's NetworkPolicy. In a default-deny cluster, give each one
an egress rule to the backend Service.

## Pod security

The pods run at the Pod Security Standards `restricted` level by default:

```yaml
podSecurityContext:
  runAsNonRoot: true
  runAsUser: 65532
  fsGroup: 65532

securityContext:
  runAsNonRoot: true
  runAsUser: 65532
  allowPrivilegeEscalation: false
  readOnlyRootFilesystem: true
  seccompProfile:
    type: RuntimeDefault
  capabilities:
    drop:
      - ALL
```

The root filesystem is read-only. The chart mounts `emptyDir` volumes at the paths that must be writable: `/tmp` on
the backend (ASP.NET Core temporary files and the WebAssembly plugin compile cache, `XDG_CACHE_HOME=/tmp/.cache`), and
`/tmp` (the PID file) and `/var/cache/nginx` (the cache and the server configuration the image renders at start) on the
frontend. The frontend container listens on port 8080; the frontend Service keeps its own `service.frontend.port`.

The backend pod sets `automountServiceAccountToken: false`, and the backend container mounts what the platform's
automount would give it ([service accounts](https://kubernetes.io/docs/reference/access-authn-authz/service-accounts-admin/)),
read-only at `/var/run/secrets/kubernetes.io/serviceaccount`: a projected volume with the account's token (`token`), the
cluster's CA bundle (`ca.crt`, from the `kube-root-ca.crt` ConfigMap) and the pod's namespace (`namespace`). No other container of the pod mounts it, whether the default pool runs as a
[sidecar](#the-default-pool) or as a child of the backend.

## Network policy

```yaml
networkPolicy:
  enabled: false
  ingressNamespaceSelector:
    matchLabels:
      name: ingress-nginx
  ingressPodSelector:
    matchLabels:
      app.kubernetes.io/name: ingress-nginx
  egressAllowOidc: false
  egressExternalServicesCidr: "0.0.0.0/0"
  egressSecretProviders:
    - cidr: 192.0.2.10/32
      port: 8200
```

With `networkPolicy.enabled`, the backend and migration pods accept ingress only from pods matching
`ingressPodSelector` in namespaces matching `ingressNamespaceSelector` (both must match). Their egress is limited to:

- PostgreSQL (`postgresql.external.port`): an `ipBlock` on `egressExternalServicesCidr` (a CloudNativePG cluster
  included).
- Redis: the built-in Redis pod, or an `ipBlock` for an external Redis.
- An operator-run MQTT broker (TCP 1883 and 8883): an `ipBlock` on `egressExternalServicesCidr`.
- DNS (53, TCP and UDP) in the `kube-system` namespace. If lookups fail, check that your DNS pods run there.
- The error-reporting backend's port, when `errorReporting.backend.enabled`.
- An external OIDC authority (TCP 443), when `egressAllowOidc: true`.
- The Kubernetes API server (TCP 443 and 6443), when `workloads.kubernetes.enabled`. A remote API server on another
  port needs a rule of your own.
- The media plane's control, signalling and remux ports, when it is enabled.
- Secret providers at literal IP addresses (the port from the address, default 443 for HTTPS and 80 for HTTP).
  Providers addressed by DNS name need an entry in `egressSecretProviders`.

A NetworkPolicy cannot select a destination by DNS name. Add a CIDR and port for each provider host name that resolves
outside the cluster. The backend and the migration pods share the rule, and Helm prints a reminder whenever providers
and NetworkPolicy are both enabled, because DNS changes can make an old CIDR stale. The provider rules accept `ipBlock`
CIDRs only, so an in-cluster Service ClusterIP cannot be targeted. A pod-CIDR rule may work with CNIs that apply
`ipBlock` to pod traffic.

The default `egressExternalServicesCidr` of `0.0.0.0/0` allows any IP, including private ones. External services on
corporate private networks must be reachable, so this is the default. Restrict it to a subnet (for example
`203.0.113.0/24`) if your network isolates external services some other way.

With `pools` set, the backend's policy also admits the pool pods on the backend's HTTP port (8080) and on the egress
proxy's port, and the pool pods get a policy of their own, `<fullname>-pool` (see
[Extra plugin pools](#extra-plugin-pools)). With `pools` set and the default pool as a sidecar, the policy also admits
the backend pods on the egress proxy's port and allows them to reach it (see [The default pool](#the-default-pool)).

The built-in Redis gets its own policy, `<fullname>-redis`: only the backend pods may connect to it, on its port. A
host-network pod on the Redis node is not covered by a pod selector, which is one reason the built-in Redis always has a
password: with no `redis.builtin.passwordSource` the chart generates 48 characters into `<fullname>-redis` and reads it
back on every upgrade. Under `argocd.enabled` the chart cannot read it back, so it refuses until a `passwordSource` names
a Secret created out of band. `redis.builtin.allowNoPassword: true` runs it open, only for a cluster where nothing else
can reach it. Anything
else you point at the Redis needs a NetworkPolicy of your own. With the media plane enabled, it gets an ingress-only
policy as well.

The cluster needs a CNI that enforces NetworkPolicy (Cilium and Calico do, Flannel does not). External OIDC needs the
cluster to reach the provider's address on port 443 through an `ipBlock`.

## Scaling

```yaml
replicaCount: 3
```

The chart renders no HorizontalPodAutoscaler: a plugin roll waits for a fixed fleet size, so you scale by changing
`replicaCount`. `coordination.clustered` is on above one replica; set it only to override that.
`workloads.pluginRoll.fleetSize` defaults to `replicaCount`; set it if the fleet is a different size. Rate-limit
counters live in Redis, so a per-user limit holds across replicas with no setting.

`replicaCount` controls the backend and is also the frontend default. Set `frontend.replicaCount` to scale the
stateless frontend independently. Frontend pods have a preferred hostname anti-affinity by default: `frontend.affinity`
replaces it, and `{}` disables it. The top-level `affinity` applies to backend pods only.

```yaml
podDisruptionBudget:
  enabled: null     # null: rendered when replicaCount is above 1; true or false overrides
  minAvailable: 1
```

The budget limits evictions such as a node drain. Scaling the StatefulSet to 0 and deleting pods, which is how the full
stop works, are not evictions and ignore it.

Default resources:

```yaml
resources:
  backend:
    limits: { cpu: 1000m, memory: 1Gi }
    requests: { cpu: 250m, memory: 512Mi }
  frontend:
    limits: { cpu: 500m, memory: 256Mi }
    requests: { cpu: 100m, memory: 128Mi }
```

## The default pool

The default pool is the pool every plugin type runs in unless the type is assigned elsewhere.
`defaultPool.mode` decides where it runs:

| `defaultPool.mode` | The default pool runs |
|---|---|
| empty (the default) | As a `sidecar`, or as a `child` when the backend is clustered (`replicaCount` above 1 or `coordination.clustered`), because a clustered backend launches its own pool on every replica |
| `sidecar` | As a container of its own in the backend pod |
| `child` | As a process the backend launches inside its own container |

The chart refuses `sidecar` with a clustered backend, and any other value than the three above. With `replicaCount`
above 1 and `coordination.clustered` set to `false`, every replica has its own sidecar, as it has its own child.

The sidecar is a native sidecar container: an entry of `initContainers` with `restartPolicy: Always`, which the kubelet
starts before the backend container and stops after it ([sidecar containers](https://kubernetes.io/docs/concepts/workloads/pods/sidecar-containers/)).
It runs the backend's image and tag as `/bin/sh -c` with a loop that starts `dotnet /app/Reeve.PluginHost.dll`, waits
for it and starts it again after a pause that doubles from 1 to 30 seconds and starts over after a run of more than 60
seconds, the values of the supervisor that launches the child. The pool process ends whenever its session ends; the loop
keeps the container running, so the kubelet does not restart it, with the restart delay that grows up to five minutes
after each exit ([pod lifecycle](https://kubernetes.io/docs/concepts/workloads/pods/pod-lifecycle/)), and each start of
the pool is a fresh process. When the process exits with code 2 (bad arguments) the loop exits with 2 and the container shows as failing.
On SIGTERM the loop passes the signal to the process, waits for it and exits with 0. The loop is the container's first
process and waits for the pool process only. The pod does not share its process namespace. The sidecar has no startup,
readiness or liveness probe. A pool that is away is reported the way every pool that connects is:
[A pool that is not connected raises one alert](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert).

The sidecar connects to the backend at `http://127.0.0.1:8080` as every pool that connects, with the id `default`. It
mounts a Secret volume that holds the token and nothing else, an `emptyDir` of its own for the plugin files it fetches
(`REEVE_POOL_FILES_DIR`) and an `emptyDir` of its own for `/tmp`, capped at 1Gi. It mounts none of the backend's volumes: not
`backend.extraVolumes`, not the plugins volume, not the secrets and the managed configuration the backend reads. It
gets none of the backend's environment and none of the pod's service account token. Its security context is the
backend's. Its environment is `XDG_CACHE_HOME` (the cache of the WebAssembly plugins) and `defaultPool.extraEnv`, which
renders last and wins: the variables the child pool received from the backend's environment (`DOTNET_*`, `TZ`, `LANG`,
`LC_ALL`, `SSL_CERT_FILE`, `SSL_CERT_DIR`, `HOME`, `TMPDIR`, listed in
[the default pool process](configuration.md#the-default-pool-process)) reach the sidecar from no other place, so set
them there.
`defaultPool.resources` is the sidecar's resources, a request and no limit by default; they are not taken from
`resources.backend`.

The token is a secret setting of the chart. `defaultPool.tokenSource` takes `value`, `existingSecret` or `externalSecret`
in the forms of the other secret sources ([Secrets](#secrets)). With none the chart generates `rpt_` and 43 characters,
keeps them in the Secret `<fullname>-default-pool-token` (key `token`) and reads them back on every upgrade. Under
`argocd.enabled` the chart cannot read a generated token back, so it refuses until a token source is set or
`defaultPool.mode` is `child`. `file` and `ref` are refused: the sidecar reads its token from a Secret the chart mounts,
and it has no provider for a `ref` and no access to the backend's `hostSecretMounts`. The backend reads the token as
`Plugins__Pools__Default__Token_FILE`, the sidecar as `REEVE_POOL_TOKEN_FILE`, both from the one volume. A changed
`value` or generated token changes the checksum of the pod's Secrets and restarts the pod; after a rotation of an
`existingSecret` or `externalSecret` token restart the backend pod yourself, because the backend and the sidecar read it
once at start.

In this mode the chart sets `Plugins__Pools__Default__Launch` to `None` and the token file on the backend, and the
backend's egress proxy settings (`Plugins__Pools__EgressProxy__*`):

- With no `pools` the proxy listens on `127.0.0.1` and is advertised as `127.0.0.1`, on `backend.poolEgressProxy.port`
  (default 1080). Only the sidecar reaches it: the backend Service carries no port for it and the policy has no rule
  for it.
- With `pools` the proxy listens on every address and is advertised as the pod's own address, which the chart gives
  the backend container as `REEVE_POD_IP` (the downward API's `status.podIP`; a `$(VAR)` reference expands only from a
  variable earlier in the list, [define interdependent environment variables](https://kubernetes.io/docs/tasks/inject-data-application/define-interdependent-environment-variables/)),
  and the backend Service carries the port. Whether a pod's traffic to its own address passes a NetworkPolicy depends
  on the cluster's network plugin, so with `networkPolicy.enabled` the backend's policy admits the backend pods on the
  port and allows them to reach it.

The port must not be 8080 in this mode, as with `pools`. `backend.extraEnv` renders last and wins, so the chart refuses
a `Plugins__Pools__Default__*` or `Plugins__Pools__EgressProxy__*` entry in it while the default pool is a sidecar:
those are set by `defaultPool` and `backend.poolEgressProxy`, and an entry of your own would give the backend a token
or a proxy address the sidecar does not have. With `defaultPool.mode=child` the chart sets none of these variables and
`backend.extraEnv` is where the child's settings go, as the [configuration reference](configuration.md#the-default-pool-process)
says.

## Extra plugin pools

An extra plugin pool is a process that runs plugins and connects to the backend, which keeps the plugins' files and
decides what runs where. Create the pool in the panel (the Pools tab) or declare it in managed configuration, then let
the chart run it. The chart does not declare a pool to the backend. Each entry of `pools` is the id of the pool and
exactly one of `token` and `existingSecret`:

```yaml
pools:
  - id: edge
    token: rpt_<the token the panel showed>
  - id: lab
    existingSecret:
      name: reeve-pool-lab
      key: token
```

The panel's Helm values show the first form. With `token` the chart keeps the token in a Secret,
`<fullname>-pool-<id>-token`, key `token`; the Deployment never carries it, and the pod reads it from a file. A token
in your values is in your values file, in the Helm release and in the rendered Secret: where that is not acceptable,
make the Secret by your own means and name it with `existingSecret` (a name and a key). A new `token` in the values
restarts that pool's pod on the next `helm upgrade`, because the pool reads its token once at start. The chart cannot
read an `existingSecret`: after a rotation update the Secret and run `kubectl rollout restart
deployment/<fullname>-pool-<id>`. Entries can also set `resources` (the backend's by default), `nodeSelector`,
`tolerations` and `affinity`.

Each entry renders a Deployment, `<fullname>-pool-<id>`, with one replica and the `Recreate` strategy. The pool runs
exactly the image and tag of the backend (the handshake refuses any other build), started as
`dotnet /app/Reeve.PluginHost.dll`, with the backend's security context and no service account token: a pool runs
plugins, and the backend's account can read Secrets and create workloads. Its pod shares its process namespace, which
gives it a process that reaps the children a plugin leaves behind, and has 30 seconds to end the plugins it runs. The
image's files are read-only. An `emptyDir` holds the plugin files the pool fetches from the backend
(`REEVE_POOL_FILES_DIR`) and another holds `/tmp`. A plugin writes no file beside its own assemblies. The pool dials the
backend Service (`REEVE_POOL_URL`).

The chart sets `REEVE_POOL_READY_FILE` to a file in the pod's `/tmp` and gives the container a readiness probe that runs
`/bin/sh -c '[ -f "$REEVE_POOL_READY_FILE" ]'` ([the variable](plugin-pools.md#settings-of-the-pool)). The pod is
ready from the moment the backend accepts the pool's handshake until its session ends. That is a convenience for
rollouts: what the file says and does not say is in the variable's row. The pod of a pool that does not exist in the
backend is never ready, so `helm install --wait` or `helm upgrade --wait` with such an entry fails when its `--timeout`
runs out: create the pool first (in the panel or in `Managed:Pools`). The probe has no setting, and the chart sets no
liveness and no startup probe.

The chart refuses to render when:

- an `id` is not a pool id (1 to 63 characters of lowercase letters, digits and hyphens, beginning and ending with a
  letter or digit; the chart makes a Kubernetes name from it), makes a name of more than 63 characters with the
  release's name, or is `default` (the default pool is run by `defaultPool`), or two entries have the same id;
- an entry sets both `token` and `existingSecret`, or neither, or an `existingSecret` without both a name and a key;
- the backend is clustered (`replicaCount` above 1 or `coordination.clustered`): a clustered backend refuses
  every extra pool at boot, so run one replica;
- `backend.poolEgressProxy.port` is 8080, the backend's own HTTP port (also without `pools`, while the default pool is a
  sidecar), or equals `service.backend.port`.

With `pools` set the chart sets `Plugins:Pools:EgressProxy` on the backend: it listens on every address on
`backend.poolEgressProxy.port` (default 1080), advertised as the backend Service's name (as the pod's own address while
the default pool is a sidecar, see [The default pool](#the-default-pool)), and the backend Service carries the port under
the same number. A plugin that needs the network in a pool reaches it through that proxy, which
admits only the credentials of a live grant. Without `networkPolicy.enabled` the port is open to every pod that can
reach the backend Service, which is the chart's default; with `service.backend.type` `LoadBalancer` or `NodePort`
the port is published with the Service, and only a live grant's credentials admit a dial. With the policy, only the pool
pods are admitted to the port. A plugin in a chart-run pool that needs the network without the proxy, such as a device
on the LAN or its own workload dialled with its own socket, cannot reach it, by the policy; calls to the workload
through the vended client still work, because the backend dials them.

## Plugin storage across replicas

Built-in plugins ship in the image. Only installed (marketplace) plugins need a writable volume, and each replica owns
its plugin root. With `persistence.plugins.enabled: true`, choose a mode:

- `persistence.plugins.mode: perReplica` renders the backend as a StatefulSet in which every replica gets its own
  `ReadWriteOnce` PVC (`size`, `storageClassName`). Installed plugins survive a restart. More than one replica needs
  `coordination.clustered=true`.
- `persistence.plugins.mode: ephemeral` gives each replica its own `emptyDir`. On boot the backend restores the
  installed plugin set recorded in the database from the cluster's copy in object storage, and from each plugin's
  source for any artifact that copy cannot supply. An unreachable source never blocks the boot: the plugin is
  restored on the next install broadcast or restart.

## Database migration

A Kubernetes Job runs the database migration as a pre-install and pre-upgrade hook, before the backend starts:

```yaml
databaseMigration:
  enabled: true
  serviceAccountName: ""
  createServiceAccount: true
  backoffLimit: 3
  restartPolicy: Never
  runMigrationsOnStartup: false
```

| Value | Meaning |
|---|---|
| `enabled` | Run the migration Job |
| `serviceAccountName` | An operator-created ServiceAccount for the Job. Empty uses the chart-created hook account, `<fullname>-db-migrate` |
| `createServiceAccount` | Create that hook account when `serviceAccountName` is empty. Set it to `false` only when you pre-create `<fullname>-db-migrate` |
| `backoffLimit` | Retries of the Job |
| `runMigrationsOnStartup` | Also migrate during pod start. With `false`, only the Job migrates. With `enabled: false`, set it to `true`, or nothing migrates and the serving replica exits with code 75 |

The Job runs `--migrate-only`, which reads the database password, the bootstrap administrator password and the Data
Protection key-encryption keys when they are set. It mounts neither the JWT, the
OIDC state key nor the cluster Ask key (`cluster.ask.keySource`), but the render still requires `secrets.oidcStateSigningKey` to have a source. The backend keeps its
regular release ServiceAccount, and the Job uses the separate hook account. For Vault Kubernetes auth, bind the role to
`system:serviceaccount:<namespace>:<fullname>` and `system:serviceaccount:<namespace>:<fullname>-db-migrate`. For
OpenBao JWT auth, use `type: jwt`, `user_claim: sub`, `bound_claims.sub` containing both subjects, and
`bound_audiences` matching the configured audience. With a shared identity, set
`databaseMigration.serviceAccountName` to the name from `serviceAccount.name`. The hook account is needed only while
the Job runs.

Helm removes the generated migration Secret and ExternalSecret hook resources after a successful run. A failed upgrade
can leave them until the next upgrade's `before-hook-creation` cleanup. Argo CD keeps these hook resources and their
owned ExternalSecret targets until the next sync, because deleting a PreSync Secret on its own success could race the
migration Job. The migration ServiceAccount also remains until the next install or upgrade. After a failed or
uninstalled release, remove the leftover `<fullname>-db-migrate` ServiceAccount, the `*-db-migrate-database` and
`*-db-migrate-bootstrap` Secrets and the `*-db-migrate-*-source` ExternalSecrets, once you have confirmed that no
migration Job uses them.

## Health checks

- The liveness probe (`/health/live`) checks that the pod is alive.
- The readiness probe (`/health/ready`) covers the primary database and the cluster library's check, which passes while
  the replica serves (it has joined and applied what was acknowledged). The synchronous-replication check only warns and
  never takes a pod out. A replica that is loading, fenced or running in safe mode is out of rotation, and a lone
  safe-mode replica leaves the Service without an endpoint, see
  [Troubleshooting](troubleshooting.md#a-single-replica-in-safe-mode-on-kubernetes). Redis and
  the read replica never take a pod out.
