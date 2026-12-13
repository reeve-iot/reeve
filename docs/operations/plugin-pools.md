# Plugin pools

Every native plugin runs in a pool: a process that loads plugin code and talks to the backend over a private session.
The default pool is the pool every plugin type runs in unless you assign the type elsewhere. The backend starts it as a
child process, or, with `Plugins:Pools:Default:Launch` at `None`, starts no pool and the default pool is a pool that
connects, which has no row and takes its token from the backend's configuration
([configuration](configuration.md#the-default-pool-process)). The Helm chart runs it that way by default, as a container
of its own in the backend pod ([the default pool](helm-values.md#the-default-pool)), and the Compose overlay
`docker-compose.default-pool.yml` runs it as a service of its own
([below](#run-the-default-pool-as-a-service-of-its-own)). Each way has its own answer to what a plugin of the default
pool shares with the backend: [plugin trust](../architecture/security/plugin-trust.md) states it. An extra pool is a
pool you run as a container of your own, which connects to the backend with a token. It gives a plugin type a process
and a container limit of its own, and on another machine hardware of its own. How the session works inside is in [a
pool that connects from outside](../architecture/plugins.md#a-pool-that-connects-from-outside).

An extra pool is meant to run on the network of the site the backend manages, which is at most one complex of
buildings: on the backend's own Compose stack, in its cluster, or on another machine of the same site.

## What an extra pool is, and what it is not

- **One backend replica hosts it.** A pool keeps one session with one backend. On a clustered backend
  (`Coordination:Clustered`) that replica is the pool's host: the plugin instances of the pool's types start and run on
  it, and the other replicas forward a call for one of them to the host
  ([what a clustered install does with a pool][clustered]). The pool dials the backend's address, so any replica can
  take the session, and the replicas learn the host from each other's status reports within one or two status
  intervals. The chart runs the default pool of a clustered install as a child process of every replica
  ([the default pool](helm-values.md#the-default-pool)).
- **Exactly the backend's build.** The pool runs the backend's own image and tag, started as
  `dotnet /app/Reeve.PluginHost.dll`, and the handshake refuses any other build
  ([both sides are one build](../architecture/plugins.md#both-sides-are-one-build)). The build it compares
  does not cover every source of the pool host, so run the released image and not a host you built apart from its
  backend ([what the build identity covers](../architecture/plugins.md#the-build-identity)). The Compose overlay runs
  the pool from the very image Compose built for the backend of its stack, which makes the two one build.
- **No readiness check.** Nothing in the backend's readiness reads a pool, so a pool that is away leaves the replica
  ready. What shows is the instances' health, the alert `plugin.pool_not_connected` and the Pools tab
  ([what "not connected" means](#what-not-connected-means)). A pool that connects can keep a file for whatever starts
  it to read ([`REEVE_POOL_READY_FILE`](#settings-of-the-pool)); the backend does not read it. The chart's sidecar for
  the default pool has no probe.
- **The backend does not run it.** The backend neither starts, supervises nor kills an extra pool. Only the container's
  runtime reads its exit codes and restarts it, the container has its own memory limit and environment, and a child
  process a plugin started ends with the container ([what a pool does not get from the backend][not-get]).
- **It keeps its own copy of the plugin files.** The backend does not share its file system with the pool. It lists
  a plugin's build, and the pool fetches the files over the session into its files directory
  ([`REEVE_POOL_FILES_DIR`](#settings-of-the-pool)) and loads from that copy.
- **No plugin writes files beside its assembly.** This is a rule of the platform for every pool. A pool that connects
  from outside refuses a build whose copy holds a file that is not one of the build's own files, with the text in
  [a pool's file refusals](troubleshooting.md#a-pool-refuses-a-plugins-files). Use a release of the plugin that
  does not write there.
- **No pool is a security boundary between its types.** All the types of one pool share its process
  ([plugin trust](../architecture/security/plugin-trust.md)).

## Create the pool in the panel

Open Plugins, then the Pools tab (`/app/admin/plugin-pools`). The tab needs the permission `integrations.manage`, and
creating a pool and moving a type need the capability `PluginInstall`; rotating a token and deleting a pool do not
([what a pool request answers](../architecture/plugins.md#what-a-pool-request-answers)). It lists the default pool and
every extra pool with whether it is connected (running, for the pool the backend launches), since when, and the plugin
types it holds with their instances. On a clustered host a pool that connects shows the replica that hosts it ("Hosted by
replica ...") with the host's session, build and instances, and no host line when no replica hosts it;
[the pool's alert](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert) says that no replica hosts
it. A card shows the host one or two status intervals after the pool connected.

The default pool has no row, so its card has no New token and no Delete, and a request to rotate or delete it or to
create a pool with its id is refused ([what a pool request
answers](../architecture/plugins.md#what-a-pool-request-answers)). With `Plugins:Pools:Default:Launch` at `Child` the
card says the backend runs the pool. With `None` the card does not say so and says instead that the pool's token is
`Plugins:Pools:Default:Token`; changing it is described under [the default pool
process](configuration.md#the-default-pool-process).

1. Choose Add pool. The id is 1 to 63 characters of lowercase letters, digits and hyphens that begins and ends with a
   letter or digit (`default` is reserved) and the name is 1 to 100 characters. The id is what the pool presents when
   it connects.
2. The panel shows the pool's token once. Copy it before you close the dialog: nothing stores or lists it, and a
   lost token is replaced by [a new one](#the-token-and-its-rotation).
3. Start the pool by one of the roads the dialog shows: two Compose roads and the Helm values.

A request the backend refuses (a repeated id, an id or name that does not fit, a pool that still holds types when you
delete it) shows the backend's text inside the dialog, which stays open. The tab shows a managed feature read-only
([`Managed:Pools`](#declaring-pools-in-managed-configuration)).

## Run it beside the backend's Compose stack

The overlay `deploy/docker-compose.plugin-pool.yml` adds one pool to the stack. The dialog's first road gives it the
pool's id and token. Compose refuses the overlay while `REEVE_POOL_ID` is missing from `deploy/.env`, so start the
stack and create the pool first, write the two values, and only then name the overlay in the command. Adding the
overlay recreates the backend's container, which gains the pools' network and the proxy settings, so every plugin
instance restarts once.

1. Put the line `REEVE_POOL_ID=<the id>` in `deploy/.env`.
2. Put the token, alone, in the file `deploy/secrets/plugin-pool-token`. The overlay reads it as a Compose secret
   through `REEVE_POOL_TOKEN_FILE`, because Compose refuses an environment-sourced secret in a read-only service. Keep
   the directory at mode 0700 and the file at mode 0644, owned by the operator, as for the other files of
   `deploy/secrets/` ([deployment](deployment.md#supplying-secrets-from-files)).
3. Start it from `deploy/` with the base file and the overlay:

   ```bash
   docker compose -f docker-compose.yml -f docker-compose.plugin-pool.yml up -d
   ```

The overlay is written for one pool and is not combined with `docker-compose.multi.yml`, because a clustered backend
refuses the overlay's egress proxy section and does not start (a boot failure, which [ends the process with exit code
75 when the watchdog is on][boot-exit]). A second pool beside the stack is a copy of the `plugin-pool` service with its
own id, its own secret file and its own volume: do not follow the dialog for a second pool by editing the first pool's
`REEVE_POOL_ID` and `deploy/secrets/plugin-pool-token`, which would give the first pool's container the second pool's
identity.

What the overlay sets, and why:

| Setting | Why |
|---|---|
| `entrypoint: ["dotnet", "/app/Reeve.PluginHost.dll"]` | The image starts the backend by default; the pool is the plugin host program |
| `init: true` | The pool host is the first process of its container and reaps no orphaned child. A plugin can leave child processes behind, and the init process reaps them |
| `restart: unless-stopped` | A pool process ends after a session that was accepted and then ended, and starts again only when its container does, so every exit code, 0 included, has to restart it. `docker compose stop` is how you keep it down |
| `stop_grace_period: 30s` | The pool ends the plugins it runs within 15 s of a stop signal or a closed session. Docker's default of 10 s would kill it in the middle of that |
| `read_only: true`, `cap_drop: [ALL]`, `no-new-privileges` | Nothing a plugin runs can change the image's files or gain privileges |
| `tmpfs: /tmp` and a volume at `/var/lib/reeve` | The volume is the files directory (`REEVE_POOL_FILES_DIR`). It is mounted at the directory the image made for its user, so the new volume takes that owner, and unlike the `tmpfs` it allows mapped executables, which loading an assembly needs |
| the network `plugin-pools` | The pool is on a network of its own, declared `internal`, which the backend joins beside the stack's default network. The pool reaches the backend but not the database or Redis, and nothing outside the stack except through the egress proxy |

The backend's egress proxy listens on every address of the backend, on the port `REEVE_POOL_EGRESS_PORT` (default
1080), advertised as `backend`. Its port is published on no host interface, and only the password of a live binding
admits a dial. The stack's own services on the default network can reach the port as well
([network egress](#network-egress-of-a-pool)).

A plugin of such a pool that needs the network without the proxy, such as a device on the LAN or its own workload
dialled with its own socket, cannot reach it: the network has no route out. Calls to the workload through the vended
client still work, because the backend dials them. Remove `internal` or add a network to the `plugin-pool` service if
you need that, and read first the known limitation [a plugin reaches the network through the proxy only by its vended
client][proxy-limit].

## Run the default pool as a service of its own

The overlay `deploy/docker-compose.default-pool.yml` runs the default pool as the service `default-pool`, a pool that
connects, instead of a child process of the backend's container. Without it the stack keeps the child process. The
overlay sets `Plugins__Pools__Default__Launch` to `None` and the token file on the backend, runs the service from the
image Compose built for the backend with the id `default`, and reads the token from the file
`deploy/secrets/default-pool-token`, which `scripts/bootstrap-secrets.sh` creates with the others (it creates only the
files that are missing). The token is `rpt_` and 43 characters, as [above](#the-token-and-its-rotation). Start it from
`deploy/`:

```bash
docker compose -f docker-compose.yml -f docker-compose.default-pool.yml up -d
```

Adding the overlay recreates the backend's container, so every plugin instance restarts once, in the new service. The
service has the hardening, the restart policy, the stop grace period and the files volume of the extra pool's overlay,
for the same reasons ([above](#run-it-beside-the-backends-compose-stack)), a volume of its own, `default-pool-files`,
and a memory limit of 1G that the backend's does not share. It is on the internal network `plugin-pools` only, which the
backend joins. The egress proxy section of the backend is the extra pool's overlay's, so the two overlays combine: use
both for the default pool and an extra pool. Neither is combined with `docker-compose.multi.yml`, because a clustered
backend refuses the egress section and does not start.

What a plugin of the default pool shares with the backend in each mode is in [plugin
trust](../architecture/security/plugin-trust.md#what-a-plugin-of-the-default-pool-shares-with-the-backend). Here the
service shares neither the backend's files nor its secrets nor its environment, and has no route to the database or
Redis. The token is read once at start by the backend and by the service: after a change to the file, recreate both
(`docker compose up -d --force-recreate backend default-pool`). The service's output is in its own log (`docker compose
logs default-pool`) and not in the backend's. A pool that is away is reported as every pool that connects is ([what "not
connected" means](#what-not-connected-means)); the stack's `restart: unless-stopped` starts the service again after
every exit.

## Run it on another machine of the site

The dialog's second road is a Compose file with one service for a machine that does not run the backend's stack. It
carries the pool's id, the file `secrets/reeve-pool-token-<id>` for the token, and the URL the pool dials, which the
dialog prefills with the origin the panel is published at.

- **The URL is the published origin.** A container cannot reach a loopback address, so `http://localhost:5173` does not
  work from the pool's container. The frontend's nginx proxies `/ws/pools/` to the backend, so the origin you publish
  for the panel is also where a pool connects. A reverse proxy in front of it must pass WebSocket upgrades on
  `/ws/pools` and keep its read timeout above the session's heartbeats ([requirements](requirements.md#network)).
- **A site's own certificate authority.** The pool trusts the certificate store of its image, as the .NET runtime reads
  it, and this page gives no recipe for adding a certificate to that store. When the panel is published over `https`
  with a certificate from the site's own CA, point `REEVE_POOL_URL` at the backend over `http` on the site's network.
- **Over `http` nothing is encrypted.** The pool token, which the pool sends on every dial, and the whole session
  cross the network in clear: the settings and the tokens of its bindings, the proxy's credentials and the plugin
  files. Whoever can read that network can connect as the pool whenever the pool itself is not connected, until the
  token is [rotated](#the-token-and-its-rotation).
- **The backend has to be reachable from the machine.** The Compose stack binds the backend's listener to loopback
  and the frontend's to `FRONTEND_BIND`, which is loopback by default, so a pool on another machine needs a listener
  bound to an address it can reach.
- **The image is a placeholder.** Put the image and tag the backend runs there: the pool runs exactly that build.
- **The token file** is kept as above, beside the Compose file. On another machine, keep it in a directory only the
  operator can read, with the file at mode 0644.
- **The settings are the overlay's.** The snippet carries the same entrypoint, init process, restart policy, stop
  timeout, read-only root, `tmpfs` and files volume, for the same reasons.

The snippet does not join the backend's project. Merged into it, the pool would sit on the stack's default network
beside the database, which the overlay avoids.

## Run it with the Helm chart

The dialog's Helm values and the chart's `pools` list give each pool a Deployment of one replica that runs the
backend's image and tag, with no service account token, a shared process namespace in place of an init process, and
30 seconds to end its plugins. The chart does not
declare the pool to the backend: create it in the panel or in `Managed:Pools` first. The settings, the pod's readiness,
the refusals at render time are in [the chart's extra plugin pools](helm-values.md#extra-plugin-pools), and the hops a
network policy of your own has to keep are in [Network policy](deployment.md#network-policy). The pool
dials the backend Service inside the cluster.

## Settings of the pool

The pool host reads them once at start. A setting that is wrong or missing ends the process with exit code 2 and a text
on its standard error that names the variable and never the token. Every log line the pool writes starts with a UTC
time. A dial that is not answered within its deadline is a failed attempt and is retried with the others ([the
dial](../architecture/plugins.md#what-the-pool-host-does-in-the-connect-mode)).

| Variable | Meaning |
|---|---|
| `REEVE_POOL_ID` | The pool's id, as created. `default` only for the default pool that connects, with `Plugins:Pools:Default:Launch` at `None` |
| `REEVE_POOL_URL` | The backend's absolute URL. The scheme is `http`, `https`, `ws` or `wss`; `http` and `https` are dialled as `ws` and `wss`, and the path of the URL is kept below the route `/ws/pools/<id>` |
| `REEVE_POOL_TOKEN` | The token; for `default` the value of `Plugins:Pools:Default:Token`. Set this or `REEVE_POOL_TOKEN_FILE`, never both |
| `REEVE_POOL_TOKEN_FILE` | A file that holds the token, read once, one trailing line break dropped. A missing or empty file is an error: the pool does not wait for a secret that is not mounted yet |
| `REEVE_POOL_FILES_DIR` | Required. A base directory: the pool keeps the plugin files it fetched in `reeve-pool-files/<pool id>` below it and empties only that directory at each start. It must be absolute, writable for the image's user and allow mapped executables (not `noexec`) |
| `REEVE_POOL_READY_FILE` | Optional, an absolute path, read by a pool that connects (the pool the backend launches ignores it). The pool deletes the file when it starts, writes it, empty, once the backend has accepted its handshake, and removes it when the session ends, however the session ends; a process that is killed leaves the file, and the next start deletes it before it dials. A file that cannot be written when a session is accepted ends the process with exit code 1. The file says that the handshake was accepted, not that the backend has published the pool's replica, and the backend never reads it. A plugin in the pool runs as the same user and could remove or create it. A path that is not absolute, or a file that cannot be deleted at the start (its directory has to exist), ends the process with exit code 2 and a line that names the variable |

Prefer the token file: a token in an environment variable is visible to `docker inspect` and in the Compose
configuration. The file keeps it out of both; a plugin in the pool can read either, since it runs in the same process.

## The token and its rotation

A token is `rpt_` and 43 characters of the URL-safe base64 alphabet, which 32 random bytes give. The panel makes it;
you make one yourself only for [`Managed:Pools`](#declaring-pools-in-managed-configuration):

```bash
printf 'rpt_%s\n' "$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')"
```

The backend stores only a hash of a token, so nothing shows it again.

Choosing New token in the panel rotates it. The backend replaces the hash, ends the pool's live session and sends the
pool a shutdown request that says "its token was rotated". The pool ends with exit code 0, the container's restart
policy starts it again, and it dials with the token it still holds, is refused with 401 and retries until its container
is given the new token. Update the token file or secret and restart the container. A rotation or a deletion that lands
after the pool's handshake was accepted and before the backend published its session sends no shutdown request, and the
pool ends with exit code 4 instead; the effect is the same.

Creating a pool, rotating its token and deleting it are configuration writes: the answer comes once every running
backend has applied them. When that wait runs out the answer is `202 write_unconfirmed`. The change is made. A create or a
rotation answered so shows no token: rotate the pool's token to get one. How a write that was not confirmed
behaves is described in [how configuration reaches every replica](running-multiple-replicas.md#how-configuration-reaches-every-replica).

The backend frees the pool's leases and bindings, and restarts its instances, one grace after the session ends (30
seconds with the default heartbeat, see
[the grace](../architecture/plugins.md#one-session-per-pool-the-slot-and-the-grace)), because it cannot kill a pool and
has to wait until the pool's copies are gone. The heartbeat is `Plugins:Pools:HeartbeatSeconds` of the backend, [one setting for every
pool](configuration.md#plugin-pools).

## Exit codes

Only the container's runtime reads them, and the restart policy must restart on every code.

| Code | Meaning |
|---|---|
| 0 | A stop signal, or a shutdown the backend asked for (a rotation, a deletion or the backend's own stop). The pool logs one line that says which |
| 1 | The pool failed with an unexpected error |
| 2 | A setting is wrong or missing, or the files directory cannot be prepared |
| 4 | A session that was accepted ended otherwise: the socket broke, no frame arrived for three heartbeats, or the protocol was violated |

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
  attempt back. The Warning is written each time a source passes its limit, and not for the refusals that follow, so a
  pool that retries in a loop does not write one line per attempt. The address counted is the one the forwarded header
  names when the peer is inside `ForwardedHeaders:TrustedNetworks`, and with that list empty every private range is
  trusted. A caller inside a trusted network, a pool among them, can therefore name the address that the handshake
  limit and the sign-in lockout count. The list is the operator's setting
  ([forwarded headers](configuration.md#forwarded-headers-and-the-counted-client-address)), and how the networks
  around the deployment are separated is the operator's matter. Pools behind a NAT, or behind a second proxy that is
  not counted, share one counted address.
- **One session per pool.** A second process that presents the same pool's token is refused with
  `pool_already_connected` while the first holds its session, and until the grace of a session that ended has passed.
  Every backend also takes a host slot in its database for each pool that connects, so a session needs the database to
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

An uninstall of a type, or the removal of the last instance of a type that does not stay installed, returns the type
to `default`, so after installing it again the move is repeated. A row that an uninstall left behind, which keeps its
pool from being deleted, is removed by moving the type to `default`; the type need not be installed for that.

A type's card on the Available plugins tab shows a chip with its pool when that is not `default`, which leads to the
tab.

The request is refused before anything changes in these cases, each with a code and a text the dialog shows:
`pool_not_connected` (the pool has no live session: start it, or try again when the pool the backend launches runs),
`pool_in_grace` (the pool the type is assigned to lost its session less than one grace ago, 30 seconds with the
default heartbeat: try again then),
`not_pool_host` (on a clustered backend, no replica hosts the pool or its host is not known now: a request that reaches
a replica that does not host the pool is forwarded to the one that does and answered by it; the text names the host
when one is named but cannot be reached from this replica),
`type_not_offered`, `type_not_pooled`, `pool_unknown`, `egress_proxy_not_configured` (a type that uses network egress,
below), `verification_refused`, `pool_not_answering`, `assignment_changed` (another request changed the type at the same
moment: read the tab and try again), `feature_managed`, `capability_switched_off`, and `plugin_files_unreadable` when the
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
(not running, or not connected), in which case the reason says so and the move completes at the first repeat after the
pool is published. The reason lives in the memory of the backend, so after a restart it is empty until the next attempt.

A start that fails in the new pool, after the old copy stopped, leaves the instance stopped: its health carries the
failure's text, the list shows no running pool and no move refusal, and it stays down until the cause is removed.

During a move a block, an alert delivery and a flow call in flight in the old pool are cut: a block fails with the
retryable `plugin-pool-lost`, an alert is dropped and a flow call is answered `Retry`. A flow is not moved with its
type: when the host of its pool is no longer the process that owns the flow, the flow's next step ends it with an error
that says to start it again, and where no host is known the step answers `Retry` with the text of the refusal.

## Network egress of a pool

A plugin that holds `http.outbound` reaches the network through the backend's SOCKS5 proxy, where its grant applies. A
pool that connects from outside is told the proxy's address by the backend, so the backend needs the section
`Plugins:Pools:EgressProxy` (`ListenAddress`, `Port`, `AdvertisedHost`, all three or none;
[configuration](configuration.md#the-default-pool-process)). It is ordinary configuration, not a managed feature.

- Without the section, a start of such a type in such a pool, the assignment of the type to the pool and a reload of
  its instance are refused with `egress_proxy_not_configured`. A type that `Managed:Pools` declares is written without
  that check, and its starts fail with the code until you set the section and restart the backend. An update of such
  a type whose reload is refused for the missing section leaves the instance on its previous version, and the install
  reports no restart remedy and no badge.
- A clustered host refuses the section at start, because it offers no egress proxy address to a pool that connects
  (a type that holds `http.outbound` therefore cannot run in such a pool on a clustered host), and in safe mode the
  listener is not started.
- The port is published on no host interface. In the Compose overlay the pool is on an internal network of its own and
  the stack's services can reach the port as well, so only the per-binding password admits a dial. In the chart the
  port is on the backend Service, open to every pod that reaches that Service, because the chart creates no network
  policy; one of your own can admit the pool pods only (see [Network policy](deployment.md#network-policy)).
- **The hop between the pool and the proxy is not encrypted.** Besides the binding's credentials, every destination
  host name and port and the whole request and answer of a plain-HTTP target cross it in clear. TLS on
  `REEVE_POOL_URL` does not cover this port. Keeping that network private is the operator's: the overlay's internal
  network and a network policy of your own are what do it (known limitation [a plugin reaches the network through the proxy
  only by its vended client][proxy-limit]).
- **Whose network a plugin's calls use.** The backend resolves the name and dials the target, so DNS, reach and source
  address are the backend's. Placing a pool beside a device gains nothing for calls made through the proxy.
- **Another machine of the site.** The section names one address for every pool that connects from outside. The overlay
  sets it to the backend on the pools' network, and the chart adds the port to the backend Service, which is inside the
  cluster, so a pool on another machine cannot reach either. For a type with network egress in such a pool, set the
  three keys on the backend yourself to a listen address and an advertised host that machine reaches, and open the port
  to the pools' network only, then restart the backend. A pool in the stack and one on another machine that both need
  the proxy have to share one address both can reach.
- **Where the proxy's two Warnings are read.** A request that failed because the pool could not reach the proxy ("the
  egress proxy <host>:<port> cannot be reached") and a connect that timed out ("timed out: the egress proxy ... or the
  target did not answer") are written by the pool host, forwarded to the backend and logged there under the binding's
  category, at the level the instance's minimum log level admits. Read them in the backend's log, not in the pool's own;
  a plugin whose own request timeout is not longer than the connect timeout leaves no timeout line
  ([what the log holds][egress-log]).
- A connect timeout through the proxy reaches the plugin as an `OperationCanceledException` with an inner
  `TimeoutException`, not as an `HttpRequestException`, in every pool; only a pool that connects from outside logs it.

## What "not connected" means

A pool is connected while the backend holds its live session. It is not connected before its first session after the
backend started, and from the moment its session ends.

- **Health.** An instance of a type assigned to the pool reads `Faulted` with the cause `Pool` and "The pool '<id>'
  that runs this plugin is not connected.", followed by "Its last session ended at <time>." or "It has not connected
  since the backend started." For a pool that connects to a clustered backend the text is "The pool '<id>' that runs this
  plugin is not connected. No replica hosts it now." The system status lists it with a link to the Pools tab. The
  first-dial window below applies to the health cause as it does to the alert.
- **The alert.** `plugin.pool_not_connected` is raised for a pool the backend launches, or for a pool that connects to
  a backend that is not clustered, while at least one of its instances waits for it, meaning the instance's start failed
  because it found no pool. It names the pool, the replicas that report it away, the time it was last available and the
  number of waiting instances. Those instances raise no `plugin.load_fault` of their own, and an instance with another
  fault keeps its own alert. A pool nothing waits for raises nothing, so a pool just created or an idle one that fell
  away is silent. On a clustered backend the alert for a pool that connects does not wait for an instance: it is raised
  for every such pool whose [required process count](#a-pools-required-process-count) is 1, while no replica reports
  hosting the pool and the first-dial window has passed, and it says "any replica" ([how a clustered host fills the
  alert](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert)). The check runs every
  30 seconds and clears at the first pass after the pool is back (it connects, or a pool the backend launches runs
  again); while a pool the backend launches crash-loops, the alert can clear and return
  ([why](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert)), and `PluginPoolRestarting` is the
  steady signal. After a start of the backend, neither the alert nor the health cause names a pool that has not been
  published since until its grace has passed. The grace of a pool that connects is the first-dial window: 50 seconds
  from the moment the backend has started (on a clustered backend, from the later of that moment on the replica that
  reads and the creation of the pool's row), which is the longest redial interval of a pool (30 seconds) plus a dial and a
  handshake of at most 10 seconds each. The grace of a pool the backend launches is the 20 seconds its start waits for
  it. A pool that comes up or redials within its grace raises nothing, and one that was published and lost is named at
  once. After a type is moved, an instance whose fault names the pool it left is in neither list until its next start
  attempt, which is up to one recovery sweep (`Plugins:InstanceSweepInterval`, 60 seconds by default).
- **The start.** A start for a pool that connects and is not connected does not wait: it fails at once with
  `pool_not_running` and the text "The plugin type '<type>' cannot start while the pool '<pool>' is not connected
  (pool_not_running).", and the instance starts when the pool connects or at the first sweep after. The start for a pool
  the backend launches waits up to 20 seconds and keeps its text ("... is not running ..."). For either pool the backend
  logs one Information line per stretch, "Plugin instance <id> (<type>) waits for the pool <pool>, which is not
  running." or "... not connected.". Whatever pass met the absent pool (the start pass after a boot, the restart after a
  lost session or the sweep) writes that one line and no Warning for the start, and the repeats of the stretch are
  Debug; the instance's fault list records one occurrence for the stretch and not one per sweep.
- **Triggers, blocks and alerts.** A trigger and a block of a type in a pool that connects from outside do not wait
  for it, because such a pool is away until its container runs again. The triggers of the types of a pool that is not
  running or not connected are not armed until it is back: the trigger sync logs one Information line per trigger for
  the stretch and no Error, `automation.trigger_unarmed` (for a pool that connects from outside,
  `automation.pooled_trigger_unarmed`) keeps its own bound (30 seconds and two passes), and the triggers arm, at the
  replica that holds the pool's session, when the pool connects or runs again
  ([triggers](../reference/automation-and-workflows.md#re-arming-and-bounded-starts)). A workflow block of a type in a
  pool that connects from outside fails at once with `plugin-pool-lost`, retryable, and the workflow's retry rule
  applies. An alert for a subscriber of such a type waits up to 30 seconds for the pool and is dropped, so the only
  notifier of a site does not belong in the pool whose absence it must announce. A flow step answers `Retry` or fails at
  once.
- **A request.** The assignment of a type to a pool that is not connected is refused with `pool_not_connected`. The
  verification of a type, which a start or a use makes, fails with `pool_not_running` and a text that names the pool.
- **A pool the backend launches.** For the default pool the backend launches, which the supervisor launches again
  within seconds, the box shows the cause `Pool` on an instance that found the pool away when it started, and the pool's
  alert names the pool as it names any pool. An instance whose own call was running when the pool ended is a fault of
  its own ([which instances the pool's alert
  counts](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert)), and the rule
  `PluginPoolRestarting` reads the restart counter and names a crash loop. The health text, the log line and the refusal
  of an assignment say "not running" for it, and the Pools tab says "Running" and "Not running", where a pool that
  connects says "Connected" and "Not connected". The default pool with `Launch` at `None`, which is the chart's
  sidecar and the Compose service, is a pool that connects and follows the rules above.

## Declaring pools in managed configuration

`Managed:Pools` declares the pools, their tokens and the types each runs, and the panel and the API stop writing them.
The section, its fields and what a declaration does to the database are in
[managed configuration](managed-configuration.md#plugin-pools). In short:

- The declaration is the whole wanted state, applied once when the backend starts. A pool that is not declared is
  removed with its assignments, so an operator who adds the section with fewer pools than the database holds loses the
  others. A change to the section while the backend runs applies at the next restart and raises
  `configuration.pending`; that report exists only for a change in a file of the managed directory
  (`Managed:Directory`), since a declaration in the container's environment changes only by recreating the container,
  which applies it.
- A declared type is written without the checks of the assignment request: also for a pool that is not connected,
  for a type this host does not offer and, for a type with network egress, without `Plugins:Pools:EgressProxy`, whose
  starts then fail with `egress_proxy_not_configured` until you set the section and restart the backend.
- A type uninstalled and installed again without a restart of the backend runs in the default pool until the restart.
- A clustered host applies a declaration as any other host does.
- The section can come from environment variables, with the token from a file in a Compose stack. The backend then
  needs the secret file mounted:

  ```yaml
  services:
    backend:
      secrets: [edge_pool_token]
      environment:
        Managed__Pools__Pools__0__Id: edge
        Managed__Pools__Pools__0__Token_FILE: /run/secrets/edge_pool_token
        Managed__Pools__Pools__0__Types__0: example.plugin
  secrets:
    edge_pool_token:
      file: ./secrets/edge-pool-token
  ```

  The pool's own container reads the same token from its own secret. Declare each list in one configuration source.

## Stops, upgrades and the way back

A stop of the backend sends every pool a shutdown request and ends its session, and the pool ends with exit code 0 and
starts again with its restart policy (for the chart's sidecar, the loop in its container). A pool dials again with a
growing delay until the backend answers, so it comes back after a backend restart without being touched.

The pool and the backend are always the same build. Upgrade the backend and every pool's image together, which the
chart's sidecar and the overlay's service do by running the backend's own image; a pool of another build is refused with
`build_mismatch` until it runs the backend's. The way back from this release is the backup taken before the upgrade,
which holds no pool and no assignment ([upgrading](upgrading.md#the-full-stop)).

## Reverse proxies

The frontend's nginx proxies `/ws/pools/` to the backend with the upgrade headers and the one-hour timeouts of
`/hubs/`. The chart's Ingress sends `/ws/pools` to the backend with the long timeouts; an install with its own
`ingress.hosts[].paths` adds that path itself ([upgrading][ingress-path]).

## A pool on a clustered backend

On a backend with `Coordination:Clustered` a pool that connects dials the backend's address and one replica admits it.
That replica hosts the pool, and each pool has one host at a time: the first replica to take the pool's host slot, in
the database, admits the session, and a second dial is refused with `pool_hosted_elsewhere` until the slot is free
([the session and the gateway's limits](#the-session-and-the-gateways-limits)). A pool that dials again after its
session ended may be admitted by another replica, which then is the host.

- **What runs where.** The plugin instances of a type that runs in a pool that connects start on the host of the pool
  only. A replica that is not the host skips the start without a fault, a back-off or an alert, and forwards what a
  person, an automation or another plugin does with the running instance to the host: device commands, a resync, a
  redescribe, a test notification, a plugin's HTTP endpoint, views, navigation, the list of actions and the start and the
  end of an action, diagnostics, onboarding and notification sinks, and a camera's snapshots, streams, media origin and plane
  ingest and the live WebRTC viewing of it, the start of a configuration, options, repair or action flow (the host of the
  pool owns the flow and every later step of it goes there; where no host is known the start answers `not_pool_host`,
  503, and a start the host took and did not answer gives 504 `FLOW_OWNER_NO_ANSWER`: the flow may have been started and
  holds one of your active flow slots until it expires, a repair flow ends by itself 15 minutes after its last use),
  a peer call from a plugin of any replica to a plugin instance of the pool
  (instances of a type the caller lists as peers are listed from every replica), and the reload of an instance by the REST
  route (the host runs the reload, writes its audit entries and answers with its own replica id; the reload dialogue then
  confirms from the fleet health that names that replica, whichever replica serves the page, and accepts only a report
  the host published after the reload ended, and shows the loaded and pending build of the host or says it cannot read
  them). A reload the sender stops waiting for after 90 seconds still finishes at the host; a proxy of your own in
  front of the backend has to allow at least 100 seconds on the reload route and on the assignment route
  (`PUT /api/plugins/pools/{id}/types/{pluginTypeId}`, forwarded to the host with the same 90 seconds), or the person
  sees the proxy's 504 while the host finishes. A proxy's 504 on the assignment carries no `errorCode` and the host may
  still write the assignment: read the pool list before you try again. The confirmation can take up to one status interval after the reload ends. The refresh of an OAuth
  token, which a replica other than the host's performs for the instance, reads the client's refresh context from the
  host. Each snapshot or stream request at another replica holds one of the host's 64 request slots for as long as the
  plugin takes to answer, up to 10 s, and each signal of a live viewer holds one of the
  viewer replica's. Still refused with `not_pool_host`, and a
  text that names the host replica, "which no replica hosts now" or "whose host is not known now", is what needs the pool's
  own session or the type rather than the instance: triggers. The assignment of a type, a workflow block of the
  type and an alert for its subscribers are sent to the host for you, and end the same way only where no host is known.
  Send the others to the host, or send the request again: another replica of the load balancer may be the host. A
  start that joins a start still pending on a replica that skips it is answered "not started" and waits for the next
  recovery sweep, at most 60 seconds. A type that runs in the pool the backend launches runs on every replica, and a
  plugin that is not a native one (a WASM or an in-process plugin) starts on every replica.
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
- **The default pool.** `Plugins:Pools:Default:Launch` has to be the same on every replica of the fleet, and is
  changed only once every replica runs the build that accepts it: with `None` the default pool is one pool that
  connects, hosted by one replica, and with `Child` every replica launches its own. Nothing detects replicas that
  disagree.
- **Network egress.** The egress proxy section is refused on a clustered host, so a type whose effective grant includes
  `http.outbound` cannot be assigned to a pool that connects, nor started in one, on a clustered backend: the assignment
  and the start are refused with `egress_proxy_not_configured`. The pool the backend
  launches serves such a type.
- **A pool's outage and its devices.** When the host loses the session of a pool, the instances of its types stop
  there, and the host records an outage for their devices (the sources go Offline); the next start of an instance at the
  replica that admits the pool lifts it, unless the host's queued outage record lands after the lift ([devices](../architecture/device-model.md#a-down-plugin-instance-holds-its-sources-offline)).

## A pool's required process count

A pool row has a required process count, 0 or 1 (1 by default). The default pool's count is
`Plugins:Pools:Default:RequiredProcesses`, in force while the default pool connects. The count is set when a pool is
created (`requiredProcesses` in the request, or `RequiredProcesses` of a `Managed:Pools` entry) and changed with
`PATCH api/plugins/pools/{id}` and the body `{ "requiredProcesses": 0 }`. 1 means that the pool's absence raises
the alert `plugin.pool_not_connected` on a clustered backend. 0 means that no alert is raised for a pool that is away,
for a pool that is meant to run only now and then. A count other than 0 or 1 is refused with
`pool_required_processes_invalid` (400). The change is an audited write of the pool's row and a declared pool refuses it
as `feature_managed`.

## Where to look when it does not work

[Troubleshooting](troubleshooting.md#a-pool-does-not-connect) lists the status the pool's log shows for each refusal of
its dial, each refusal of a pool or assignment request and each text of a pool's file refusals.

| Symptom | Cause | What to do |
|---|---|---|
| The devices of a pooled instance read Offline while the instance runs | The host of the pool lost the pool's session and queued an outage record for its devices. When another replica admitted the pool and started the instance before that record was written, the record lands after the start's lift | The next report of the plugin or the next start of the instance brings the devices back. Restart the instance to bring them back at once |

[clustered]: running-multiple-replicas.md#extra-plugin-pools
[not-get]: ../architecture/plugins.md#what-an-external-pool-does-not-get-from-the-backend
[proxy-limit]: ../architecture/security/known-limitations.md
[boot-exit]: ../architecture/plugins.md#a-clustered-host-and-its-pools
[egress-log]: ../architecture/security/network-egress.md#what-the-log-holds
[ingress-path]: upgrading.md#the-ingress-sends-the-pool-gateway-to-the-backend
