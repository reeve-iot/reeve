# Plugin pools

Plugins run apart from the backend, in a pool: a process that runs plugin code and that every backend replica talks to.
A plugin that crashes or runs out of memory does so in its pool, and the backend carries on. The code of a .NET
plugin runs in the pool's process; a native plugin, a Linux program, runs in [a process of its own beside
it](#native-plugins-in-a-pool).

A pool is a Reeve [application](../architecture/applications.md) of the built-in type `plugin-pool`. You deploy it in the
Pools tab, and Reeve runs it through its workload provider: Docker beside a Compose stack, Kubernetes for the Helm chart,
or Manual, where you apply what Reeve renders ([where Reeve runs a pool](#where-reeve-runs-a-pool)). Reeve generates the
pool's token, keeps it, gives it to the pool's workload and brings the pool to its own build after an upgrade. A plugin
that needs hardware of a machine asks for it as a [workload](../architecture/workloads.md).

A plugin type runs in the pool it is **placed** in, and only there. An install of a plugin type places it in the pool
the install names, or else in the pool that is the **default**; an update keeps the pool, and a pool that becomes the
default later moves nothing that is placed already. The default is a switch of one pool in the panel (exactly one pool
or none), and it is only the pool that new installs choose when they name none. A plugin type that is in no pool does
not run until you assign it in the panel ([a type that is in no pool](#a-type-that-is-in-no-pool)). [Plugin
trust](../architecture/security/plugin-trust.md) states what a plugin of a pool shares with the backend. A pool gives a
plugin type a process and a container limit of its own. How the connection works inside is in [the connection of a
pool](../architecture/plugins.md#the-connection-of-a-pool).

## What a pool is

- **Every backend replica is a client of it.** A pool is a cluster of its own, and each backend replica holds a client
  connection to its gateway, so any replica reaches the pool's instances directly and no replica hosts it. The pool shows
  as connected on a replica while that replica's client is connected
  ([what a multi-replica install does with a pool][multi]).
- **The backend's build.** The pool runs the image `ghcr.io/reeve-iot/reeve-plugin-pool` with the tag of the
  running Reeve version, which the release builds from the same source and Dockerfile as the backend's image. The
  backend connects to a pool replica of any build, so a rolling update can have two builds in one pool, and a pool that
  keeps another build for more than 10 minutes is named in an alert ([builds that meet in a
  pool](../architecture/plugins.md#builds-that-meet-in-a-pool)). `Workloads:ProductImages:Components:plugin-pool` names
  another reference, tag or digest ([workloads configuration](workloads-configuration.md)); point it only at an image
  built from the backend's own commit ([what the build identity covers](../architecture/plugins.md#the-build-identity)).
  After an upgrade Reeve updates every pool to the new image ([updating the pools](#updating-the-pools)).
- **The backend stays ready without it.** Nothing in the backend's readiness reads a pool, so a pool that is away leaves
  the replica ready. What shows is the instances' health, the alert `plugin.pool_not_connected` and the Pools tab
  ([what "not connected" means](#what-not-connected-means)).
- **The workload provider runs it.** The backend does not start the pool's process itself: it deploys the pool's
  workload, and the provider starts it, restarts it after every exit and tears it down when the pool is deleted. The
  container has its own memory limit and environment. It has no init process, so a child process a .NET plugin started
  and left behind is not reaped until the container restarts ([what a pool gets from its container][pool-container]).
- **It keeps its own copy of the plugin files.** The backend does not share its file system with the pool. It lists
  a plugin's build, and the pool fetches the files from a backend replica into its files directory and loads from that
  copy.
- **No plugin writes files beside its assembly.** This is a rule of the platform for every pool. A pool
  refuses a build whose copy holds a file that is not one of the build's own files, with the text in
  [a pool's file refusals](troubleshooting.md#a-pool-refuses-a-plugins-files). Use a release of the plugin that
  does not write there.
- **No pool is a security boundary between its types.** All the .NET types of one pool share its process, and a native
  type is separated from them against accidents only
  ([plugin trust](../architecture/security/plugin-trust.md#what-separates-a-native-plugin)).
- **A pool has one process or several.** A pool has a replica count from 1 to 20. Kubernetes and the `kubernetes` and
  `helm-values` artifacts of the Manual provider run that many processes, Docker and the Compose artifact run one
  ([a pool's replicas](#a-pools-replicas)). What can happen for a moment while a replica is replaced, such as an
  instance that briefly runs twice, is described in [pool
  replicas](../architecture/security/known-limitations.md#pool-replicas).

## Deploy a pool in the panel

Plugins need a pool to run in, so deploy one on a fresh install before you install the first plugin from a repository.
After a [quick start](deployment.md) Reeve finds its workload provider by itself, Docker or Kubernetes, and nothing has
to be set for it. Switch the menu to **Advanced** and open **Extensions > Plugins > Pools** (`/app/admin/plugin-pools`).
The tab needs the permission `integrations.view` or `integrations.manage`. Every change of a pool needs
`integrations.manage` and the capability `PluginInstall` as
well, and deploying a pool also needs the permission `workloads.approve` ([what a pool request
answers](../architecture/plugins.md#what-a-pool-request-answers)). While the capability is off, a leaked token cannot
be replaced from the panel. Commands and
parameter edits on a pool's workload ask `WorkloadOperations`, so a deployment that wants its pools untouched turns both
off. The tab lists every pool with whether it is
connected, since when, its replica count and how many replicas are active, the plugin types it holds with their
instances, and the state of its workload. [The pool's
alert](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert) says when its replicas cannot reach it.

1. Choose Deploy pool. The id is 1 to 63 characters of lowercase letters, digits and hyphens that begins and ends with a
   letter or digit, and the name is 1 to 100 characters. The id is what the pool presents when it connects. `default` is
   an id like any other.
2. Choose the pool's replica count ([a pool's replicas](#a-pools-replicas)) and its settings ([the pool's
   workload](#settings-of-the-pool)) and review what it needs. The review is the preview of the application type
   `plugin-pool`: the consent the workload needs, under the same rules as any workload. A pool that needs more than the
   baseline needs the `PrivilegedInstall` switch.
3. Deploy it. Reeve creates the pool's row with a new token, deploys its workload with that token, and the pool connects
   once the provider runs it. A deployment the backend refuses removes the row again, and the dialog shows the backend's
   text.
4. Make the pool the default. The default is the pool that a plugin install chooses when it names none, and there is at
   most one. Clear it, or make another pool the default, whenever you like: nothing that is placed moves.
5. Assign the types that are in no pool ([below](#a-type-that-is-in-no-pool)). Each type starts without a restart.

The first-run wizard offers the same steps when no pool exists. It suggests the id `main`, the name `Main` and one
replica, keeps the id, the replica count and the workload's settings under **Advanced settings**, and makes the pool the
default once it is deployed.

The same request is `POST /api/plugins/pools` with the `id`, the `name`, the `parameters`, the optional
`replicas` and `requiredProcesses`, and the `requirementsFingerprint` of the preview
`POST /api/applications/types/plugin-pool/preview`.
The generic application routes refuse to deploy or remove a pool: a pool is deployed and deleted only through the Pools
tab, which creates and deletes its row with its application. Starting and stopping a pool are the application's own
(Start and Stop on the pool's card, `PUT /api/applications/{id}/enabled`). Stop asks first and names the plugins that stop with the pool. A stopped pool is not connected, and its
types do not run.

Each pool's card has its workload's state, Start or Stop, the settings the pool runs with, Replicas, New token and
Delete. The settings form changes the pool's parameters, and the pool restarts with them. Replicas changes [the replica
count](#a-pools-replicas).

In the install dialog of a plugin a pool picker offers the pools with the default preselected; with no default
pool it has no selection and the install button waits for a choice. The update of a type that is placed shows its pool
read-only, and one of a type that is in no pool asks for the pool. With no pool,
installing or updating a plugin from a repository, by hand or automatically, is refused with `no_plugin_pool`, and
the marketplace and repository pages show the reason and offer no install or update; while the pool list cannot be
read they do the same. Uninstalling, the instances and the Pools tab keep working. With pools and no default, a plugin
install must name its pool and is refused with `install_pool_required` otherwise. A pool that still holds an installed plugin type cannot be deleted: move the types to another pool or
uninstall them first (`pool_has_types`). The default pool can be deleted, and then no pool is the default. Deleting a
pool revokes its token, erases what it stored and then tears down its workload, its files directory included, and
removes the row: the backend marks the pool's replicas as gone, drops its connections to them, deletes the list of the
pool's replicas and the state the pool saved from the [cluster store](deployment.md#the-cluster-store) (a pool created
again under the same id starts empty), and every other backend replica drops its connection and cached data when it
reads that the pool is gone. A delete refused as busy (another change or an update of the pool is running) touches
nothing. The whole delete has 53 s; when it does not finish, it answers `pool_delete_timed_out`, the pool stays without
a usable token, and a second delete carries on from where the first stopped.

A request the backend refuses (a repeated id, an id or name that does not fit, a pool that still holds types when you
delete it) shows the backend's text inside the dialog, which stays open.

**A pool Reeve did not deploy.** A pool row that has no application, which is every pool an installation created
before pools were applications, cannot connect: the gateway refuses its token, and a new token for it is refused with
`pool_not_deployed`. Its card says so. Deploy a pool, make it the default if the old one was, move the old pool's
types to it and delete the old row ([upgrading](upgrading.md#plugin-pools-are-reeve-applications)).

## The page of one pool

The name of a pool on the Pools tab opens its page (`/app/admin/plugin-pools/<id>`), which needs `integrations.view` or
`integrations.manage`; the open alerts, the logs and the actions need `integrations.manage`.
It shows the pool's open alerts, how many replicas are active of the configured count, the instances by state and the
build the replicas run, with a note when they run different builds. Each replica is listed with its host name, its
state, when it started, and under it the instances that run on it with their state, health and fault. An instance whose
start failed also shows how many starts have failed and when the next try is due; the count starts again after a
successful start, after a start by an operator and after a new configuration. A refused instance shows neither, because
it is not tried again by itself. A replica is `Active`, `Not responding` (still listed as active, but silent for longer
than the freshness bound), `Joining`, `Stopping` or `Gone`. A gone replica is listed only while the pool lists fewer
replicas than it is set to run, newest first, at most as many as are missing. Below the replicas the page lists the
instances placed on none of them and the types assigned to the pool that have no instance. The page also has the pool's
actions.

Under **Deployment** the page shows whether the pool's application runs, the state of its workload, the version, the
buttons that stop, start and configure it, and the reason and the message of the workload's state when there is one. Under
**Logs** it shows the log of that workload where the workload provider offers it, and otherwise says why not. **Follow
live** shows new lines as they come and resumes by itself after a lost connection; when it cannot, it turns off and says
so. **Previous container** puts the log of the previous container above the current one; without a previous container the
page says that the lines are the log of the current one. With more than one replica a **Replica** select chooses whose
log is shown, by host name. The first listed one is chosen at first, and the choice stays when the page reads the
replicas again. A replica that is gone or no longer listed is marked
`(gone)`. When the replicas cannot be read, the log comes from one of them only, and the page says so.

The page reads `GET api/plugins/pools/{id}/details` and reads it again every 10 seconds. The answer is the pool as the
list gives it, the replicas, each identified by a key that says nothing about its address, and the instances. It is
partial when a part cannot be read, and the page says which:

- the list of the pool's running replicas cannot be read: no replica is listed, and no instance is shown on one,
- the pool is not connected to the backend replica that answers, or does not answer within 5 seconds: the states of the
  instances, their placement or both are absent. A replica that joins or leaves the pool can cause this for a moment.

An unknown pool is refused with `pool_unknown` (404).

## A type that is in no pool

A plugin type has a pool only when a row says so: the install writes it, and so does an assignment in the panel. A type
that has no row, which is every development build that was never assigned and any type installed before
placement existed, is **not in a pool** and does not run. Its instances show the health `Faulted` with the text "The
plugin type '<type>' is not assigned to a pool, so it does not run. Assign it to a pool in Extensions > Plugins > Pools
(plugin_type_unplaced)", and the start of the backend logs one Warning that names every such type. Nothing starts a
retry that you would have to wait for: assign the type in the Pools tab ("Not assigned to a pool"), and every
replica starts its instances as soon as it applies the assignment, without a restart.

A development build keeps its pool when its last instance is deleted; only an uninstall removes the row.

## Where Reeve runs a pool

A pool runs where the effective workload provider runs workloads, and the provider's gateway URL is the address the
pool dials (`bootstrap:backendBaseUrl`, [the gateway URLs](workloads-configuration.md#the-gateway-urls)). The URL has to be
reachable from where the pool's container runs.

### The pool of the Compose stack

A Compose stack runs pools through the Docker workload provider, which needs the overlay
`docker-compose.docker-workloads.yml` ([the Docker socket](deployment.md#the-docker-socket)). The overlay mounts the
Docker socket, joins the backend to the network `reeve-workloads` under the alias `reeve-backend`, and advertises the
backend's egress proxy there as `reeve-backend` ([network egress](#network-egress-of-a-pool)). The provider needs no
settings: a blank network is `reeve-workloads`, and a blank gateway URL is `ws://reeve-backend:8080` for a pool. The pool's container is on `reeve-workloads` and not on the stack's default network, so it reaches the
backend and its egress proxy and not the database.

Only the backend that mounts the Docker socket drives the Docker provider ([running multiple
replicas](running-multiple-replicas.md#the-docker-workload-provider)), and the replicas of `docker-compose.multi.yml` mount none, so a stack with it deploys
its pools with the Manual provider ([below](#with-the-manual-provider)) or moves to Kubernetes. A pool of such a stack
dials the balancer, `http://balancer:8080`, and each backend advertises its own egress proxy address (`backend`,
`backend2`, `backend3`) on the stack's default network.

### On Kubernetes

The provider needs `workloads.kubernetes.enabled: true` in the chart's values and no settings in the panel. The Helm chart
runs no pool of its own and refuses a `pools` value ([the chart's plugin pools](helm-values.md#plugin-pools)). Reeve deploys each pool through the Kubernetes workload provider into the
workloads namespace. The pool dials the provider's gateway URL, which is the backend Service inside the cluster, and
reaches the egress proxy of any backend pod at that pod's own address; a network policy of your own has to let pool pods
reach the backend Service and the backend pods' proxy port ([network policy](deployment.md#network-policy)).

### With the Manual provider

With the Manual provider Reeve renders the pool's workload, its token included, and you apply it on the machine that
runs it ([the Manual provider](../architecture/workloads.md)). Reeve neither starts nor restarts what it renders, so:

- Read the artifact with `POST /api/workloads/{id}/artifacts/reveal?format=env`, which needs `workloads.approve`. It
  holds every variable the pool reads, `REEVE_POOL_TOKEN` included. Apply it again after a new token, after an upgrade
  of Reeve (the artifact names the new build's image, and a pool of the old build keeps running beside the new one until it is applied)
  and after a change of the pool's settings.
  The workload's Deployment artifact panel renders it with "Reveal live token". A reveal hands out the pool's current
  token and issues none; rotating the workload token does not revoke it. A token that leaked stays valid until you
  give the pool a new token in the Pools tab.
- Run the container with a restart policy such as `--restart unless-stopped`. A pool ends when its token is revoked or it is
  stopped, and expects to be started again.
- Give the container a stop timeout longer than 25 s, for example `--stop-timeout 30`. Docker's default of 10 s cuts the
  stop short ([stopping a replica](#stopping-a-replica)). The `compose` artifact sets none, so add
  `stop_grace_period: 30s` to its service.

Point the provider's external gateway URL at an address
that machine reaches: the pool calls `/api/pool-cluster/` there, which the frontend's nginx proxies to the backend with the
rest of `/api/`. A container cannot reach a loopback address, and over `http` the pool's token crosses the network in
clear. The backend's replicas dial the pool's gateway port directly. For a type with network egress set the
egress proxy section on the backend to an address that machine reaches ([network egress](#network-egress-of-a-pool)).

**Several replicas.** The `kubernetes` and `helm-values` artifacts carry the pool's [replica
count](#a-pools-replicas), so applying one runs that many pods. The `env` and `compose` artifacts describe one
container. To run several containers yourself, start each from the same artifact, with the same token, and:

- set the pool's replica count to the number of containers you run, so that `plugin.pool_degraded` and the count of
  active replicas compare with the right number;
- give each container a files directory of its own. Two containers on one directory empty it under each other;
- give each container an address and ports that the backend and the other containers reach. Containers that publish
  their ports on one host publish them as different ones and set `REEVE_POOL_ADVERTISED_ADDRESS`,
  `REEVE_POOL_ADVERTISED_SILO_PORT` and `REEVE_POOL_ADVERTISED_GATEWAY_PORT` ([the pool's ports](#the-pools-ports));
- replace the containers one at a time for a new image or a change of the settings, and go on when `GET /healthz` of the
  new one answers 200, so that the instances always have a replica to move to. After a new token start all of them again
  ([the token and its rotation](#the-token-and-its-rotation)).

## Settings of the pool

The type `plugin-pool` declares one workload, `plugin-pool`, of kind service, with these settings. The parameters are
the ones the deploy dialog and the pool's settings form show.

| Setting | Value |
|---|---|
| Resources | requests 100m CPU and 256Mi memory, limits 2000m CPU and 1024Mi memory |
| Scratch `/var/lib/reeve`, medium `disk` | 2Gi. The pool keeps the plugin files it fetched below it, in a directory of its own for each replica that starts empty with the pod. It is on disk because a `tmpfs` is mounted `noexec`, and loading an assembly needs mapped executables |
| Scratch `/tmp`, medium `memory` | 1Gi |
| Health | `http`, `GET /healthz` on port 8081 as readiness probe only |
| `security.runAsUser`, `security.fsGroup` | 1654, the image's own user |
| `security.readOnlyRootFilesystem` | `true` |
| `python` | [The Python the pool installs](#python-plugins-in-a-pool): `none`, `recommended`, `latest`, `3.15`, `3.14`, `3.13` or `3.12` |
| `pythonSource` | The address of [a mirror for Python](#python-plugins-in-a-pool), empty for `github.com` |

Reeve gives the workload its environment. `REEVE_POOL_PYTHON` and `REEVE_POOL_PYTHON_SOURCE` come from parameters.

| Variable | Source |
|---|---|
| `REEVE_POOL_ID` | The pool's id, set by the host for the pool's workload |
| `REEVE_POOL_URL` | `bootstrap:backendBaseUrl`, the provider's gateway URL. The scheme is `http` or `https` |
| `REEVE_POOL_TOKEN` | The pool's token, the provisioned credential `pool-token`. The provider writes it when it applies the workload: Docker into the container's environment, Kubernetes into the instance Secret, which the pod reads it from. The value is outside the workload's spec hash. A revealed `env`, `compose` or `helm-values` artifact holds it, and the `kubernetes` artifact's secret one-liner creates the Secret with it |
| `REEVE_POOL_FILES_DIR` | `/var/lib/reeve`, the disk scratch directory |
| `REEVE_POOL_SILO_PORT` | `11111`, the port the replicas of the pool use to talk to each other. The workload exposes it |
| `REEVE_POOL_GATEWAY_PORT` | `30000`, the gateway port: the one the backend connects to. The workload exposes it |
| `REEVE_POOL_HEALTH_PORT` | `8081`, the port of the pool's health endpoint, which answers `GET /healthz` with 200 while the process is an active replica of the pool and 503 otherwise ([the health endpoint](#the-pools-health-endpoint)). The workload exposes it |
| `REEVE_POOL_PYTHON` | The parameter `python`. Without the variable the pool has no Python |
| `REEVE_POOL_PYTHON_SOURCE` | The parameter `pythonSource`, left out when it is empty |
| `XDG_CACHE_HOME` | `/tmp/.cache` |

The pool process also reads the optional `REEVE_POOL_ADVERTISED_ADDRESS`, with `REEVE_POOL_ADVERTISED_SILO_PORT` and
`REEVE_POOL_ADVERTISED_GATEWAY_PORT`, and `REEVE_POOL_NATIVE_MEMORY_LIMIT_MB`, the memory one native plugin may use as a
whole number of MiB, 512 by default and 0 for no limit; no workload sets them. The pool process reads them once
at start. A setting that is wrong or missing ends the process with exit code 2 and a text on its standard error that
names the variable and never the token. Every log line the pool writes starts with a UTC time. A call to the backend that is not
answered within its deadline is a failed attempt and is retried ([the
start](../architecture/plugins.md#what-the-pool-process-does-at-start)). The pool's own output is in its workload's log, not
in the backend's.

## Native plugins in a pool

A native plugin is a Linux program that the pool starts as a process of its own, one for each installed build that is in
use, for all instances of the type on that replica. How it is started and separated is in [a native plugin runs in a
process of its own](../architecture/plugins.md#a-native-plugin-runs-in-a-process-of-its-own). What an operator should
know:

- **The platform.** The plugin needs a build for the platform the backend runs on, `linux-x64` or `linux-arm64`, and the
  pools have to run on the same one. The version list of a plugin shows its platforms and says when none fits.
- **The kernel.** Run the pools on Linux 6.12 or later with Landlock turned on. An older kernel or one without it starts
  native plugins too. Without Landlock they can read the files, the environment and the token of the pool, and the pool's
  log says so in one Warning when the first native plugin starts.
- **The memory.** The process of a native plugin may allocate 512 MiB. The limit is per process and counts its data:
  processes the plugin starts have the same limit each, and shared memory and the files in its private directory are not
  counted. Everything counts toward the memory limit of the pool's container, 1024 MiB, together with the pool process.
  When that runs out, Docker lets the kernel end one process, a native plugin first, while Kubernetes may end the whole
  container with every plugin in it.
- **When it ends.** A crash ends the plugin's process and no other. Its instances read `Faulted` with "The plugin's
  process ended with exit code …" or "… was ended by the signal …" and the last lines it wrote to its standard error. The
  pool starts them again with growing delays ([starts that fail](#starts-that-fail)).
- **The log.** What the plugin logs and prints is in the pool's log. Printed lines start with the plugin type id, and more than
  20 in 10 seconds are left out and counted.
- **What it leaves behind.** The private directory of a process is deleted when it ends, and what an earlier run left when
  the pool starts. When that fails, the pool runs all the same and logs a Warning with the directory to delete.
- **The network.** Nothing limits the hosts and ports of its own sockets, the same as for a .NET plugin ([network egress
  of a pool](#network-egress-of-a-pool)).

A native plugin has no workloads: its publisher cannot ship a sidecar with it.

## Python plugins in a pool

A plugin written in Python is a native plugin that brings its code and its packages but no interpreter. It runs only in
a pool whose setting **Python** gives it a version it accepts. The setting is in the deploy dialog and in the pool's
settings form, and the pool restarts with it.

| Choice | The pool installs |
|---|---|
| Recommended | The newest patch of the version Reeve recommends, now 3.14. An update of Reeve can move it to a later version |
| Latest | The newest Python that is not a preview. It moves to a new version, such as 3.16, at the first start after its release |
| Python 3.15, 3.14, 3.13 or 3.12 | The newest patch of that version |

- **Which plugins fit.** A plugin names either the versions it runs on, which is usual when it brings compiled packages,
  or the earliest one. A plugin of the first kind needs a pool that stays on one of its versions, so it does not fit
  *Latest*.
- **Where the panel shows it.** The version list of a plugin says which Python each version runs on, and offers no install
  when no pool fits. The install dialog shows the Python of each pool, and a pool that does not fit cannot be chosen and
  says why; the default pool is preselected only when it fits. A pool's card shows its Python and a warning with what to
  do at each plugin that does not fit.
- **The installation.** Each time the pool starts it looks up the newest patch in the latest release of
  [python-build-standalone](https://github.com/astral-sh/python-build-standalone) and downloads it unless it has it already. A running pool does not change its Python. A firewall has to let the pool reach `github.com`
  and `release-assets.githubusercontent.com`. The pool compares the download with the SHA-256 in the list of the same
  release. This finds a damaged file; it does not protect against a release that is itself malicious. The download is
  about 30 MB and takes about 100 MB of `/var/lib/reeve`. Every replica does this for itself, and again in a new
  container or pod. The pool deletes every other version.
- **The wait.** The pool takes no instance before Python is there, for at most 90 seconds. A pool that has a Python then
  keeps it for this run. A pool without one starts and goes on installing; its Python plugins start within 5 minutes
  after that is done.
- **A mirror.** The setting **Python download address** is for a pool that does not reach GitHub: the address of a
  directory, over `http` or `https`, with `SHA256SUMS` and the archives it names, copied from a release of
  python-build-standalone. An address with a user name, a password, a query or a fragment is refused. The pool needs the
  file
  `cpython-<version>+<release>-<x86_64 or aarch64>-unknown-linux-gnu-install_only_stripped.tar.gz` and takes the newest
  one the directory lists for the chosen version. It then asks no other address.
- **Without internet access** a pool that already has a fitting Python in its container keeps it and logs a Warning. A
  pool without one logs the reason as an Error and runs all the same. Its other plugins are not affected. A Python plugin
  does not start and gives the reason, and each new start, at most 5 minutes later, tries the download again. Meanwhile
  an install, an update or a move of a Python plugin into the pool is refused with the same reason, and an automatic
  update is held with it.
- **A plugin in a pool without a fitting Python** does not start. Its instances say what to do, and start
  by themselves within 5 minutes after the pool has it. An automatic update to a version that does not fit is held; the
  plugin's page says what to change, and the update installs by itself once the pool fits.
- **The separation** is that of a native plugin. The process can read the pool's Python. With Landlock in
  the kernel it cannot change it; without Landlock it can, because it runs as the user of the pool.

## The pool's ports

Every pool process is one replica of its pool and listens on two ports, on every interface: the port the replicas of the
pool use to talk to each other (`REEVE_POOL_SILO_PORT`), and the gateway port, which the backend connects to
(`REEVE_POOL_GATEWAY_PORT`). It advertises the container's address (the first IPv4 address that is neither loopback nor
link-local) with those ports. Both ports speak TLS and require a certificate the backend issued for the pool's token:
the gateway port accepts the pool's own replicas and the backend, the other one only the pool's own replicas.

Whether everything reaches everything shows only once the pool connects, so make sure beforehand that:

- the replicas of one pool reach each other on both ports, and the backend reaches the gateway port of
  every replica. A container network, a Kubernetes namespace or a Compose network does this by itself; a firewall or
  network policy of your own has to let these two ports through;
- a pool that runs outside the network of the backend, with the Manual provider, sets `REEVE_POOL_ADVERTISED_ADDRESS` to
  the IP address the backend and the other replicas reach it at, written in full (a host name or `10.1` is refused), and
  `REEVE_POOL_ADVERTISED_SILO_PORT` and `REEVE_POOL_ADVERTISED_GATEWAY_PORT` when a port is published as another one.
  The listen ports stay the two variables above.

A host with no usable address and no `REEVE_POOL_ADVERTISED_ADDRESS` ends the pool at start with exit code 2 and a text
that names the variable. A pool process that cannot join its pool for another reason (the backend does not answer) logs
a Warning with the reason and tries again with a growing delay; the health endpoint answers 503
meanwhile. A pool process that the pool has declared dead joins again as a new replica, without a restart of the
process. A pool whose token was revoked ends with exit code 5 once, whichever call found out, and logs one Error line
that says so.

### What the backend does with a pool's gateways

Every replica of the backend holds one client per pool, built from the pool rows, never from a count
you set ([the pool clients](../architecture/plugins.md#the-backends-pool-clients)). The client reads the
addresses to connect to from the list of the pool's running replicas, connects with the backend's certificate and
accepts only a pool replica whose certificate carries the pool row's current token. A rotated token rebuilds the client
at once, and a pool that is started with the new token is reachable again without a restart of the backend. The
backend's certificate is valid for a year and a client is rebuilt with a new one 30 days before it ends. A pool whose
replica is replaced, such as a pool process restarted on the same address, is connected again within about 10 seconds of
the new replica becoming active, and its instances start on the new replica. The replica writes one Warning when a
pool's fault changes and one Information line when the pool connects again.

An instance belongs to no backend replica. Its calls go to a replica the pool can reach, always the same one while it is
there, and to another when it is not, so an instance keeps running when a backend replica stops, dies or is replaced,
and nothing is reloaded for it. A replica that stops tells the pools at once. What ends with a replica is listed under
[what an outage costs](#what-an-outage-costs).

A replica that cannot connect raises `plugin.pool_not_connected` for a pool whose [required process
count](#a-pools-required-process-count) is 1, two minutes after the fault began, so a pool that is starting or being
updated raises nothing. The text is written by the replica that sees the fault, one sentence per gateway and replica:

- "The gateway 10.0.0.7:30000 of pool 'garage' cannot be reached from replica reeve-1." The gateway belongs to a pool
  replica that is listed as running, and the backend replica could not open a connection to it. A gateway that one
  replica reaches and another does not names the second replica only; check the network between that replica and the
  address.
- "Replica reeve-0 refuses the certificate of a silo of pool 'garage': StaleToken ..." The text calls a replica of the
  pool a silo. That replica still runs on a token that was rotated out. With `Expired` in its place, its certificate has
  expired. In both cases restart the pool so it fetches a new certificate.
- "Replica reeve-0 refuses the certificate of a silo of pool 'garage': NotIssuedByTheCa ..." The pool replica's
  certificate was issued by a pool certificate authority the backend no longer holds: its row in
  `integration.integration_settings` (`poolCluster`, `ca`) was deleted or the database was restored from a backup older
  than it, and the backend made a new one when it started. Restart the pool so it fetches a certificate of the current
  authority.
- "Replica reeve-0 finds no active gateway of pool 'garage'." No replica of the pool is listed as active.
- "Pool 'garage' runs build X beside this replica's build Y for more than 10 minutes (replica reeve-0)." A replica of
  the pool has run another build than the backend replica for that long, and the backend replica still serves the pool
  ([a build mismatch is not a loss](#what-not-connected-means)). Finish the rollout so that the pool's workload runs the
  new image, or remove the replica of the old build ([updating the pools](#updating-the-pools)). The alert clears when
  no active pool replica of another build is left.
- "Replica reeve-0 cannot read the membership of pool 'garage': ..." The database that holds the list of the pool's
  running replicas does not answer.
- "Replica reeve-0 could not create the client of pool 'garage': ..." The certificate authority could not issue the
  backend's certificate; the replica tries again every 30 seconds.

The alert clears at the first pass after every replica reports the pool without a fault.

## Updating the pools

A pool should run the backend's build. Its image follows the backend on its own: the default of the product image
`plugin-pool` is tagged with the running Reeve version, and the tag is computed again at every reconcile, so after an
upgrade every pool's workload moves to the new image without an update. An override in
`Workloads:ProductImages:Components:plugin-pool` is yours to move with the backend; a pool of another build is still served,
but calls between the two builds may fail, and an alert names it after 10 minutes. A pool on the Manual provider moves when you apply its artifact again
([with the Manual provider](#with-the-manual-provider)).

An update is needed only when the built-in manifest of `plugin-pool` changes between builds. Reeve then updates the
pools together, as one cohort of the type `plugin-pool`: the workloads keep one installed version for the type, so one
pool is never updated apart from the others.

- **On its own.** The [plugin upkeep](../reference/plugin-installs.md#the-plugin-upkeep) looks every minute, on one replica.
  When the active replicas run one build, the pools lag the manifest, no
  update of them runs, every pool is started, its consent is in order and it has a requirements fingerprint, and the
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
the workload's credential is refused with a text that says to give the pool a new token in Extensions > Plugins > Pools.

Choosing New token in the panel rotates it. The backend stores the new hash and copy, and the old token stops working:
the pool's next call to the cluster store is refused with 401 and the pool exits with code 5, and every backend replica
refuses the certificate of a pool replica that still runs on the old token. A backend replica that has not loaded the
change yet still lets the old token read the pool's list of replicas and write an alive time, nothing else. Reeve then
restarts the pool's workload, so the provider creates it again with the new token, and the pool starts with it. A
stopped pool gets the new token when it is started. A pool on the Manual provider connects again once you apply its
artifact again ([with the Manual provider](#with-the-manual-provider)). While the pools are being updated a new token
is refused with `Busy`; give it once the update ends. When an update begins between the new token and the restart,
the pool keeps the new token but is not restarted, and the answer is `Busy` with a text that says so: give it a new
token again once the update ends.

A rotation is not a rolling update, whatever the pool's replica count: a replica on the old token and one on the new
token refuse each other's certificate, so no instance moves between them. The pool is away until a replica runs on the
new token, and the instances that were running start there without the drain of their last run. An old replica ends at its next call to
the backend, which each replica makes at least about once a minute.

Deploying a pool, rotating its token and deleting it are configuration writes: the answer does not wait for the other
backend replicas, which follow within moments ([how configuration reaches every
replica](running-multiple-replicas.md#how-configuration-reaches-every-replica)).

## Exit codes

The workload provider restarts the pool after every exit.

| Code | Meaning |
|---|---|
| 0 | A stop signal. The pool logs one line that says so |
| 1 | The pool failed with an unexpected error |
| 2 | A setting is wrong or missing, or the files directory cannot be prepared |
| 5 | The backend answered 401 to a call of the pool's cluster store: the pool's token was revoked or rotated, or the pool was deleted |

A pool whose backend does not answer does not exit; it logs one Warning per failed call with its reason and waits, with a growing delay
that tops out at 30 seconds.

## The cluster store's limits

- **The attempt limit.** The pool cluster endpoints count the attempts of each source address in a window of its own, with
  the two settings the workload gateway uses (`Workloads:Gateway:HandshakeRateLimitPermits`, 20, and
  `HandshakeRateLimitWindowSeconds`, 60; [workloads configuration](workloads-configuration.md#the-workload-gateway)).
  An attempt past the limit is answered 429 before its credential is read. Only
  a call whose token is refused keeps its attempt, and every other call, a failed lookup included, gives it back. Behind a reverse proxy that is not in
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

## Moving a type to a pool

The Pools tab lists the types of each pool, and each type's row has a Move button. Choose the target pool and confirm:
the backend assigns the type, the old pool stops its instances, and the new pool starts each one when the old copy has
ended. An instance starts there in the **installed** version of the type, with a fresh start and no state of its own
from the old pool.

A type keeps the pool it was placed in. The default only places a new install that names no pool, so making another
pool the default moves nothing, and an update of a placed type writes nothing. A type that is in no pool is assigned the
same way ([above](#a-type-that-is-in-no-pool)); its instances start without a restart. An uninstall of a type removes its
row, so installing it again places it anew; deleting the last instance of a type removes nothing. A row that an uninstall
or a declaration left behind for a type that is not installed goes with the pool when you delete the pool.

A type's card on the Available plugins tab shows a chip with its pool, which leads to the tab, and a warning chip when a
plugin type is in no pool.

The request is refused before anything changes in these cases, each with a code and a text the dialog shows:
`pool_not_connected` (the pool has no connected client on this replica: start it, or wait until its workload runs),
`type_not_offered`, `type_not_pooled`, `pool_unknown`, `egress_proxy_not_configured` (a type that uses network egress,
below), `pool_python_unfit` (a plugin in Python that does not run on the pool's), `verification_refused`, `pool_not_answering`, `assignment_changed` (another request changed the type at the same
moment: read the tab and try again), `capability_switched_off`, and `plugin_files_unreadable` when the
backend cannot list the type's files. [What each means and what the backend
does](../architecture/plugins.md#a-move-reports) is in the architecture; [what to
do](troubleshooting.md#a-pool-or-assignment-refusal) is in troubleshooting.

**A pending move.** An instance that still runs in the pool its type left shows "Runs in <pool>" under its type. The new
pool is not sent the instance while the old one still shows it as starting, running or stopping, or does not know
whether it stopped, because two copies would share a device. It starts as soon as the old pool is free of it or is lost
everywhere. An instance whose old copy never stops stays out of the new pool: stop or restart the old pool.

A start that fails in the new pool leaves the instance down: its health carries the failure's text, the list shows no
running pool, and the pool tries again ([starts that fail](#starts-that-fail)).

During a move a block and a flow call in flight in the old pool are not cut: they finish in the old pool, and the next
block or flow call goes to the new one. An alert delivery in flight finishes in the old pool,
and the subscriber's next ensure or alert opens its scope in the new one. A flow is not moved with its
type: the flow's next step finds no scope of it in the new pool and ends the flow with an error
that says to start it again, and a step for a pool this replica has no client for answers `Retry` with the text of the refusal.

**How the build is verified.** The replica that serves the request asks the pool's supervisor to describe the type, and the
pool fetches the build's files from that replica, which is the one the verdict is about. A replica that is not registered
with the pool within 10 seconds cannot be fetched from, and the request is refused with `pool_not_answering`.

## Network egress of a pool

A plugin that holds `http.outbound` reaches the network through the backend's SOCKS5 proxy, where its grant applies. A
pool is told the proxy's address by the backend, so the backend needs the section
`Plugins:Pools:EgressProxy` (`ListenAddress`, `Port`, `AdvertisedHost`, all three or none;
[configuration](configuration.md#the-pool-processes)). It is ordinary configuration, not a managed feature.

- Without the section, a start of such a type in such a pool, the assignment of the type to the pool and a reload of
  its instance are refused with `egress_proxy_not_configured`. An update of such
  a type whose reload is refused for the missing section leaves the instance on its previous version, and the install
  reports no restart remedy and no badge.
- A multi-replica host takes the section like any other. Each backend advertises its own address, and a pool is told the
  address of a replica's listener it can reach.
- The port is published on no host interface. In the Compose stack the services of the stack's default network, and
  with `docker-compose.docker-workloads.yml` every workload on `reeve-workloads`, can reach the port, so only the
  per-binding password admits a dial. In the chart the proxy listens on every address of the backend pod, which is
  reachable at the pod's address from every pod that can reach it, because the chart creates no network policy; it is not
  on the backend Service. One of your own can admit the pool pods only (see [Network policy](deployment.md#network-policy)).
- **The hop between the pool and the proxy is not encrypted.** Besides the binding's credentials, every destination host
  name and port and the whole request and answer of a plain-HTTP target cross it in clear. TLS on the gateway URL does
  not cover this port. Keeping that network private is the operator's: a network of your own and a network policy are
  what do it ([the egress proxy and a plugin's own sockets][proxy-limit]).
- **Whose network a plugin's calls use.** The backend resolves the name and dials the target, so DNS, reach and source
  address are the backend's. Placing a pool beside a device gains nothing for calls made through the proxy.
- **A pool that the Manual provider runs elsewhere.** The address a pool is told is the advertised host of its host
  replica. The Compose files set it to a name only the stack's networks resolve, so a pool on another machine cannot
  reach it. For a type with network egress in such a pool, set the three keys on the backend yourself to a listen
  address and an advertised host that machine reaches, and open the port to the pools' network only, then restart the
  backend. Pools that need the proxy have to share one address all of them can reach.
- **Where the proxy's two Warnings are read.** A request that failed because the pool could not reach the proxy ("the
  egress proxy <host>:<port> cannot be reached") and a connect that timed out ("timed out: the egress proxy ... or the
  target did not answer") are written by the pool process to its own output under the binding's
  category, at the level the instance's minimum log level admits. Read them in the pool's log, not in the backend's;
  a plugin whose own request timeout is not longer than the connect timeout leaves no timeout line
  ([what the log holds][egress-log]).
- A connect timeout through the proxy reaches the plugin as an `OperationCanceledException` with an inner
  `TimeoutException`, not as an `HttpRequestException`, in every pool, and the pool logs it.

## What "not connected" means

A pool is connected, for a backend replica, while that replica's client of the pool holds a connection to the gateway
port of any replica of the pool, whatever its build. It is not connected before the client's first connection after the
backend started, and from the moment the client loses it.

- **Health.** An instance of a type assigned to the pool reads `Faulted` with the cause `Pool` and "The pool '<id>'
  that runs this plugin is not connected." The system status lists it with a link to the Pools tab. On a multi-replica
  backend the cause is read from the replicas' reports: it holds while every serving replica reports a fault of its
  client of the pool, the same input as the alert's lost-everywhere mark. On one replica it holds while that replica's
  client is not connected.
- **The alert.** `plugin.pool_not_connected` is raised for every pool whose [required process
  count](#a-pools-required-process-count) is 1 while a replica's client of the pool has been faulted for two minutes
  (a refused certificate, a gateway that does not answer, no active gateway). It needs no waiting instance. It names the
  pool and the replicas that report the fault ([how the alert is
  filled](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert)). An instance whose start met the absent pool raises no
  `plugin.load_fault` of its own, and an instance with another fault keeps its own alert. The check runs every 30 seconds
  and clears at the first pass after the pool is back. For a pool you stopped, the text says that the pool is stopped
  instead of naming the replicas and their faults, and `plugin.pool_degraded` is not raised.
- **Devices of a running instance.** The proxies of a pool one replica cannot reach read Unknown with "pool unreachable"
  on that replica, and the instance stays recorded as running. The alert alone does not change the devices: the devices
  of the pool's instances read Offline only while the alert is marked as lost everywhere, which is the case when every serving
  replica reports a client fault for it older than the alert's wait. The replicas then record the instances as Faulted with "pool unreachable". An alert that
  names only some replicas (a gateway one replica cannot reach while another does) leaves the devices as they are. When
  the alert clears, or stops being lost everywhere, and the pool lists the instances as running, they and their devices
  come back.
- **A build mismatch is not a loss.** A pool that keeps a replica of another build than the backend replica's for more
  than 10 minutes raises the same alert with the text "Pool 'garage' runs build X beside this replica's build Y ...",
  and the client stays connected: the instances stay healthy, their devices stay as they are, the alert is never marked
  as lost everywhere, and nothing waits for the two minutes of a loss, because the 10 minutes have already passed when
  the fault appears. A pool whose required process count is 0 raises no alert for it; only the backend's log names it (a
  Warning when the mismatch has lasted 10 minutes, an Information line when the builds agree again). The 10 minutes are
  counted by the client of the pool on one replica, in memory, from the first time it saw the other build. They restart
  when the replica restarts and when the client is built again (a rotated pool token, a renewed backend certificate once
  a year, or a pool that is deleted and created again), and they restart whenever the pool shows no replica of another
  build.
- **The start.** The backend starts no instance of a pool that is not connected. When the pool connects, the backend sends
  it the set of instances to run, and the pool's supervisor starts them.
- **Blocks and alerts.** A block of a type in a pool does not wait for it, because a pool is away
  until its container runs again. A workflow block of a type in a
  pool fails at once with `plugin-pool-lost`, retryable, and the workflow's retry rule
  applies. An alert for a subscriber of such a type waits up to 30 seconds for the pool to connect and is dropped after that,
  and the subscriber is started again by the backend replica's next check, every 30 seconds, so the only notifier of a
  site does not belong in the pool whose absence it must announce. A flow step answers `Retry` or fails at once.
- **A delete.** Deleting an instance whose pool this replica has no client for answers 409 ("delete unfinished"), and a
  disable answers 503, unless the list of the pool's replicas, which the backend stores, shows no live one. A pool
  replica is live while it is listed as Active and has started or reported alive within the last 1.5 minutes. With no
  live replica nothing can be running, so the stop is accepted at once. After a backend restart, while the client is
  still connecting, a pool replica that keeps running its instances makes the delete wait: it succeeds once the pool is
  connected again, the pool replica has been silent for the 1.5 minutes, or the type has left the pool. A list that
  cannot be read counts as a live replica.
- **A request.** The assignment of a type to a pool that is not connected is refused with `pool_not_connected`. The
  verification of a type, which a start or a use makes, fails with `pool_not_running` and a text that names the pool.

## Stops, upgrades and the way back

A stop of a backend replica ends its clients of the pools and leaves the pools running, so a pool serves the other replicas meanwhile and the restarted replica connects again without the pool being touched. A stop of the Compose stack does not stop the pools, which the
Docker provider runs outside the stack's project: stop a pool with Stop on its card.

The pool and the backend are the same build once a rollout has finished. After an upgrade a pool of the old build runs beside the
new backend until the new build's reconcile has moved its workload to the new image, which needs no update; calls between
the two builds may fail meanwhile, and the pool is named in an alert when it takes more than 10 minutes
([updating the pools](#updating-the-pools)). Going back to an earlier
release is the backup taken before the upgrade ([upgrading](upgrading.md#the-full-stop)); the pools then run the image
that release recorded.

## After a restore of the application database

A pool follows the rows of the application database: the set of instances it is sent is read from them each time, so
after a restore the pool runs what the restored rows say. What must not survive a restore is the cluster store, which
still lists the replicas of the backend and the pools from before it.

After restoring the application database, empty the cluster store: drop the schema `cluster` of a database already at
1.6.0 or later (`DROP SCHEMA IF EXISTS cluster CASCADE;`, in the application database or in the database
`ConnectionStrings:ClusterStore` names), restart the backend, which creates the schema again and installs the store into
it at its start, and restart every pool. With the default layout and a restore by the restore script there is nothing to
drop: the dump leaves the schema out and the restore creates the database anew ([backup and
restore](backup-and-restore.md#restoring)). The pools need the restart because the list of running replicas is gone with
the schema: a pool replica that runs on is not listed again, only one that joins anew is. It cannot sign off either, so
it may stop only after 25 seconds, with a message that it did not finish its teardown; the next one starts normally. Nothing in
the cluster store needs a backup: the lists of running replicas, the supervisors' states and the instances' drain states
are rebuilt or lost at the cost of one drain.

## Reverse proxies

The pool calls `/api/pool-cluster/` on the backend, which the frontend's nginx and the chart's Ingress carry with the rest of
`/api`. The backend's replicas dial the pool's gateway port directly, so no reverse proxy sits in that path.

## A pool on a multi-replica backend

Every replica of the backend holds a client connection to every pool, and no replica hosts a pool.

- **What runs where.** The plugin instances of a type that runs in a pool are started, stopped and reloaded by the
  pool's supervisor inside the pool. One replica at a time computes the set of instances to run and sends it, whichever
  replica that is ([who drives the supervisor](../architecture/plugins.md#who-drives-the-supervisor)), and any replica
  reaches a running instance directly. Every replica holds a proxy for each running instance of a pool it is connected
  to, built from what the supervisor observed, and a call to the instance (a device command, a resync, a redescribe, a
  test notification, a plugin's HTTP endpoint, views, navigation, the list of actions, diagnostics, onboarding,
  notification sinks, the observation of a workload, a peer call, and a camera's snapshots, streams, media origin and
  plane ingest) goes from the replica that took it straight to the instance. The replica that shows an instance's health
  reads it from the instance: each read answers the last report and fetches the next one, so a change of the plugin's
  health shows from the second read after it, without waiting for the 30-second pass. The live WebRTC viewing of a
  camera works from any replica: the open names the viewer's replica as the home of the session, and the plugin's
  signals go to that replica. The reload of an instance by the REST route and the stop of a disable or a delete go
  through the supervisor of its pool from the replica that took the call, which audits them once. A reload the
  supervisor accepts answers success. A replica ignores a report of the supervisor that is older than the last one it
  applied for that pool. A refusal answers 409 with the supervisor's text, a pool that does not answer
  within 53 s, or whose supervisor stops during the operation, answers 504 `plugin_operation_unconfirmed` while the
  supervisor carries on, and a pool the replica has no client for answers 503 `plugin_pool_unreachable`. Enabling an
  instance writes its row and the supervisor starts it; the create, the enable, or an edit that enables it answers once
  the replica that took it sees the instance running or failed, or after 20 seconds. Configuration, options, action and
  repair flows of pooled types run on any replica: the replica that receives a start or a step opens a scope of the flow
  in the pool.
- **A block and an alert of a pool.** A workflow block of a pooled type runs in the pool for a workflow that any replica
  runs: the run opens a scope in the pool from the replica it runs on and calls it there, and its secret inputs are
  revealed by that replica. A replica that stops while its run is going closes the run's scope in the pool, which the pool
  notices when the replica has left the live replicas, at most a few minutes later. An alert for a subscriber of such a
  type is delivered through the subscriber's scope and is dropped with a warning when its queue of 64 is full or the
  delivery fails; it is not repeated. Alerts are not kept in order across replicas, and an alert that more than one replica
  publishes reaches the subscriber once for each of them.
- **Network egress.** Every backend takes the egress proxy section and advertises its own address, so a type whose
  effective grant includes `http.outbound` runs in a pool. A replica without the section refuses the
  assignment and the start with `egress_proxy_not_configured`.
- **A pool's outage and its devices.** When a pool is lost everywhere, the instances of its types stop there, and the
  replicas record an outage for their devices (the sources go Offline); the next start of an instance lifts it
  ([devices](../architecture/device-model.md#a-down-plugin-instance-holds-its-sources-offline)).

## What an outage costs

Plugins keep running through most outages. This is what is lost or waits, by what is away.

**A backend replica dies or is replaced.** Every instance keeps running and is not restarted.

- A device command whose answer was lost shows that the device did not respond in time: the plugin may have carried it
  out. Look at the device before you repeat it. Reeve does not send it a second time, because a repeated command could
  act twice.
- A workflow run, a step of a setup, repair or action flow, and a live camera view that this replica served end with an
  error. Start them again.
- A file a plugin was reading from or writing to object storage through this replica is cut off, and the plugin gets an
  error. An upload that was not committed stores nothing.
- After a power loss or a cut network of a backend node, nothing tells the pools that the replica is gone. Calls of the
  instances that used it can time out until the other replicas have declared it dead, for up to about 70 seconds. It
  ends by itself.

**No backend replica answers.** The plugins run on, and their calls to the backend fail.

- The pool keeps the newest state, availability and description of each device and sends them when a backend answers; a
  state keeps the time it was reported at. It keeps at most 2,000 reports per instance and drops the oldest beyond that.
- A button press, a ring or another momentary event in that time is lost.
- When the pool process or the instance stops before a backend answers again, the kept reports are lost.

**PostgreSQL is away.** The backend starts, stops and moves no plugin and reads no change of a configuration. The
plugins that run go on, and the changes follow when it is back.

- The backend replicas stay connected to the pools and keep the newest state of each device in memory until it can be
  stored. A replica that stops before then loses it.
- A discovery, a removal, or a change of availability or capabilities waits in the pool, as when no backend replica
  answers.
- A button press, a ring or another momentary event in that time can be lost.

**A pool process dies.** Its instances stop, and their state in memory is lost. They start again on another process of
the pool, or when the workload provider has started the process again. While the pool is away, its devices and alerts
behave as [what "not connected" means](#what-not-connected-means) says. When the start of a plugin was running at that
moment, the text of the pool's alert ends with "Last seen starting there: ..." and the names of the instances, and the
pool's log names them in a Warning when it is back. If it happens again, disable the named instance.

### Starts that fail

- **A failed start** is tried again with growing delays: at the next pass, then after 30 seconds, 90 seconds and so on,
  at most 15 minutes.
- **A native plugin whose process ended** counts as a failed start. Five minutes of running clear the count.
- **A refused start** (the build does not match its manifest, its code holds no plugin of the type, or the pool has no
  Python it runs on) is tried again every 5 minutes.
- **At once.** Either is tried again at once when the type's build, the instance's configuration or the type's grant
  changes, and when you disable the instance and enable it again.
- **Not ready.** An instance whose type the backend has not loaded in the installed version yet, as during an upgrade,
  is left as it is: it keeps running its old build, which is also the build it is started with after a loss, until the
  type is ready. The backend's log says so once at Information ("is left as it is in the pool"). A new instance of such
  a type waits.

## The pool's health endpoint

Every pool process serves a small HTTP endpoint on `REEVE_POOL_HEALTH_PORT`, on every interface. `GET /healthz` answers
200 while the process is an active replica of the pool and 503 while it is not: before it has joined, after it has
dropped out on its own and while it joins again, and from the moment the pool is told to stop. Any other path answers
404. The endpoint carries no data and needs no token.

The manifest of the `plugin-pool` application sets `health.mode: http` with `/healthz` on this port as the readiness
path and declares no liveness path. Kubernetes counts a pod as ready only once it answers 200, so a rollout waits until
the new pods have joined the pool, and a pool with several replicas keeps serving while it updates. A pod cannot join
until the backend answers. While it waits for the backend it is shown as NotReady by Kubernetes and as Degraded ("Health
signal lost while running") by Reeve, and is not restarted: the pool process keeps trying to join, at least every 30
seconds, so it rejoins on its next attempt, at most 30 seconds after a backend answers.
The
Manual provider's `kubernetes` and `helm-values` artifacts carry the same readiness probe. Docker has no HTTP probe: it
judges the pool by its container and shows that as a degradation of the workload. An operator's own check on a pool run
by hand, and the healthcheck of the end-to-end Compose stack, ask the endpoint.

The port is a port of its own and must differ from `REEVE_POOL_SILO_PORT` and `REEVE_POOL_GATEWAY_PORT`; a pool that is
started with the same port for two of them, or without one, ends with exit code 2 and names the variable.

## A pool's replicas

A pool row has a replica count from 1 to 20, 1 by default, and every pool has one, the default included. Each replica is
a process of its own that joins the pool's cluster, and each plugin instance runs on one of them. The count is set when
a pool is deployed (Replicas in the dialog, `replicas` in the request) and changed with Replicas on the pool's card, or
with `PATCH api/plugins/pools/{id}` and the body `{ "replicas": 3 }`; the body may carry `requiredProcesses` as well, a
field left out stays as it is, and a body with neither is refused with `pool_update_empty`. Reeve passes the count to
the pool's workload as the parameter `workload.replicas` (a count of 1 passes no parameter). Changing it needs
`workloads.approve` as well as `integrations.manage`, because it changes the workload's spec, and is an audited write of
the pool's row (`plugin.pool.replicas-changed`). It is refused with `busy` (409) while an update of the pool runs, and a
change that sets the count the row already has is passed to the workload again, so a workload that drifted from the row
is set back. A count outside 1 to 20 is refused with `pool_replicas_invalid` (400).

What a provider does with the count:

- **Docker** runs one replica of a workload. A count above 1 is refused with `pool_replicas_unsupported` (409) at deploy
  and at the change, and the text names the provider.
- **Kubernetes** runs that many pods in one Deployment and asks the scheduler to spread them over the nodes, which it
  does as far as it can. A pool has no persistent volume: each pod keeps the plugin files it fetched in an `emptyDir` of
  its own on the node's disk, which starts empty with the pod.
- **Manual** accepts a count above 1 as well. The `kubernetes` artifact renders that many replicas and the
  `helm-values` artifact sets `replicaCount`, both with the readiness probe. The Compose artifact renders one, because
  copies on one host would collide on the container name and the published ports, and says so in its notes. You can run
  several containers yourself ([with the Manual provider](#with-the-manual-provider)).

The pool list answers `replicas` and `activeReplicas`, which the card shows as "3 replicas, 2 of 3 active".
`activeReplicas` is the number of the pool's replicas that are listed as Active and have reported alive within the
freshness bound, 1.5 minutes. A replica that was killed stops counting once its last report is older than the bound,
though it is still listed as Active. The field is absent when the list of replicas could not be read, and the backend
logs a warning. While a pool starts, restarts or loses a replica, `activeReplicas` is below
`replicas`.

`requiredProcesses` is not the replica count: it only decides whether the pool's absence and a shortage of its replicas
raise an alert ([a pool's required process count](#a-pools-required-process-count)).

### Where an instance runs

An instance stays on the replica it runs on until that replica stops or dies, or until the instance itself is stopped
and started, for example by disabling and enabling it. A reload keeps it where it is. A replica that joins a running
pool therefore takes over no running instance by itself, and an uneven spread over the replicas stays until you
[spread the plugins](#spreading-the-plugins-over-the-replicas).

### Rolling update

On Kubernetes, every change of the pool's workload replaces its pods, and so does a change of the replica count, in
either direction. This holds for an applied `kubernetes` artifact of the Manual provider as well. How they are replaced
depends on the new count:

- **Above 1** the Deployment uses `RollingUpdate`, one pod more at a time and none fewer than the count. A new pod has to
  answer its [readiness probe](#the-pools-health-endpoint) before an old one is stopped, so the pool keeps serving. Each
  old pod hands its instances to the pods that are active then ([stopping a replica](#stopping-a-replica)), which can be
  another old one, so an instance can move more than once in one update. Each move is a stop and a start of the instance.
  When the count is lowered, the surplus pods stop first and all at once, and the rest are replaced after them.
- **1** uses `Recreate`: the old pods stop first and the new one starts after them, so the pool is away until the new
  pod has joined it. Lowering the count to 1 does this too.

A rolling update to a new image runs pods of two builds in one pool for its duration. The backend serves both, and a
call between two builds may fail ([updating the pools](#updating-the-pools)).

### Spreading the plugins over the replicas

The replicas of a pool can end up with uneven shares. A replica that joins while the others keep running takes over
nothing: a container added to a pool of the Manual provider, or a pod that comes back after a crash. After a
[rolling update](#rolling-update), which a change of the replica count on Kubernetes is too, each instance has moved to a
replica picked by hash rather than by load, and the replica replaced last can end up with few or none. Spread plugins
evenly, on the card of a pool with more than one active replica
(`POST api/plugins/pools/{id}/spread`), moves running instances until the counts of the active replicas differ by at
most one, with as few moves as that takes. Each moved plugin restarts once, with its drain state restored, and its
devices do not answer for a moment. The answer, `{ "moved": 2 }`, counts the instances whose move began and does not
wait for them to arrive: the supervisor shows each as starting until it runs on its new replica. 0 means that no move
began, because the pool was already even or because a replica did not accept one, which the pool's log names. Nothing
moves on its own, and the host registry, the supervisor and type scopes stay where they are. The request needs
`integrations.manage` and writes the audit entry `plugin.pool.spread`.

It is refused with 409, and nothing moves, when fewer than two replicas are active (`pool_spread_too_few_replicas`: raise
the replica count or wait for the replicas), when the active replicas run different builds (`pool_spread_mixed_builds`:
wait until the update ends), while the plugins of an earlier spread have not started yet (`pool_spread_under_way`: try
again once they run) and when the pool is not connected (`pool_not_connected`). `pool_spread_unanswered` means that the
pool, or every replica asked to move a plugin, did not answer in time, so whether anything moved is not known; the audit entry says so, and you can spread again once the
pool is healthy. A plugin that is starting while you click is not counted.

### When fewer replicas run than configured

The alert `plugin.pool_degraded` (Warning) says "Pool 'garage' runs 1 of 3 replicas." It rises when the pool has had
fewer active replicas than its replica count continuously for 2 minutes, and clears at the first pass in which every
replica is active. A flicker back to full strength restarts the 2 minutes, and a pass that cannot read the list of
replicas keeps the count of the time so far and keeps counting. The active replicas are counted as the pool list's
`activeReplicas` is. The check runs every 30 seconds on the one backend replica that runs the alert check, and it holds
the count of the time in memory: whenever a replica takes over the check, even one that ran it before, it starts
counting again, so the alert is up to 2 minutes later, and a standing alert stays open meanwhile.

A pool whose [required process count](#a-pools-required-process-count) is 0 raises neither this alert nor
`plugin.pool_not_connected`. A stopped pool raises only `plugin.pool_not_connected`. A running pool with no active replica at all raises both, once their waits have passed: the
`plugin.pool_not_connected` text names why the backend cannot connect, the degraded text says how many replicas are
missing.

What to do: open [the pool's page](#the-page-of-one-pool). Its replica list shows a replica that is not responding or
gone, with when it was last seen; a replica that never joined the pool is not listed. Its Deployment part shows the state
of the pool's workload with its reason and message. Where those do not name the cause
(for example an eviction, an image that does not pull or a node without room), read the pod or process on the host. A pool that is rolling out to a new build is short of a replica for a moment
only. If fewer replicas are meant, lower the count on the Pools tab, and the alert clears at the next pass.

### Stopping a replica

A pool process that gets the stop signal leaves the pool gracefully. While it is still an active member of the pool, it
moves its running instances and its host registry to the other active replicas, all at once, waits for them, and only
then moves the pool's supervisor, so that the supervisor does not start an instance that is still leaving. A pool with
one replica has nothing to move to ([how the move works](../architecture/plugins.md#a-graceful-stop-moves-the-instances)).

- **A running instance** stops on the leaving replica, its drain state is saved, and it starts again on another replica
  with the same build and its drain restored, from a spec that any backend replica answers.
- **An instance that was not running** is not moved. The supervisor decides about it in its next sweep, the one that the
  departure of the replica starts or the backend's ensure, every 30 s.
- **An instance that was still starting** when the supervisor moved counts that start as a failed attempt. If it was the
  first attempt, the instance starts again at once. If earlier attempts had failed, it waits 30 s to 15 minutes, longer
  with each failure; disable and enable the instance to end the wait.
- **The host registry** moves with its table, so host calls keep finding the backend replicas during the move.
- **A flow or workflow step** that was running on the leaving replica fails once, and so do the alert slots of a type
  scope, which their owners open again.

The whole stop is bounded at 25 s: the process leaves the pool within 18 s, then what is left in the instance host is
torn down within 5 s, and 2 s remain as a margin. Of the 18 s it waits at most 13 s for the moves, so that 5 s remain
for announcing the stop and ending the rest. When the 13 s run out, the pool logs how much has not moved ("... grains
had not moved to another silo after ...": pieces of work and another replica) and goes on with its stop.

A workload's termination grace period has to be longer than 25 s. Kubernetes gives a pod 30 s unless the Deployment sets
another value, which fits. A Docker pool runs one replica, so nothing moves: Docker sends the stop signal and kills the
container after its stop timeout, 10 s unless the container sets another, so the stop is cut there. The Manual
provider renders no grace period; the supervisor that runs the process has to wait at least 25 s after the stop signal.

The rare cases in which a move is lost, or an instance briefly runs twice or is stopped for a moment, are described in
[pool replicas](../architecture/security/known-limitations.md#pool-replicas).

### When a replica dies

An unplanned death of a replica moves nothing: its instances start again on a surviving replica and lose their in-memory
state and drain. The pool's supervisor follows the list of the pool's running replicas. When a replica is declared dead,
the supervisor starts every instance it holds as running, without waiting for the backend, so failover takes the time
the cluster needs to declare the death plus one start. An instance that already runs is only confirmed. A start that
gave up on its time budget is not repeated at once, because the plugin may still hang.

A supervisor that died with the replica comes back when a backend replica asks for it. Each backend replica looks
every 2 s at its copy of the pool's list of replicas, which every change renews, and when a replica of the pool has died
it registers with the pool again and asks it to start what is missing at once. The ensure every 30 s remains as the
backstop ([how the supervisor notices a loss](../architecture/plugins.md#the-supervisor-follows-the-membership)).

## A pool's required process count

A pool row has a required process count, 0 or 1 (1 by default), and every pool has one, the default included. The count is set when a pool is
deployed (`requiredProcesses` in the request) and changed with
`PATCH api/plugins/pools/{id}` and the body `{ "requiredProcesses": 0 }`. 1 means that the pool's absence raises
the alert `plugin.pool_not_connected` and that fewer active replicas than its replica count raise `plugin.pool_degraded`.
0 means that neither alert is raised for a pool that is away or short of replicas,
for a pool that is meant to run only now and then. A count other than 0 or 1 is refused with
`pool_required_processes_invalid` (400). The change is an audited write of the pool's row.

## Where to look when it does not work

[Troubleshooting](troubleshooting.md#a-pool-does-not-connect) lists the status the pool's log shows for each refusal of
its calls, each refusal of a pool or assignment request and each text of a pool's file refusals.

| Symptom | Cause | What to do |
|---|---|---|
| An instance of a pooled type reads Unknown with "pool unreachable" on one replica and Healthy on another | The first replica holds a proxy of an instance of a pool whose gateway it cannot reach (the pool's client of that replica is not connected), so the instance does not count as running there | Open the gateway port of the pool to that replica ([what "not connected" means](#what-not-connected-means)); the proxy is current again at the replica's next pass |
| The system status lists an instance of a pooled type with a state beside its health: Starting, Running, Stopping, Backing off, Refused, Outcome unknown or Pool unreachable | The state is the pool supervisor's own. Backing off is a failed start or stop that the supervisor retries with growing delays; Refused is a type or a build that the backend or the pool does not accept (see the fault text), which is tried again every 5 minutes; Outcome unknown is a start or stop that did not report in its budget; Pool unreachable is an instance of a pool that is lost everywhere | Backing off and Outcome unknown need no action; fix the fault text of a Refused instance, or the pool for an unreachable one |
| The pool process ends again and again | Often one plugin whose start ends the process. The alert of the pool ends with "Last seen starting there: ...", and the pool's log holds a Warning that names the instances whose start had not finished | Disable the named instance, and enable the instances one at a time when several are named |
| An instance reads Unknown with "starting in its pool" or "stopping in its pool" | The supervisor of the pool reports that lifecycle step in flight | Wait; a step the pool does not finish within its budget ends as a failed start with its back-off |
| An instance of a pooled type does not start or does not follow an upgrade, and a replica logs "The plugin instance ... is left as it is in the pool" at Information | The type is not ready: the replica that sends the pool its set loaded another version of the type than the cluster installed, or has not loaded it. The pool keeps running the old build of that type, and the other types follow their changes | Wait until the replica has applied the upgrade, or restart it |
| The devices of a pooled instance read Offline while the instance runs | The pool was lost everywhere and the replicas queued an outage record for its devices. When the instance started before that record was written, the record lands after the start's lift | The next report of the plugin or the next start of the instance brings the devices back. Restart the instance to bring them back at once |

[multi]: running-multiple-replicas.md#plugin-pools
[pool-container]: ../architecture/plugins.md#what-a-pool-gets-from-its-container
[proxy-limit]: ../architecture/security/known-limitations.md#the-egress-proxy-and-a-plugins-own-sockets
[egress-log]: ../architecture/security/network-egress.md#what-the-log-holds
