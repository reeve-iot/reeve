# Plugin pools

Every native plugin runs in a pool: a process that loads plugin code and talks to the backend over a private session. A
pool is a Reeve [application](../architecture/applications.md) of the built-in type `plugin-pool`. You deploy it in the
Pools tab, and Reeve runs it through its workload provider: Docker beside a Compose stack, Kubernetes for the Helm chart,
or Manual, where you apply what Reeve renders ([where Reeve runs a pool](#where-reeve-runs-a-pool)). Reeve generates the
pool's token, keeps it, gives it to the pool's workload and brings the pool to its own build after an upgrade. There is
no pool you start by hand. A plugin that needs hardware of a machine asks for it as a
[workload](../architecture/workloads.md), not through a pool.

A plugin type runs in the pool it is **placed** in, and only there. An install of a native type places it in the pool
the install names, or else in the pool that is the **default**; an update keeps the pool, and a pool that becomes the
default later moves nothing that is placed already. The default is a switch of one pool in the panel (exactly one pool
or none), and it is only the pool that new installs choose when they name none. A native type that is in no pool does
not run until you assign it in the panel ([a type that is in no pool](#a-type-that-is-in-no-pool)). [Plugin
trust](../architecture/security/plugin-trust.md) states what a plugin of a pool shares with the backend. A pool gives a
plugin type a process and a container limit of its own. How the session works inside is in [the connection of a
pool](../architecture/plugins.md#the-connection-of-a-pool).

## What a pool is, and what it is not

- **One backend replica hosts it.** A pool keeps one session with one backend. On a clustered backend
  (`Coordination:Clustered`) that replica is the pool's host: the plugin instances of the pool's types start and run on
  it, and the other replicas forward a call for one of them to the host
  ([what a clustered install does with a pool][clustered]). The pool dials the gateway URL of the workload provider, so
  any replica behind it can take the session, and the replicas learn the host from each other's status reports within
  one or two status intervals.
- **Exactly the backend's build.** The pool runs the image `ghcr.io/reeve-iot/reeve-plugin-pool` with the tag of the
  running Reeve version, which the release builds from the same source and Dockerfile as the backend's image, and the
  handshake refuses any other build ([both sides are one build](../architecture/plugins.md#both-sides-are-one-build)).
  `Workloads:ProductImages:Components:plugin-pool` names another reference, tag or digest
  ([workloads configuration](workloads-configuration.md)); point it only at an image built from the backend's own
  commit ([what the build identity covers](../architecture/plugins.md#the-build-identity)). After an upgrade Reeve
  updates every pool to the new image ([updating the pools](#updating-the-pools)).
- **No readiness check.** Nothing in the backend's readiness reads a pool, so a pool that is away leaves the replica
  ready. What shows is the instances' health, the alert `plugin.pool_not_connected` and the Pools tab
  ([what "not connected" means](#what-not-connected-means)).
- **The workload provider runs it.** The backend does not start the pool's process itself: it deploys the pool's
  workload, and the provider starts it, restarts it after every exit and tears it down when the pool is deleted. The
  container has its own memory limit and environment. It has no init process, so a child process a plugin started and
  left behind is not reaped until the container restarts ([what a pool does not get from the backend][not-get]).
- **It keeps its own copy of the plugin files.** The backend does not share its file system with the pool. It lists
  a plugin's build, and the pool fetches the files over the session into its files volume and loads from that copy.
- **No plugin writes files beside its assembly.** This is a rule of the platform for every pool. A pool
  refuses a build whose copy holds a file that is not one of the build's own files, with the text in
  [a pool's file refusals](troubleshooting.md#a-pool-refuses-a-plugins-files). Use a release of the plugin that
  does not write there.
- **No pool is a security boundary between its types.** All the types of one pool share its process
  ([plugin trust](../architecture/security/plugin-trust.md)).

## Deploy a pool in the panel

A fresh install has no pool, and no plugin can be installed or updated from a repository until one exists. Configure a
workload provider first ([workloads](../architecture/workloads.md)), then open Plugins and the Pools tab
(`/app/admin/plugin-pools`). The tab needs the permission `integrations.manage`. Deploying a pool needs the capability
`PluginInstall` and the permission `workloads.approve` as well; making a pool the default and assigning a type need the
capability `PluginInstall`; a new token, clearing the default and deleting a pool need only `integrations.manage`
([what a pool request answers](../architecture/plugins.md#what-a-pool-request-answers)). The tab lists every pool with
whether it is connected, since when, the plugin types it holds with their instances, and the state of its workload. On a
clustered host a pool shows the replica that hosts it ("Hosted by replica ...") with the host's session, build and
instances, and no host line when no replica hosts it; [the pool's
alert](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert) says that no replica hosts it. A card
shows the host one or two status intervals after the pool connected.

1. Choose Deploy pool. The id is 1 to 63 characters of lowercase letters, digits and hyphens that begins and ends with a
   letter or digit, and the name is 1 to 100 characters. The id is what the pool presents when it connects. `default` is
   an id like any other.
2. Choose the pool's settings ([the pool's workload](#settings-of-the-pool)) and review what it needs. The review is
   the preview of the application type `plugin-pool`: the consent the workload needs, under the same rules as any
   workload. A pool that needs more than the baseline needs the `PrivilegedInstall` switch.
3. Deploy it. Reeve creates the pool's row with a new token, deploys its workload with that token, and the pool connects
   once the provider runs it. A deployment the backend refuses removes the row again, and the dialog shows the backend's
   text.
4. Make the pool the default. The default is the pool that a native install chooses when it names none, and there is at
   most one. Clear it, or make another pool the default, whenever you like: nothing that is placed moves.
5. Assign the types that are in no pool ([below](#a-type-that-is-in-no-pool)). Each type starts without a restart.

The same request is `POST /api/plugins/pools` with the `id`, the `name`, the `parameters`, the optional
`requiredProcesses` and the `requirementsFingerprint` of the preview `POST /api/applications/types/plugin-pool/preview`.
The generic application routes refuse to deploy or remove a pool: a pool is deployed and deleted only through the Pools
tab, which creates and deletes its row with its application. Starting and stopping a pool are the application's own
(Start and Stop on the pool's card, `PUT /api/applications/{id}/enabled`). A stopped pool is not connected, and its
types do not run.

Each pool's card has its workload's state, Start or Stop, the settings the pool runs with, New token and Delete. The
settings form changes the pool's parameters, and the pool restarts with them.

In the install dialog of a native plugin a pool picker offers the pools with the default preselected; with no default
pool it has no selection and the install button waits for a choice. The update of a type that is placed shows its pool
read-only, and one of a type that is in no pool asks for the pool. With no pool,
installing or updating a plugin from a repository, by hand or automatically, is refused with `no_plugin_pool`, and
the marketplace and repository pages show the reason and offer no install or update; while the pool list cannot be
read they do the same. Uninstalling, the instances and the Pools tab keep working. With pools and no default, a native
install must name its pool and is refused with `install_pool_required` otherwise. A pool that still holds an installed plugin type cannot be deleted: move the types to another pool or
uninstall them first (`pool_has_types`). The default pool can be deleted, and then no pool is the default. Deleting a
pool tears down its workload, its files volume included, and then removes the row.

A request the backend refuses (a repeated id, an id or name that does not fit, a pool that still holds types when you
delete it) shows the backend's text inside the dialog, which stays open.

**A pool Reeve did not deploy.** A pool row that has no application, which is every pool an installation created
before pools were applications, cannot connect: the gateway refuses its token, and a new token for it is refused with
`pool_not_deployed`. Its card says so. Deploy a pool, make it the default if the old one was, move the old pool's
types to it and delete the old row ([upgrading](upgrading.md#plugin-pools-are-reeve-applications)).

## A type that is in no pool

A native type has a pool only when a row says so: the install writes it, and so does an assignment in the panel. A type
that has no row, which is every bundled native type of an install that was never assigned and any type installed before
placement existed, is **not in a pool** and does not run. Its instances show the health `Faulted` with the text "The
plugin type '<type>' is not assigned to a pool, so it does not run. Assign it to a pool in Settings > Plugins > Pools
(plugin_type_unplaced)", and the start of the backend logs one Warning that names every such type. Nothing starts a
retry that you would have to wait for: assign the type in the Pools tab ("Not assigned to a pool"), and every
replica starts its instances as soon as it applies the assignment, without a restart.

A bundled type keeps its pool when its last instance is deleted; only an uninstall removes the row.

## Where Reeve runs a pool

A pool runs where the effective workload provider runs workloads, and the provider's gateway URL is the address the
pool dials (`bootstrap:backendBaseUrl`, [the gateway URLs](workloads-configuration.md#the-gateway-urls)). The URL has to be
reachable from where the pool's container runs.

### The pool of the Compose stack

A Compose stack runs pools through the Docker workload provider, which needs the overlay
`docker-compose.docker-workloads.yml` ([the Docker socket](deployment.md#the-docker-socket)). The overlay mounts the
Docker socket, joins the backend to the network `reeve-workloads` under the alias `reeve-backend`, and advertises the
backend's egress proxy there as `reeve-backend` ([network egress](#network-egress-of-a-pool)). Set the provider's network
to `reeve-workloads` and its gateway URL to `ws://reeve-backend:8080` in the orchestrator settings, then deploy the pool
in the panel. The pool's container is on `reeve-workloads` and not on the stack's default network, so it reaches the
backend and its egress proxy and not the database or Redis.

The Docker provider serves one backend only ([running multiple
replicas](running-multiple-replicas.md#the-docker-workload-provider)), so a stack with `docker-compose.multi.yml` deploys
its pools with the Manual provider ([below](#with-the-manual-provider)) or moves to Kubernetes. A pool of such a stack
dials the balancer, `http://balancer:8080`, and each backend advertises its own egress proxy address (`backend`,
`backend2`, `backend3`) on the stack's default network.

### On Kubernetes

The Helm chart runs no pool of its own and refuses a `pools` value ([the chart's plugin
pools](helm-values.md#plugin-pools)). Reeve deploys each pool through the Kubernetes workload provider into the
workloads namespace. The pool dials the provider's gateway URL, which is the backend Service inside the cluster, and
reaches the egress proxy at the address of the backend pod that hosts it; a network policy of your own has to let pool
pods reach the backend Service and the backend pods' proxy port ([network policy](deployment.md#network-policy)).

### With the Manual provider

With the Manual provider Reeve renders the pool's workload, its token included, and you apply it on the machine that
runs it ([the Manual provider](../architecture/workloads.md)). Reeve neither starts nor restarts what it renders, so:

- Read the artifact with `POST /api/workloads/{id}/artifacts/reveal?format=env`, which needs `workloads.approve`. It
  holds every variable the pool reads, `REEVE_POOL_TOKEN` included. Apply it again after a new token, after an upgrade
  of Reeve (the artifact names the new build's image, and a pool of the old build is refused with `build_mismatch`)
  and after a change of the pool's settings.
  The workload's Deployment artifact panel renders it with "Reveal live token". A reveal hands out the pool's current
  token and issues none; rotating the workload token does not revoke it. A token that leaked stays valid until you
  give the pool a new token in the Pools tab.
- Run the container with a restart policy such as `--restart unless-stopped`. A pool ends when its session ends, for
  example when the backend restarts, and expects to be started again.

Point the provider's external gateway URL at an address
that machine reaches: the frontend's nginx proxies `/ws/pools/` to the backend, so the origin the panel is published at
works, and a reverse proxy in front of it must pass WebSocket upgrades on `/ws/pools` and keep its read timeout above
the session's heartbeats ([requirements](requirements.md#network)). A container cannot reach a loopback address, and
over `http` the pool's token and its whole session cross the network in clear. For a type with network egress set the
egress proxy section on the backend to an address that machine reaches ([network egress](#network-egress-of-a-pool)).

## Settings of the pool

The type `plugin-pool` declares one workload, `plugin-pool`, of kind service, with these settings. The parameters are
the ones the deploy dialog and the pool's settings form show.

| Setting | Value |
|---|---|
| Resources | requests 100m CPU and 256Mi memory, limits 2000m CPU and 1024Mi memory |
| `files` volume at `/var/lib/reeve` | 2Gi, criticality cache. The pool keeps the plugin files it fetched below it. It is a volume because a `tmpfs` is mounted `noexec`, and loading an assembly needs mapped executables |
| Scratch `/tmp` | 1Gi |
| `security.runAsUser`, `security.fsGroup` | 1654, the image's own user |
| `security.readOnlyRootFilesystem` | `true` |

Reeve gives the workload its environment; none of it is a parameter.

| Variable | Source |
|---|---|
| `REEVE_POOL_ID` | The pool's id, set by the host for the pool's workload |
| `REEVE_POOL_URL` | `bootstrap:backendBaseUrl`, the provider's gateway URL. The scheme is `http`, `https`, `ws` or `wss`; `http` and `https` are dialled as `ws` and `wss`, and the path of the URL is kept below the route `/ws/pools/<id>` |
| `REEVE_POOL_TOKEN` | The pool's token, the provisioned credential `pool-token`. The provider writes it when it applies the workload: Docker into the container's environment, Kubernetes into the instance Secret, which the pod reads it from. The value is outside the workload's spec hash. A revealed `env`, `compose` or `helm-values` artifact holds it, and the `kubernetes` artifact's secret one-liner creates the Secret with it |
| `REEVE_POOL_FILES_DIR` | `/var/lib/reeve`, the files volume |
| `REEVE_POOL_SILO_PORT` | `11111`, the port of the pool's Orleans silo. The workload exposes it |
| `REEVE_POOL_GATEWAY_PORT` | `30000`, the port of the silo's gateway. The workload exposes it |
| `XDG_CACHE_HOME` | `/tmp/.cache` |

The pool host also reads the optional `REEVE_POOL_ADVERTISED_ADDRESS`, with `REEVE_POOL_ADVERTISED_SILO_PORT` and
`REEVE_POOL_ADVERTISED_GATEWAY_PORT`, and `REEVE_POOL_READY_FILE`; no workload sets them. The pool host reads them once
at start. A setting that is wrong or missing ends the process with exit code 2 and a text on its standard error that
names the variable and never the token. Every log line the pool writes starts with a UTC time. A dial that is not
answered within its deadline is a failed attempt and is retried with the others ([the
dial](../architecture/plugins.md#what-the-pool-host-does-at-start)). The pool's own output is in its workload's log, not
in the backend's.

## The pool's silo and its ports

Every pool process runs one Orleans silo that belongs to a cluster of its own, named by the pool's id, next to its
session ([the pool's silo](../architecture/plugins.md#the-pools-silo)). The silo listens on the two ports of the
workload (`REEVE_POOL_SILO_PORT`, `REEVE_POOL_GATEWAY_PORT`) on every interface and advertises the container's address
(the first IPv4 address that is neither loopback nor link-local) with those ports. Both ports speak TLS and require a
certificate the backend issued for the pool's token: the gateway port accepts the pool's own replicas and the backend,
the silo port only the pool's own replicas.

Reeve does not check reachability in advance. Make sure that:

- the replicas of one pool reach each other's silo port and gateway port, and the backend reaches the gateway port of
  every replica. A container network, a Kubernetes namespace or a Compose network does this by itself; a firewall or
  network policy of your own has to let these two ports through;
- a pool that runs outside the network of the backend, with the Manual provider, sets `REEVE_POOL_ADVERTISED_ADDRESS` to
  the IP address the backend and the other replicas reach it at, written in full (a host name or `10.1` is refused), and
  `REEVE_POOL_ADVERTISED_SILO_PORT` and `REEVE_POOL_ADVERTISED_GATEWAY_PORT` when a port is published as another one.
  The listen ports stay the two variables above.

A host with no usable address and no `REEVE_POOL_ADVERTISED_ADDRESS` ends the pool at start with exit code 2 and a text
that names the variable. A pool whose silo cannot start for another reason (the backend does not answer) stays connected
over its session, logs a Warning with the reason and tries again with a growing delay; the container's ready file is not
written meanwhile. A silo that the cluster declares dead is replaced by a new one in the same process. A pool whose
token was revoked ends with exit code 5 once, whichever call found out, and logs one Error line that says so.

### What the backend does with a pool's gateways

Every serving replica of the backend holds one Orleans client per pool, built from the pool rows, never from a count
you set ([the pool clients](../architecture/plugins.md#the-backends-pool-clients)). A replica that does not serve, is
fenced or is in safe mode holds none. The client reads the pool's gateways from the pool's membership rows, connects
with the backend's certificate and accepts only a silo whose certificate carries the pool row's current token. A
rotated token rebuilds the client at once, and a pool whose silo is started with the new token is reachable again
without a restart of the backend. The backend's certificate is valid for a year and a client is rebuilt with a new one
30 days before it ends. A pool whose silo is replaced, such as a pool process restarted on the same address, is
connected again within about 10 seconds of the new silo becoming active, and its instances start on the new silo. The
replica writes one Warning when a pool's fault changes and one Information line when the pool connects again.

A pooled instance's host calls go to the backend replica that answered its spec, its home. When a backend replica is
replaced by one with another replica id, such as a replaced Helm pod, the instances homed on it are reloaded without
operator action: a replica that stops tells the pools at once, and one that crashes is forgotten by the pools after
90 seconds, and then the live replica with the lowest replica id reloads each of its instances, whose new binding comes
from a live replica. A call of the plugin that was waiting for the old home, an open upload, a read handle or a camera
viewer of the old binding ends with an error; an upload that did not commit stores nothing.

A replica that cannot connect raises `plugin.pool_not_connected` for a pool whose [required process
count](#a-pools-required-process-count) is 1, two minutes after the fault began, so a pool that is starting or being
updated raises nothing. The text is written by the replica that sees the fault, one sentence per gateway and replica:

- "The gateway 10.0.0.7:30000 of pool 'garage' cannot be reached from replica reeve-1." The gateway is listed in the
  pool's membership and the replica could not open a connection to it. A gateway that one
  replica reaches and another does not names the second replica only; check the network between that replica and the
  address.
- "Replica reeve-0 refuses the certificate of a silo of pool 'garage': StaleToken ..." The silo still runs on a token
  that was rotated out, or its certificate expired. Restart the pool so it fetches a new certificate.
- "Replica reeve-0 refuses the certificate of a silo of pool 'garage': NotIssuedByTheCa ..." The silo's certificate was
  issued by a pool certificate authority the backend no longer holds: its row in `integration.integration_settings`
  (`poolCluster`, `ca`) was deleted or the database was restored from a backup older than it, and the backend made a
  new one when it started. Restart the pool so it fetches a certificate of the current authority.
- "Replica reeve-0 finds no active gateway of pool 'garage'." No silo of the pool is registered as active.
- "Replica reeve-0 refuses pool 'garage': build_mismatch. The pool is build X, this backend is build Y." A silo of the
  pool runs another build than the replica ([updating the pools](#updating-the-pools)).
- "Replica reeve-0 cannot read the membership of pool 'garage': ..." The Orleans database does not answer.
- "Replica reeve-0 could not create the client of pool 'garage': ..." The certificate authority could not issue the
  backend's certificate; the replica tries again every 30 seconds.

The alert clears at the first pass after every replica reports the pool without a fault.

## Updating the pools

A pool must run the backend's build. Its image follows the backend on its own: the default of the product image
`plugin-pool` is tagged with the running Reeve version, and the tag is computed again at every reconcile, so after an
upgrade every pool's workload moves to the new image without an update. An override in
`Workloads:ProductImages:Components:plugin-pool` is yours to move with the backend; a pool of another build is refused
with `build_mismatch`. A pool on the Manual provider moves when you apply its artifact again
([with the Manual provider](#with-the-manual-provider)).

An update is needed only when the built-in manifest of `plugin-pool` changes between builds. Reeve then updates the
pools together, as one cohort of the type `plugin-pool`: the workloads keep one installed version for the type, so one
pool is never updated apart from the others.

- **On its own.** The cluster unit `plugin-pool-follower` runs on one replica, not in safe mode, at its start and every
  minute ([placed unit kinds](running-multiple-replicas.md#placed-unit-kinds)). When the pools lag the manifest and no
  update of them runs, and every pool is started, its consent is in order and it has a requirements fingerprint, and the
  new version widens no pool's consent and needs no privileged install, it starts the update as the system
  administrator user. The Pools tab says that Reeve updates the pools on its own, and while the update runs that they
  are being updated. An update to a version that a pool's last update did not complete, because it was rolled back,
  abandoned or its rollback failed, is not started on its own again: it waits for a review.
- **After a review.** Otherwise the Pools tab shows "Review the pools' update" with the reason it waits (a widened
  consent, a stopped pool, or an update that did not complete), the consent of each pool and one "Update the pools"
  button, which needs `workloads.approve` and, for a privileged widening, the `PrivilegedInstall` switch.
- **Deploying a pool.** A new pool joins the deployed pools at their installed version while the manifest is the
  same. When the manifest changed, deploying a pool is refused until the pools are updated. While the workloads of the
  last removed pool are still torn down and no other pool is deployed, deploying a pool is refused with `Busy`; deploy
  it again once they are gone.

The review is `GET /api/plugins/pools/update`, which needs `integrations.manage`:

| Answer | Meaning |
|---|---|
| 200 | The preview: `fromVersion`, `toVersion`, `deploymentJson`, `automatic`, and `pools`, each with `applicationId`, `name`, `enabled`, `lastUpdateFailed`, `consent`, `requirementsFingerprint`, `widensConsent` and `requiresPrivilegedInstall` |
| 204 | Nothing to update |
| 409 | The replicas run different builds; update once every replica runs one |

`POST /api/plugins/pools/update` starts the cohort and needs `workloads.approve` as well. Its body is
`{ "pools": [{ "applicationId", "requirementsFingerprint" }] }`, one entry for every deployed pool, with the
fingerprints of the review. It answers 202 with the `cohortId`, 400 when a pool is named twice, and 409 when a pool was
deployed or removed since the review, a pool is stopped (the answer names it: start or delete it), a workload provider
switch is pending, or a fingerprint no longer matches (review again). The generic `api/applications/{id}/update` and
its preview refuse a pool.

## The token and its rotation

A token is `rpt_` and 43 characters of the URL-safe base64 alphabet, which 32 random bytes give. Reeve generates it when
it deploys the pool. The backend stores a hash of it, which the gateway compares, and a copy protected with ASP.NET Data
Protection (purpose `Reeve.PluginPools.Token.v1`), from which it gives the token to the pool's workload. The Pools tab never
shows the token. A user with `workloads.approve` can read it from the pool's workload artifact
(`POST /api/workloads/{id}/artifacts/reveal`), which is how a pool run by the Manual provider gets it; anyone who read
it that way is cleared by a new token. The copy is readable only with the backend's Data Protection key ring: back the
key ring up with the database ([backup and restore](backup-and-restore.md)). When the keys cannot read a pool's copy,
the workload's credential is refused with a text that says to give the pool a new token in Settings > Plugins > Pools.

Choosing New token in the panel rotates it. The backend stores the new hash and copy, ends the pool's live session and
sends the pool a shutdown request that says "its token was rotated", and the old token stops working at once. Reeve then
restarts the pool's workload, so the provider creates it again with the new token, and the pool connects with it. A
stopped pool gets the new token when it is started. A pool on the Manual provider connects again once you apply its
artifact again ([with the Manual provider](#with-the-manual-provider)). While the pools are being updated a new token
is refused with `Busy`; give it once the update ends. When an update begins between the new token and the restart,
the pool keeps the new token but is not restarted, and the answer is `Busy` with a text that says so: give it a new
token again once the update ends. A rotation or a
deletion that lands after the pool's handshake was accepted and before the backend published its session sends no
shutdown request, and the pool ends with exit code 4 instead; the effect is the same.

Deploying a pool, rotating its token and deleting it are configuration writes: the answer comes once every running
backend has applied them. When that wait runs out the answer is `202 write_unconfirmed`. The change is made. How a write
that was not confirmed behaves is described in [how configuration reaches every
replica](running-multiple-replicas.md#how-configuration-reaches-every-replica).

The backend frees the pool's leases and bindings, and restarts its instances, one grace after the session ends (30
seconds with the default heartbeat, see
[the grace](../architecture/plugins.md#one-session-per-pool-the-slot-and-the-grace)), because it cannot kill a pool and
has to wait until the pool's copies are gone. The heartbeat is `Plugins:Pools:HeartbeatSeconds` of the backend, [one setting for every
pool](configuration.md#plugin-pools).

## Exit codes

The workload provider restarts the pool after every exit.

| Code | Meaning |
|---|---|
| 0 | A stop signal, or a shutdown the backend asked for (a rotation, a deletion or the backend's own stop). The pool logs one line that says which |
| 1 | The pool failed with an unexpected error |
| 2 | A setting is wrong or missing, or the files directory cannot be prepared |
| 4 | A session that was accepted ended otherwise: the socket broke, no frame arrived for three heartbeats, or the protocol was violated |
| 5 | The backend answered 401 to a call of the pool's cluster store: the pool's token was revoked or rotated, or the pool was deleted |

Code 3 does not occur in this mode: a refused handshake is retried until a session is accepted. A pool that has never
been accepted does not exit at all; it logs one Warning per failed dial with its reason and waits, with a growing delay
that tops out at 30 seconds.

## The session and the gateway's limits

- **Heartbeat and grace.** Both sides send a heartbeat every `Plugins:Pools:HeartbeatSeconds`
  (5 seconds by default) and end the session when no whole frame arrives for three intervals. When a
  session ends the pool is not connected at once, and the backend frees its leases and bindings, and restarts its
  instances, one grace later (30 seconds with the default heartbeat), because it cannot kill the pool.
- **The handshake limit.** The pool gateway counts the attempts of each source address in a window of its own, with
  the two settings the workload gateway uses (`Workloads:Gateway:HandshakeRateLimitPermits`, 20, and
  `HandshakeRateLimitWindowSeconds`, 60; [workloads configuration](workloads-configuration.md#the-workload-gateway)).
  An attempt past the limit is answered 429 before its credential is read, and an accepted handshake gives its
  attempt back. The calls a pool makes to the backend's cluster store (`/api/pool-cluster/`) count in the same bucket: only
  a call whose token is refused keeps its attempt, and every other call, a failed lookup included, gives it back. A source
  that has used up the bucket with refused tokens is answered 429 on both routes. Behind a reverse proxy that is not in
  `ForwardedHeaders:TrustedNetworks`, every client has the proxy's address, so they share one bucket. The Warning is written each time a source passes its limit, and not for the refusals that follow, so a
  pool that retries in a loop does not write one line per attempt. The address counted is the one the forwarded header
  names when the peer is inside `ForwardedHeaders:TrustedNetworks`, and with that list empty every private range is
  trusted. A caller inside a trusted network, a pool among them, can therefore name the address that the handshake
  limit and the sign-in lockout count. The list is the operator's setting
  ([forwarded headers](configuration.md#forwarded-headers-and-the-counted-client-address)), and how the networks
  around the deployment are separated is the operator's matter. Pools behind a NAT, or behind a second proxy that is
  not counted, share one counted address. Behind the balancer of `docker-compose.multi.yml` each pool is counted under
  its own address, because the backends trust the balancer's `X-Forwarded-For`; behind a balancer the backends do not
  trust, the balancer's address is the counted one for every pool behind it. A pool on the stack's default network can
  also reach a backend directly with a header of its own, and only plugin code written for it does so.
- **One session per pool.** A second process that presents the same pool's token is refused with
  `pool_already_connected` while the first holds its session, and until the grace of a session that ended has passed.
  Every backend also takes a host slot in its database for each pool, so a session needs the database to
  answer: while it does not, the backend refuses a new session with `host_slot_unknown` and the pool dials again, and a
  session already admitted stays until the database answers again after more than the slot's time to live, when the first
  renewal ends the session and the pool dials again. A pool whose slot another backend holds (the same process dialing another backend meets it until the first host's grace has ended), or a new process of a pool
  whose previous session's slot this backend has not released yet, is refused with `pool_hosted_elsewhere`; the same
  process in that window is refused `replica_unexpected`; a backend that stops serving while it admits a pool
  refuses with `backend_not_serving`. The pool retries each of them, and the next dial is admitted once the slot is free,
  which is at most the grace plus `ClusterMutex:RenewInterval` plus `Cluster:SafetyMargin` after a backend died.

## Moving a type to a pool

The Pools tab lists the types of each pool, and each type's row has a Move button. Choose the target pool and confirm:
the backend assigns the type and every running instance of it reloads in the new pool, which is the same reload an
operator's Reload runs. Two things follow. The dialog states the first; this page states both:

- The reload loads the **installed** version of the type, so a version that was installed and not yet reloaded
  becomes the running one with the move.
- The request for a move does not reset an instance's recovery back-off at once, where an operator's own reload
  does; the move's reload resets it when the old copy stops.

A type keeps the pool it was placed in. The default only places a new install that names no pool, so making another
pool the default moves nothing, and an update of a placed type writes nothing. A type that is in no pool is assigned the
same way ([above](#a-type-that-is-in-no-pool)); its instances start without a restart. An uninstall of a type removes its
row, so installing it again places it anew; deleting the last instance of a type removes nothing. A row that an uninstall
or a declaration left behind for a type that is not installed goes with the pool when you delete the pool.

A type's card on the Available plugins tab shows a chip with its pool, which leads to the tab, and a warning chip when a
native type is in no pool.

The request is refused before anything changes in these cases, each with a code and a text the dialog shows:
`pool_not_connected` (the pool has no live session: start it, or wait until its workload runs),
`pool_in_grace` (the pool the type is assigned to lost its session less than one grace ago, 30 seconds with the
default heartbeat: try again then),
`not_pool_host` (on a clustered backend, no replica reports the pool, which the text says with the next step, to check that the pool's host is running with its token and then try again, or whether it is connected cannot be told now: a request that reaches
a replica that does not host the pool is forwarded to the one that does and answered by it; the text names the host
when one is named but cannot be reached from this replica),
`type_not_offered`, `type_not_pooled`, `pool_unknown`, `egress_proxy_not_configured` (a type that uses network egress,
below), `verification_refused`, `pool_not_answering`, `assignment_changed` (another request changed the type at the same
moment: read the tab and try again), `capability_switched_off`, and `plugin_files_unreadable` when the
backend cannot list the type's files. When the request was forwarded to the host and the host did not run it
(`not-host`, `host_fenced`, `build_mismatch`, `forward_not_taken`, `forward_refused`, `forward_request_too_large`), the
answer is 503 with that code and nothing was assigned: try again. When the host took it and did not confirm,
`assignment_unconfirmed` (504) says it may have been assigned: read the pool list before you try again. A move made while
another backend holds the grace of the type's current pool can run an instance in two processes for at most one grace
(30 seconds with the default heartbeat), a short double connection of its devices. [What each means and what the backend
does](../architecture/plugins.md#a-move-reports) is in the architecture; [what to
do](troubleshooting.md#a-pool-or-assignment-refusal) is in troubleshooting.

**A pending move.** An instance that still runs in the pool its type left shows "Runs in <pool>" under its type, with
the reason of the last attempt when one failed. The backend repeats the reload after 15 seconds, then at doubling
intervals up to 5 minutes, until the instance has moved or the assignment changes; an instance that is not running
starts in the new pool at its next start. A refusal found before the old copy stops keeps the instance running where it
is: the type's build is refused by this host (the entry, its manifest, its factory declaration or its start checks) or
by the pool's verification, a type with network egress meets `egress_proxy_not_configured`, or the target pool is away
(not connected), in which case the reason says so and the move completes at the first repeat after the
pool is published. The reason lives in the memory of the backend, so after a restart it is empty until the next attempt.

A start that fails in the new pool, after the old copy stopped, leaves the instance stopped: its health carries the
failure's text, the list shows no running pool and no move refusal, and it stays down until the cause is removed.

During a move a block, an alert delivery and a flow call in flight in the old pool are cut: a block fails with the
retryable `plugin-pool-lost`, an alert is dropped and a flow call is answered `Retry`. A flow is not moved with its
type: when the host of its pool is no longer the process that owns the flow, the flow's next step ends it with an error
that says to start it again, and where no host is known the step answers `Retry` with the text of the refusal.

**A pool that only its silo serves.** When this replica holds no session of the pool, no replica reports one, and its client
of the pool's silo is connected, the assignment is made here and the type is not verified in the pool: a build that the
pool refuses is not refused at the assignment (`verification_refused` is a session path). The verification happens when an
instance starts, in `host.instance.spec`, and every instance of the type then reads Refused with the verification text
until the type is installed again or moved.

## Network egress of a pool

A plugin that holds `http.outbound` reaches the network through the backend's SOCKS5 proxy, where its grant applies. A
pool is told the proxy's address by the backend, so the backend needs the section
`Plugins:Pools:EgressProxy` (`ListenAddress`, `Port`, `AdvertisedHost`, all three or none;
[configuration](configuration.md#the-pool-processes)). It is ordinary configuration, not a managed feature.

- Without the section, a start of such a type in such a pool, the assignment of the type to the pool and a reload of
  its instance are refused with `egress_proxy_not_configured`. An update of such
  a type whose reload is refused for the missing section leaves the instance on its previous version, and the install
  reports no restart remedy and no badge.
- A clustered host takes the section like any other. Each backend advertises its own address: a binding's credentials
  live in the memory of the replica that hosts the pool, so a pool is told the address of its host's listener and no
  other, and after the pool moves to another host it dials that host's. In safe mode the listener is not started.
- The port is published on no host interface. In the Compose stack the services of the stack's default network, and
  with `docker-compose.docker-workloads.yml` every workload on `reeve-workloads`, can reach the port, so only the
  per-binding password admits a dial. In the chart the proxy listens on every address of the backend pod, which is
  reachable at the pod's address from every pod that can reach it, because the chart creates no network policy; it is not
  on the backend Service. One of your own can admit the pool pods only (see [Network policy](deployment.md#network-policy)).
- **The hop between the pool and the proxy is not encrypted.** Besides the binding's credentials, every destination
  host name and port and the whole request and answer of a plain-HTTP target cross it in clear. TLS on the gateway URL
  does not cover this port. Keeping that network private is the operator's: a network of your own and a
  network policy are what do it (known limitation [a plugin reaches the network through the proxy
  only by its vended client][proxy-limit]).
- **Whose network a plugin's calls use.** The backend resolves the name and dials the target, so DNS, reach and source
  address are the backend's. Placing a pool beside a device gains nothing for calls made through the proxy.
- **A pool that the Manual provider runs elsewhere.** The address a pool is told is the advertised host of its host
  replica. The Compose files set it to a name only the stack's networks resolve, so a pool on another machine cannot
  reach it. For a type with network egress in such a pool, set the three keys on the backend yourself to a listen
  address and an advertised host that machine reaches, and open the port to the pools' network only, then restart the
  backend. Pools that need the proxy have to share one address all of them can reach.
- **Where the proxy's two Warnings are read.** A request that failed because the pool could not reach the proxy ("the
  egress proxy <host>:<port> cannot be reached") and a connect that timed out ("timed out: the egress proxy ... or the
  target did not answer") are written by the pool host to its own output under the binding's
  category, at the level the instance's minimum log level admits. Read them in the pool's log, not in the backend's;
  a plugin whose own request timeout is not longer than the connect timeout leaves no timeout line
  ([what the log holds][egress-log]).
- A connect timeout through the proxy reaches the plugin as an `OperationCanceledException` with an inner
  `TimeoutException`, not as an `HttpRequestException`, in every pool, and the pool logs it.

## What "not connected" means

A pool is connected while the backend holds its live session. It is not connected before its first session after the
backend started, and from the moment its session ends.

- **Health.** An instance of a type assigned to the pool reads `Faulted` with the cause `Pool` and "The pool '<id>'
  that runs this plugin is not connected.", followed by "Its last session ended at <time>." or "It has not connected
  since the backend started." On a clustered backend the text is "The pool '<id>' that runs this
  plugin is not connected. No replica hosts it now." The system status lists it with a link to the Pools tab. The
  first-dial window below applies to the health cause as it does to the alert.
- **The alert.** `plugin.pool_not_connected` is raised for a pool of a backend that is not clustered while at least one
  of its instances waits for it, meaning the instance's start failed because it found no pool. It names the pool, the
  replicas that report it away, the time it was last available and the number of waiting instances. Those instances
  raise no `plugin.load_fault` of their own, and an instance with another fault keeps its own alert. A pool nothing
  waits for raises nothing, so a pool just created or an idle one that fell away is silent. On a clustered backend the
  alert does not wait for an instance: it is raised for every pool whose [required process
  count](#a-pools-required-process-count) is 1, while no replica reports hosting the pool and the first-dial window has
  passed, and it says "any replica" ([how a clustered host fills the
  alert](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert)). The check runs every 30 seconds and
  clears at the first pass after the pool is back; while a pool ends its session again and again, the alert can clear
  and return ([why](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert)), and
  `PluginPoolRestarting` is the steady signal. After a start of the backend, neither the alert nor the health cause
  names a pool that has not been published since until its grace has passed. The grace is the first-dial window: 50
  seconds from the moment the backend has started (on a clustered backend, from the later of that moment on the replica
  that reads and the creation of the pool's row), which is the longest redial interval of a pool (30 seconds) plus a
  dial and a handshake of at most 10 seconds each. A pool that comes up or redials within its grace raises nothing, and
  one that was published and lost is named at once. After a type is moved, an instance whose fault names the pool it
  left is in neither list until its next start attempt, which is up to one recovery sweep
  (`Plugins:InstanceSweepInterval`, 60 seconds by default).
- **Devices of a running instance.** The proxies of a pool one replica cannot reach read Unknown with "pool unreachable"
  on that replica, and the instance stays recorded as running. The alert alone does not change the devices: the devices
  of the pool's instances read Offline only while the alert is marked as lost everywhere, which is the case when no
  replica hosts the pool, or when every serving replica reports the pool as not connected or reports a client fault for
  it older than the alert's wait. The replicas then record the instances as Faulted with "pool unreachable". An alert that
  names only some replicas (a gateway one replica cannot reach while another does) leaves the devices as they are. When
  the alert clears, or stops being lost everywhere, and the pool lists the instances as running, they and their devices
  come back.
- **The start.** A start for a pool that is not connected does not wait: it fails at once with
  `pool_not_running` and the text "The plugin type '<type>' cannot start while the pool '<pool>' is not connected
  (pool_not_running).", and the instance starts when the pool connects or at the first sweep after. The backend
  logs one Information line per stretch, "Plugin instance <id> (<type>) waits for the pool <pool>, which is not
  connected.". Whatever pass met the absent pool (the start pass after a boot, the restart after a
  lost session or the sweep) writes that one line and no Warning for the start, and the repeats of the stretch are
  Debug; the instance's fault list records one occurrence for the stretch and not one per sweep.
- **Triggers, blocks and alerts.** A trigger and a block of a type in a pool do not wait for it, because a pool is away
  until its container runs again. The triggers of the types of a pool that is not connected are not armed until it is
  back: the trigger sync logs one Information line per trigger for the stretch and no Error,
  `automation.pooled_trigger_unarmed` keeps its own bound (30 seconds and two passes), and the triggers arm, at the
  replica that holds the pool's session, when the pool connects
  ([triggers](../reference/automation-and-workflows.md#re-arming-and-bounded-starts)). A workflow block of a type in a
  pool fails at once with `plugin-pool-lost`, retryable, and the workflow's retry rule
  applies. An alert for a subscriber of such a type waits up to 30 seconds for the pool and is dropped, so the only
  notifier of a site does not belong in the pool whose absence it must announce. A flow step answers `Retry` or fails at
  once.
- **A delete.** Deleting an instance whose pool this replica has no client for answers 409 ("delete unfinished"), and a
  disable answers 503, unless the pool's Orleans membership table, which the backend stores, shows no live silo. A silo is
  live while its row is Active and its `IAmAlive` (or start time) is not older than Orleans' own staleness bound for that
  table, `IAmAliveTablePublishTimeout` times `NumMissedTableIAmAliveLimit` (1.5 minutes with Orleans' defaults). With no
  live silo nothing can be running, so the stop is accepted at once. After a backend restart, while the client is still
  connecting, a silo that keeps running its set makes the delete wait: it succeeds once the pool is connected again,
  the silo has been silent for the bound, or the type has left the pool. A table that cannot be read counts as live.
- **A request.** The assignment of a type to a pool that is not connected is refused with `pool_not_connected`. The
  verification of a type, which a start or a use makes, fails with `pool_not_running` and a text that names the pool.

## Stops, upgrades and the way back

A stop of the backend sends every pool a shutdown request and ends its session, and the pool ends with exit code 0 and
the workload provider starts it again. A pool dials again with a growing delay until the backend answers, so it comes
back after a backend restart without being touched. A stop of the Compose stack does not stop the pools, which the
Docker provider runs outside the stack's project: stop a pool with Stop on its card.

The pool and the backend are always the same build. After an upgrade a pool of the old build is refused with
`build_mismatch` until the new build's reconcile has moved its workload to the new image, which needs no update
([updating the pools](#updating-the-pools)). Going back to an earlier
release is the backup taken before the upgrade ([upgrading](upgrading.md#the-full-stop)); the pools then run the image
that release recorded.

## After a restore of the application database

A pool's supervisor keeps the generation of the last desired set it took, in the Orleans database and in memory. A restore
of the application database that keeps the Orleans database sets the backend's generation back below it, and the
supervisor then ignores every set the backend sends: no instance of the pool starts, stops or reloads, and the pool's
log (not the backend's, because the supervisor runs in the pool) holds a Warning that names both generations ("A desired
set of generation ... was ignored").

After restoring the application database, empty the Orleans database as well: drop it and create it again as at the
first deployment, restart the backend, which installs the Orleans scripts into an empty database at its start, and restart
every pool. The pools need the restart because a running supervisor keeps its generation in memory, and a silo's membership
row is gone with the table: nothing in the pool re-registers it, and the pool's only recovery is the new silo it starts on a
fatal condition, which a restart makes certain. Nothing in the Orleans database needs a backup: the pools' memberships,
the supervisors' sets and the instances' drain states are rebuilt or lost at the cost of one drain.

## Reverse proxies

The frontend's nginx proxies `/ws/pools/` to the backend with the upgrade headers and the one-hour timeouts of
`/hubs/`. The chart's Ingress sends `/ws/pools` to the backend with the long timeouts; an install with its own
`ingress.hosts[].paths` adds that path itself ([upgrading][ingress-path]).

## A pool on a clustered backend

On a backend with `Coordination:Clustered` a pool dials the backend's address and one replica admits it.
That replica hosts the pool, and each pool has one host at a time: the first replica to take the pool's host slot, in
the database, admits the session, and a second dial is refused with `pool_hosted_elsewhere` until the slot is free
([the session and the gateway's limits](#the-session-and-the-gateways-limits)). A pool that dials again after its
session ended may be admitted by another replica, which then is the host.

- **What runs where.** The plugin instances of a type that runs in a pool are started, stopped and reloaded by the
  pool's supervisor inside the pool, and every serving replica of the backend sends it the set of instances to run
  ([who drives the supervisor](../architecture/plugins.md#who-drives-the-supervisor)): there is no host of the instances,
  any replica reaches a running instance directly, and a replica that has not yet loaded the build the cluster
  installed sends nothing for the pool and logs that once at Information. Every replica holds a proxy for each running
  instance of a pool it is connected to, built from what the supervisor observed, and a call to the instance (a device
  command, a resync, a redescribe, a test notification, a plugin's HTTP endpoint, views, navigation, the list of
  actions, diagnostics, onboarding, notification sinks, the observation of a workload, and a camera's snapshots, streams,
  media origin and plane ingest) goes from the replica that took it straight to the instance, whichever replica started
  it. The replica that shows an instance's health reads it from the instance: each read answers the last report and
  fetches the next one, so a change of the plugin's health shows from the second read after it, without waiting for
  the 30-second pass. The live WebRTC viewing of a camera works from any replica: the open names the viewer's replica as
  the home of the session, the plugin's signals go to that replica, and that replica holds the viewer's session, so a
  viewer does not need the replica that issued the instance's binding.
  The reload of an instance by the REST route and the stop of a disable or a delete go through the supervisor of its pool
  from the replica that took the call, which audits them once. A reload the supervisor accepts answers success; the
  replica then reads the pool's state again. Every state the supervisor reports carries an epoch that each
  activation of the supervisor stores one higher and a number that grows with each change, and a replica ignores a report older than the last one it applied for that pool. A refusal answers 409 with the supervisor's text, a pool
  that does not answer within the cluster's `ActionTimeBudget` less 2 s (53 s by default), or whose supervisor is deactivated during the operation, answers 504
  `plugin_operation_unconfirmed` while the supervisor carries on, and a pool the replica has no client for answers 503
  `plugin_pool_unreachable`. Enabling an instance writes its row and the supervisor starts it; the create, the enable, or an edit that enables it answers once the replica that took it sees the instance running or failed, or after 20 seconds. Flows of pooled instances (action, repair and options flows) are not available in this build: their start answers 400
  `flow_unavailable_for_supervised_instance`, and their alerts, and the alerts handed to alert subscribers, offer no repair flow. What still goes to the host of the pool's session: a
  replica that is not the host forwards the start of a configuration, options, repair or action flow (the
  host of the pool owns the flow and every later step of it goes there; where no host is known the start answers
  `not_pool_host`, 503, and a start the host took and did not answer gives 504 `FLOW_OWNER_NO_ANSWER`: the flow may have
  been started and holds one of your active flow slots until it expires, a repair flow ends by itself 15 minutes after
  its last use), a peer call from a plugin of any replica to a plugin instance of the pool (instances of a type the
  caller lists as peers are listed from every replica), and the reload of an instance that no supervisor runs by the REST route (the host runs
  the reload, writes its audit entries and answers with its own replica id; the reload dialogue then confirms from the
  fleet health that names that replica, whichever replica serves the page, and accepts only a report the host published
  after the reload ended, and shows the loaded and pending build of the host or says it cannot read them). A reload the
  sender stops waiting for after 90 seconds still finishes at the host; a proxy of your own in front of the backend has
  to allow at least 100 seconds on the reload route and on the assignment route (`PUT
  /api/plugins/pools/{id}/types/{pluginTypeId}`, forwarded to the host with the same 90 seconds), or the person sees the
  proxy's 504 while the host finishes. A proxy's 504 on the assignment carries no `errorCode` and the host may still
  write the assignment: read the pool list before you try again. The confirmation can take up to one status interval
  after the reload ends. The refresh of an OAuth token, which a replica other than the host's performs for the instance,
  reads the client's refresh context from the host. Each snapshot or stream request at another replica holds one of the
  host's 64 request slots for as long as the plugin takes to answer, up to 10 s, and each signal of a live viewer holds
  one of the viewer replica's. Still refused with `not_pool_host`, and a text that names the host replica, "which no
  replica hosts now" or "whose host is not known now", is what needs the pool's own session or the type rather than the
  instance: triggers. The assignment of a type, a workflow block of the type and an alert for its subscribers are sent
  to the host for you, and end the same way only where no host is known. Send the others to the host, or send the
  request again: another replica of the load balancer may be the host. A start that joins a start still pending on a
  replica that skips it is answered "not started" and waits for the next recovery sweep, at most 60 seconds. A plugin
  An in-process plugin starts on every replica.
- **A block or an alert of a pool another replica hosts.** A workflow block of a type whose pool another replica hosts
  runs in the pool at the host, for a workflow that any replica runs. The run waits for it for at most five minutes
  and then fails the node with `plugin-block-forward-timeout`: the block may have run. A block that was refused before it
  ran fails with a code that says so (`plugin-block-forward-not-taken`, `-not-host`, `-host-fenced`, `-build-mismatch`),
  and the node's own retry applies. The block's inputs and outputs have to fit the cluster relay's 1 MiB (an input of
  512 KiB of ASCII fits; one of 1 MiB does not, and fails with `plugin-block-input-too-large`). It holds one of the
  host's 64 request slots while it runs, and the secret inputs of the block are revealed by the replica that runs the
  workflow, within 20 seconds for each reveal: a reveal that is not answered fails the reveal that asked and every later
  reveal of that run of the block with `plugin-block-reveal-unavailable`. An alert for a subscriber of such a type is
  delivered to the subscriber at the host and is dropped with a warning when the host is not known, its queue of 64 is
  full or the delivery fails; it is not repeated. Alerts are not kept in order across replicas, and an alert that more
  than one replica publishes reaches the subscriber once for each of them. A slow delivery to the host holds the other
  alerts of that subscriber behind it for at most 30 seconds.
- **What a forwarded call differs in.** A replica names the instances of another replica's pool one or two status
  intervals after they started, and an instance that stopped stays callable until the next report: a call that finds the
  instance gone is answered with the code `gone` (or `not-host`, `host_fenced`, `not-admitted`, `build_mismatch`,
  `forward_not_taken`), and nothing ran. The statuses are those a request has for `not_pool_host`: 400 for a device
  command, a resync and a test notification, 503 for a plugin's HTTP endpoint, and 409 for a reload. A reload that the
  host refuses with the answer a local reload gives (not found, being deleted, forbidden, not running) is answered as that
  local reload is. A forwarded call carries less than the same
  call at the host, because it travels inside the cluster relay's 1 MiB: a plain ASCII body of 512 KiB, the endpoint's own
  limit, still fits (413 above it), and a request or answer that does not fit is refused with `forward_too_large` (413 at
  the endpoint). A forwarded call costs more time, so a caller's own time limit, such as an alert delivery's 30 seconds,
  runs out earlier than at the host, and a call that is not confirmed ends with "forward unconfirmed" and may have run: a
  commission, an endpoint POST, an action start, a reload or a notification may have happened, or may repeat. A peer call
  whose forward ran nothing reaches the caller as "not available"; one that may have run reaches it as a failed call. A device command that
  carries an idempotency key replays safely; one without a key, such as a command an actor sends from the panel, may have
  run, like the other unconfirmed forwards. A write a plugin makes to its own configuration through a call it handles is not
  acknowledged before the call's answer. The host's 64 inbound request slots are shared by every kind: a forward that
  stays open, such as a commission, an endpoint request or a view build, holds one, and while all are held the flow
  submits, holder calls, redescribes, recovery restarts and replica logs sent to that host are not taken. While the
  replicas' status reports cannot be read the last known hosts are used for up to 45 seconds, and a call forwarded then may
  end with `forward_not_taken`; after that no replica names a host.
- **How a replica learns the host.** Each replica lists the pools it hosts in its status report, and the others read
  the reports. A replica therefore names a host one or two status intervals after the pool connected, and a pool whose
  host stopped is named by no host from the moment its report is no longer counted. While the reports cannot be read a
  refusal says the host is "not known now" and the Pools tab shows what the answering replica itself holds.
- **Network egress.** Every backend takes the egress proxy section and advertises its own address, so a type whose
  effective grant includes `http.outbound` runs in a pool on a clustered backend, through the proxy of the
  replica that hosts the pool. A replica without the section refuses the assignment and the start with
  `egress_proxy_not_configured`.
- **A pool's outage and its devices.** When the host loses the session of a pool, the instances of its types stop
  there, and the host records an outage for their devices (the sources go Offline); the next start of an instance at the
  replica that admits the pool lifts it, unless the host's queued outage record lands after the lift ([devices](../architecture/device-model.md#a-down-plugin-instance-holds-its-sources-offline)).

## A pool's required process count

A pool row has a required process count, 0 or 1 (1 by default), and every pool has one, the default included. The count is set when a pool is
deployed (`requiredProcesses` in the request) and changed with
`PATCH api/plugins/pools/{id}` and the body `{ "requiredProcesses": 0 }`. 1 means that the pool's absence raises
the alert `plugin.pool_not_connected` on a clustered backend. 0 means that no alert is raised for a pool that is away,
for a pool that is meant to run only now and then. A count other than 0 or 1 is refused with
`pool_required_processes_invalid` (400). The change is an audited write of the pool's row.

## Where to look when it does not work

[Troubleshooting](troubleshooting.md#a-pool-does-not-connect) lists the status the pool's log shows for each refusal of
its dial, each refusal of a pool or assignment request and each text of a pool's file refusals.

| Symptom | Cause | What to do |
|---|---|---|
| An instance of a pooled type reads Unknown with "pool unreachable" on one replica and Healthy on another | The first replica holds a proxy of an instance of a pool whose gateway it cannot reach (the pool's client of that replica is not connected), so the instance does not count as running there | Open the gateway port of the pool to that replica ([what "not connected" means](#what-not-connected-means)); the proxy is current again at the replica's next pass |
| The system status lists an instance of a pooled type with a state beside its health: Starting, Running, Stopping, Backing off, Refused, Outcome unknown or Pool unreachable | The state is the pool supervisor's own. Backing off is a failed start or stop that the supervisor retries with growing delays; Refused is the replica refusing the type (see the fault text); Outcome unknown is a start or stop that did not report in its budget; Pool unreachable is an instance of a pool that is lost everywhere | Backing off and Outcome unknown need no action; fix the fault text of a Refused instance, or the pool for an unreachable one |
| An instance reads Unknown with "starting in its pool" or "stopping in its pool" | The supervisor of the pool reports that lifecycle step in flight | Wait; a step the pool does not finish within its budget ends as a failed start with its back-off |
| An instance of a pooled type does not start or does not follow an upgrade, and a replica logs "This replica sends no desired set to the pool" at Information | That replica loaded another version of a type than the cluster installed, or has not loaded it, so it stays silent for the pool rather than send an old build; another replica that has loaded the build sends the set | Wait until the replica has applied the upgrade, or restart it. A pool no replica sends to keeps running what it ran |
| The devices of a pooled instance read Offline while the instance runs | The host of the pool lost the pool's session and queued an outage record for its devices. When another replica admitted the pool and started the instance before that record was written, the record lands after the start's lift | The next report of the plugin or the next start of the instance brings the devices back. Restart the instance to bring them back at once |

[clustered]: running-multiple-replicas.md#plugin-pools
[not-get]: ../architecture/plugins.md#what-a-pool-does-not-get-from-the-backend
[proxy-limit]: ../architecture/security/known-limitations.md
[egress-log]: ../architecture/security/network-egress.md#what-the-log-holds
[ingress-path]: upgrading.md#the-ingress-sends-the-pool-gateway-to-the-backend
