# Upgrading

How to move a Reeve installation to another release and back. This page holds the rules that apply to every upgrade. What a particular release changes, and any step it needs, is in [the changelog](../../CHANGELOG.md). Read the entries of every release between the running build and the target before you start.

The rules below describe how later releases move: which roll replica by replica, which need every replica stopped first, and what the backend does on its own at boot.

## Version compatibility

Every backend assembly reports one host version, set in `backend/Directory.Build.props`. It is the host's capability and contract line: the number a widget's `minBackendVersion` is checked against, and the line `ReeveRollFrom` is measured on. It is not a marketing version. A plugin's floor is not checked against it: a plugin names the Reeve SDK it was built on, and the backend also reports the SDK it provides (`sdkVersion` in the system status), see [plugin compatibility](#plugin-compatibility).

- A release build reports its tag (`1.0.0`). A build from another commit reports the version in `backend/Directory.Build.props` with build metadata after a `+`. The compatibility check drops the metadata, so such a build of `1.0.0` meets a floor of `1.0.0`.
- A stable image reports a release version. A release-candidate image reports its `-rc.N` version, and a prerelease label sorts below the equal release, so a release candidate of `1.1.0` does not meet a floor of `1.1.0`.
- `/version` shows what a backend reports.


### The window: `ReeveRollFrom`

A build also carries `ReeveRollFrom`, the oldest host build it may serve beside. It is a plain `X.Y.Z` at or below the build's own core, and the build fails to compile otherwise. Empty means the exact build only. A build accepts every build whose version is at least its `ReeveRollFrom`, with build metadata ignored. The window has no upper bound.

A release sets it with a `<ReeveRollFrom>` property in `backend/Directory.Build.props`, or with the `REEVE_ROLL_FROM` build argument of the backend Dockerfile, and states it in its [changelog](../../CHANGELOG.md) entry. Release 1.0.0 has no predecessor, leaves it unset, and runs only beside builds of its own version. Release 1.0.1 sets it to 1.0.0, so an upgrade from 1.0.0 rolls. Because 1.0.0 serves only beside its own build, going back from 1.0.1 to 1.0.0 is a full stop, and a 1.0.0 replica that restarts during that roll refuses until it is replaced. Release 1.1.0 sets it to 1.0.1, so an upgrade from 1.0.1 rolls, and so does going back to 1.0.1 while the floor stays at 1.0.1. Release 1.2.0 sets it to 1.1.0, so an upgrade from 1.1.0 rolls, and so does going back to 1.1.0. Release 1.3.0 sets it to 1.2.0, so an upgrade from 1.2.0 rolls, and so does going back to 1.2.0. The release that takes the plugin SDK as packages from its own repository sets it to its own core, so upgrading to it is a full stop ([the plugin SDK](#the-plugin-sdk-comes-from-its-own-repository)). Release 1.5.0 sets it to its own core too, because the type forward between backends carries the run of a forwarded block, so upgrading to it is a full stop. Release 1.5.1 does the same, because the workloads library 1.11.0 changes the spec hash of every workload and the roll across 1.5.0 and 1.5.1 was not proven. Release 1.6.0 sets it to its own core as well, because the backend reaches every plugin pool as an Orleans cluster of its own ([plugin pools are Orleans clusters](#plugin-pools-are-orleans-clusters)).

A prerelease sorts below its own core, so a window at its own core would exclude the build itself. A prerelease of a full-stop release (1.4.0-rc.1 with `ReeveRollFrom` 1.4.0 in `Directory.Build.props`) is therefore built with an empty window: it starts only beside its own build, and upgrading to it, from it to the next prerelease or to the release is a full stop. It raises no version floor, so an older build started after it is not refused by the floor and would serve beside it: keep every replica of the previous release stopped, scaled to zero, while the prerelease runs. A `ReeveRollFrom` passed explicitly to the build at a prerelease's own core is still refused.

Whether a release rolls follows from that window:

- Inside the window, every replica is replaced one at a time while the others serve ([rolling](#upgrading-a-release-rolls-replica-by-replica)).
- A full-stop release (one whose `ReeveRollFrom` is its own core) and a jump from below the window both need [the full stop](#the-full-stop).

To check before starting, compare the running version (`/version`, or the Cluster tab) with the new build's `ReeveRollFrom`. If you get it wrong, the start-up check is the guard: a replica outside the window refuses to start (exit 76) and nothing has migrated.

## Before you start

- Take a database backup and verify it, together with the Data Protection key ring ([backup and restore](backup-and-restore.md#restoring)). Rolling back below a release's window is a restore, and some releases encrypt data irreversibly on their first start.
- Back up retained workload volumes. Mark the claims worth keeping with the storage-retention annotation before the chart upgrade, or a pruning sync deletes them.
- Pin the release with a chart version from the registry, which fixes the chart and its images together, or with an image tag. Do not use `latest`. On a mutable tag with `imagePullPolicy: Always`, a pod re-created during the upgrade pulls whatever the tag points to by then.
- Check that no plugin update or install is running. While host builds are split, an install or update answers `409 host_builds_mixed`. One already running finishes or halts first ([a plugin update that halts](#a-plugin-update-that-halts)).
- Expect each [pool](plugin-pools.md#updating-the-pools) to be away while its image moves to the new build, which
  happens on its own as the new build applies its workload; a release that changes the pool's manifest also updates
  the pools, on its own unless the update needs more consent ([the pools during a roll](#the-pools-during-a-roll)).
- Know which of your plugins have a release built on the Reeve SDK 1.4.0 or later, and what each plugin's publisher has
  released. This release [takes the plugin SDK as packages](#the-plugin-sdk-comes-from-its-own-repository): a plugin
  built before it is refused with `sdk_floor_missing` or `signature_retired` until you update it, and the upgrade is a
  full stop. Its instances read `Faulted`, its devices read Offline, and its installation record, grant and consent
  stay; updating the plugin is the whole repair. A native plugin must also carry a declaration (a `declared` section in
  its manifest, which a release built on the SDK has). One that lacks it stays installed with its type refused as
  `declaration_missing`, and an auto-update offers no release that was synced without one
  ([troubleshooting](troubleshooting.md#a-native-plugin-type-the-backend-refuses)). An auto-update that follows patch
  releases takes no release of a higher minor, so a plugin whose release raises the minor is updated by hand.
- Check that the fleet is healthy: every replica `active` on the Cluster tab and no `cluster.start_refused` alert.
- Confirm someone holds `workloads.approve`, so a workload that asks for consent can be approved.
- Read the changelog of every release in between, for a prerequisite or a behaviour that differs while the builds are mixed.
- Render the chart with your values (`helm template`). It refuses a missing secret or a shipped placeholder and fails the render before anything changes.

After the upgrade:

- Confirm the migrations applied.
- Redeploy any sidecar the changelog names.
- Re-grant any permission a release deliberately revoked.
- Confirm each workload reads healthy with a live gateway session. A running pod is not the health signal.
- Confirm nothing sits in a terminal rollback-failed state.

## What happens on its own

The backend applies pending migrations at boot, then runs the reference-data seeders, the bootstrap administrator and repository seeds. In a fleet, one replica takes the boot lock and initialises while the others wait and retry. Nothing has to be run by hand.

**Migration order.** Under the boot lock, the migrators run in this order: the cluster library, the workflow library, the host, the workload engine.

**Plugin type ids.** The migration step (the migration Job, `--migrate-only`, or a replica that migrates on startup) checks, after the host and workload migrations, that every plugin type id stored for installations, instances, grants, auto-update subscriptions, workload modules and workload instances is lower case with no surrounding whitespace. Otherwise it refuses and names each table and id; serving replicas that do not migrate do not run this check. An installation, instance or workload instance in another form comes from a plugin whose manifest declared upper case and that an earlier release installed, possibly an older replica still serving during a roll: delete its instances and uninstall the type with that release, then install a release that declares the lower-case id. Do not rewrite those values, because plugin secrets and workloads are keyed by them. A grant, an auto-update subscription or a workload module in another form can also come from an API call that spelled the id differently, or outlive an uninstall: rewrite it to the lower-case id the installed plugin declares, or delete it when no such plugin is installed.

**Separating migration from serving.** `dotnet Reeve.Api.dll --migrate-only` initialises and exits. On a fleet, pair it with `Database:Startup:RunMigrationsOnStartup=false` on the serving replicas. The chart's migration Job (`databaseMigration.enabled`, on by default) runs it as a `pre-install,pre-upgrade` hook and an Argo CD `PreSync` hook, under the `<fullname>-db-migrate` ServiceAccount. `--migrate-only` takes no lock around the workflow library's migrator, so run one migrate Job at a time. A serving replica that does not migrate checks the workflow schema and exits with code 75 when it is not migrated, so run the Job first.

**Start-up waits.** The host waits for PostgreSQL up to `Database:StartupWaitSeconds` (0 to 600, and an invalid value is refused naming the key) and for Redis up to `Redis:StartupWaitSeconds`. Neither wait counts as a failed boot. A transient PostgreSQL error is a refused connection, or a pooler or server code `08xxx`, `53300` (too many connections) or `57P01` to `57P03`. The whole start is bounded by `Hosting:StartupTimeoutSeconds` (300 s, range 30 to 3600), after which the process exits with code 75. Raise it together with the chart's `startupProbe` if a large installation needs longer.

**Exit codes.**

| Code | Meaning |
|---|---|
| 75 | A boot failure. It counts towards safe mode: after `Bootstrap:AutoEngageThreshold` of them in a row, the next boot comes up in safe mode. A PostgreSQL wait that expires also exits 75 and is not counted. |
| 76 | A refusal by the [start-up window check](#the-full-stop). Never counted. |
| 78 | A refusal of the deployment's own configuration: an invalid `Managed:` section or directory, or a setting that a `Managed:` section replaced. A restart cannot cure it, so it is never counted. |

**Pre-deploy workflow check.** `dotnet Reeve.Api.dll --compilation-sweep` migrates, compiles every workflow's current and draft version under this host's block catalogue, prints those that do not compile, and exits without starting hosted services, so nothing runs a workflow. The sweep runs the start-up window check.

**Plugin installs wait for the artifact store.** While the plugin artifact store migrates, plugin approvals and installs answer 503. Rejecting an update is not blocked. It advances the baseline without installing.

### Plugin signatures move to ML-DSA-65

This release verifies plugin signatures with ML-DSA-65 only. It is a full stop: builds one release back read the key columns the migration drops and replaces, and the fields renamed from `publicKeyEd25519` to `publicKeyMlDsa65` (the repository REST contracts, a resource index's publisher block) carry the new name, which an older build does not read. A `Managed:TrustedKeys` entry keeps its `Key` setting, whose value must now be an ML-DSA-65 key. Replace Ed25519 keys in your own `Managed:TrustedKeys` with ML-DSA-65 keys (2604 base64 characters) in the same change that deploys this release, while the fleet is stopped: the build before it refuses an ML-DSA-65 key there and exits with code 78, and this release refuses an Ed25519 key the same way. In a resource index you publish, an older build ignores a publisher block without `publicKeyEd25519` and this release one without `publicKeyMlDsa65`, each with a sync warning, so the block may carry both fields across the upgrade. After the upgrade, trusted keys you added through the API are gone, a repository's pinned key that is the old official key is cleared, any other pinned Ed25519 key refuses that repository's releases (the repository's panel says so) until you pin an ML-DSA-65 key. A plugin release whose manifest carries an Ed25519 signature, at the top level or on any build, was signed before the SDK split with an algorithm Reeve no longer accepts. Reeve recognises it from the manifest text alone and refuses it with the reason `signature_retired`, whatever `Plugins:RequireSignature` says and whatever verdict was recorded for it: it does not load, it is not restored on a replica that lacks its files after a restart (the boot log names the reason and asks you to update the plugin), and this holds on every deployment shape, with or without a plugin volume, and for single-file and builds-list releases. Its recorded verdict is neither read nor rewritten to decide this. An update check still treats the installed release as signed: a candidate that is unsigned, or that no trusted key verifies, raises `signature_dropped`, and auto-update parks it for your approval. A release with no `minSdkVersion` and no Ed25519 signature keeps `sdk_floor_missing`. The fix is to update the plugin to a release its publisher signed with ML-DSA-65, not to upgrade Reeve again.

### The plugin SDK comes from its own repository

The plugin SDK (`Reeve.PluginAbstractions`, `Reeve.PluginAuthoring`, `Reeve.Contracts` and the adapter protocol,
packaging, deployment and observation libraries) is released from [its own
repository](https://github.com/reeve-iot/reeve-sdk), and this release takes it as the 1.6.0 packages. Reeve provides one
SDK version, which the system status shows beside the application version. Adopting it changes what an installation
accepts and what it stores:

- **Full stop.** The release's `ReeveRollFrom` equals its own core, so no older build serves beside it. Stop the fleet
  and start it on this release ([the full stop](#the-full-stop)). Plugin manifests this release stores carry
  `minSdkVersion`, which an older build reads as an unknown field.
- **Plugins built before the split are refused.** A manifest without `minSdkVersion` is refused with
  `sdk_floor_missing`, at install, at load and in an auto-update; a manifest signed with Ed25519 is refused with
  `signature_retired` ([plugin signatures](#plugin-signatures-move-to-ml-dsa-65)). Neither is cured by upgrading Reeve
  again: update the plugin to a release built on SDK 1.4.0 or later. An auto-update subscription takes it on the next
  repository sync, and a subscription held for such a plugin is judged again on every sync. A plugin whose publisher has
  not released such a build stays refused. `Repositories:CompatibilityEnforcement=Warn` does not admit a plugin without
  a floor.
- **Trusted keys.** The migration deletes the trusted keys added through the API, and the shipped official key is
  replaced. Keys in your own `Managed:TrustedKeys` become ML-DSA-65 keys in the change that deploys this release, while
  the fleet is stopped, and a resource index you publish carries `publicKeyMlDsa65` (an older build ignores it, with a
  sync warning) ([plugin signatures](#plugin-signatures-move-to-ml-dsa-65)).
- **Stored user scripts.** A script of a workflow or automation that names a REST type of the device, scene, room, home
  or workflow services, or reads a member the SDK records dropped, no longer compiles. Edit the script after the
  upgrade: before it, the new names do not exist and the edit is saved as a draft that does not compile.
  `--compilation-sweep` lists the workflows that fail ([what happens on its own](#what-happens-on-its-own)). The
  scripts' `Host` surface returns the SDK records, which the script imports (`Reeve.Contracts.Devices`, `.Scenes`,
  `.Household` and `.Automations`):

  | A script that names | Names now |
  |---|---|
  | `TypedDeviceSummaryResponse`, `TypedDeviceDetailResponse` | `DeviceSummary`, `DeviceDetail` |
  | `DeviceCommandResponse`, `DeviceCommandLogResponse` | `DeviceCommandResult`, `DeviceCommandLogEntry` |
  | `DeviceHistoryQuery`, `DeviceHistoryResponse` | `DeviceHistoryFilter`, `DeviceHistory` |
  | `SceneSummaryResponse`, `SceneResponse`, `SceneActivationResult` | `SceneSummary`, `SceneDetail`, `SceneActivation` |
  | `RoomResponse`, `HomeResponse` | `Room`, `Home` |
  | `CreateWorkflowRequest`, `UpdateWorkflowRequest` | `NewWorkflow`, `WorkflowUpdate` |

  Nested types a script may name are renamed too: `EffectiveDeviceAccessResponse` to `EffectiveDeviceAccess`,
  `UnmappedPropertyResponse` to `DeviceUnmappedProperty`, `DeviceCapabilityResponse` to `DeviceCapability`,
  `DeviceLastEventResponse` to `DeviceLastEvent`, `DeviceTelemetrySampleResponse` to `DeviceTelemetrySample`,
  `DeviceStateEventResponse` to `DeviceStateEvent`, `SceneDeviceActionResponse` to `SceneAction`, `SkippedSceneAction`
  to `SceneActionSkip` and `SkippedSceneActionReason` to `SceneActionSkipReason`. The old types were positional records
  and the new ones take `required init` members, so `new CreateWorkflowRequest(...)` becomes an object initializer on
  `NewWorkflow`.

  The members `BasicTilePreferences` (devices), `Icon` and `Color` (scenes), and `Icon` and `SortOrder` (rooms) do not
  exist on the records. Anything else in a record keeps its name.

### Plugin pools are Orleans clusters

Release 1.6.0 changes how the backend reaches a pool, and it is a full stop: no 1.5 build serves beside it, so stop
every replica and start the fleet on this release ([the full stop](#the-full-stop)). Each pool is an Orleans cluster of
its own: a pool process is a silo, a plugin instance is a grain, and every backend replica is a client of every pool's
cluster. No replica hosts a pool, a pool holds no connection to one replica, and nothing is forwarded between replicas.
The route `/ws/pools/{pool id}`, the pool's handshake, heartbeat and grace period, the pool host and the pool forwards
are gone. A pool presents its token on every call to `/api/pool-cluster/`, and its silo and gateway ports speak mTLS
with certificates the backend issues.

Before you stop the old release:

1. **Decide where the cluster store lives, and make sure the role has `CREATE` on the database.** The store of the pools'
   clusters is the schema `cluster`. By default the backend creates it in the application database
   (`ConnectionStrings:PrimaryDatabase`) and installs into it, next to the application's tables, so a default install sets
   nothing: the application's role owns the database and has `CREATE`. To keep the store in another database
   instead, set `ConnectionStrings:ClusterStore` to a string for that database, with a role that has `CREATE`
   there and a password of its own (`ClusterStore:Password` takes the password from `ClusterStore__Password`, `_FILE` or `_REF`);
   the schema is still `cluster`. Everything in the schema is disposable and needs no backup; the migration Job, or the
   first start with `Database:Startup:RunMigrationsOnStartup` on, installs the tables. A later release that changes
   Microsoft.Orleans' PostgreSQL scripts or the store revision drops the schema `cluster` and installs it again, with whatever was
   made to depend on it (views, foreign keys), and is a full stop as well ([the cluster store](deployment.md#the-cluster-store)). A restore of the application
   database needs the store emptied ([backup and restore](backup-and-restore.md#restoring)).
   - **Compose.** Nothing to do: the stacks use the application database, whose role is the PostgreSQL superuser of the
     container.
   - **Helm.** Nothing to do: the default is the application database, which its role owns (with CloudNativePG, the
     `owner` of the `initdb` database). A database of its own is `postgresql.clusterStore.database`, with
     `postgresql.clusterStore.username` and the password sources of `postgresql.clusterStore.password`
     ([the cluster store on Helm](helm-values.md#the-cluster-store)).
2. **Open the pool ports.** A pool's workload listens on TCP 11111 (the silo) and 30000 (the gateway) and exposes both,
   so a pool that Reeve deploys needs nothing set. Every backend replica has to reach the gateway port of every pool
   process, and the processes of one pool each other's two ports; a firewall or a network policy of your own has to let
   them through ([network policy](deployment.md#network-policy)). The backend checks nothing in advance: it connects, and
   when a pool has stayed unreachable for two minutes it raises `plugin.pool_not_connected` with the address it could
   not reach.
3. **Set the advertised address of a pool outside the backend's network.** A pool advertises the first IPv4 address of
   its container that is neither loopback nor link-local. A pool you run yourself, with the Manual provider, on another
   machine or behind a published port sets `REEVE_POOL_ADVERTISED_ADDRESS` to the address the backend and the other
   replicas reach it at, and `REEVE_POOL_ADVERTISED_SILO_PORT` and `REEVE_POOL_ADVERTISED_GATEWAY_PORT` when a port is
   published as another one ([the pool's silo and its ports](plugin-pools.md#the-pools-silo-and-its-ports)).
4. **Remove what the release no longer reads.** The backend refuses to start while `Plugins:Pools:HeartbeatSeconds`
   (or `Plugins__Pools__HeartbeatSeconds`) is set. Remove `/ws/pools` from an Ingress or a proxy of your own, and drop a
   dashboard or a rule of your own that reads `reeve_pool_restarts_total` or the alert `PluginPoolRestarting`: the
   backend exports neither.

After the start:

- Each pool moves to the image of the new build when the new build applies its workload. A pool of the previous release
  has no silo and only dials `/ws/pools`, which this release no longer serves, so until the pool runs the new image the
  clients find no gateway of it, the types in it are unavailable and the alert reads "finds no active gateway of pool"
  once it has lasted two minutes ([the pools during a roll](#the-pools-during-a-roll)). A
  pool on the Manual provider connects again once you reveal its artifact again and apply it: the new artifact carries
  `REEVE_POOL_SILO_PORT` and `REEVE_POOL_GATEWAY_PORT`, and a pool without them ends with exit code 2.
- The instances of every pool start again once in the new pool process, and the pooled plugins' log lines are in the
  pool's own log, in the workload's log of the UI, and not in the backend's.
- A pool that an operator rotates to a new token: the backend answers the old token with 401 and the old process ends
  with exit code 5; deleting a pool refuses first (a pool that holds types, a pool that is busy), then revokes the token, marks its
  membership dead, withdraws the clients on every replica, deletes the membership rows, purges the stored state, tears
  the workload down and removes the row ([plugin pools](plugin-pools.md)).
- The accepted limits of the pool model, such as a pool's processes sharing no work and a frozen membership while the
  backend is away, are in [known limitations](../architecture/security/known-limitations.md#operational-limitations).

### Plugin pools are Reeve applications

A pool is an [application](plugin-pools.md) of the type `plugin-pool` that Reeve deploys through its workload provider,
with a token it generates and keeps. Nothing runs a pool by hand any more: `deploy/docker-compose.plugin-pool.yml` is
gone, the chart refuses a `pools` value ([the chart's plugin pools](helm-values.md#plugin-pools)), and the backend
refuses to start while a `Managed:Pools` section is set. It also refuses to start while `Plugins:Pools:Default:Token`
(also as `Plugins__Pools__Default__Token_FILE`) or `Plugins:Pools:Default:RequiredProcesses` is set. A pool row that
Reeve did not deploy keeps its types, but its process can no longer connect: the backend refuses its token, and its
card says so.

A pool's workload has the parameters of the `plugin-pool` manifest and nothing else: the chart's per-pool
`hostNetwork`, `nodeSelector`, tolerations, affinity, `extraEnv` and resources are gone, and a pool cannot be pinned
to a node or given its devices. A native plugin that needs the node's network or hardware runs that part as a
[workload](../architecture/workloads.md) of its own.

An install that ran pools of its own:

1. Back up the database together with the Data Protection key ring: the pools' tokens are kept protected with it
   ([backup and restore](backup-and-restore.md)).
2. Configure a workload provider that can run a pool ([where Reeve runs a pool](plugin-pools.md#where-reeve-runs-a-pool)):
   on a Compose install with one backend add `docker-compose.docker-workloads.yml`, on a Compose install with several
   backends the Manual provider (the Docker provider is refused with more than one backend), and on the chart the
   Kubernetes provider.
3. Upgrade. Remove `docker-compose.plugin-pool.yml` from `-f` and `COMPOSE_FILE`, the chart's `pools` value and its token
   Secrets, `Managed:Pools` and the files of `deploy/secrets/` that held pool tokens, and stop the old pool containers.
4. In Settings > Plugins > Pools deploy one pool for each old one, and make the new pool the default where the old one
   was.
5. Move each old pool's types to its new pool, then delete the old rows. Each type starts in its new pool without a
   restart.

With no pool, installing and updating a plugin from a repository is refused (`no_plugin_pool`). With pools and no default, a
native install names its pool (`install_pool_required`). A plugin type stays in the pool it was placed in whichever pool
is the default later ([plugin pools](plugin-pools.md#a-type-that-is-in-no-pool)). A network policy of your own has to let
the pool workloads reach the backend and its egress proxy port ([Network policy](deployment.md#network-policy)).

### The app always runs as a cluster

A single replica runs as a cluster, like every replica of a fleet. `Coordination:Clustered` and
`Workloads:PluginRoll:FleetSize` are removed: a value left in your configuration, in a Helm values file (`coordination.clustered`,
`workloads.pluginRoll.fleetSize`) or in a Compose `.env` (`COORDINATION_CLUSTERED`, `WORKLOADS_PLUGINROLL_FLEETSIZE`) is no longer read.
Remove it when convenient. A plugin roll waits for as many live replicas as the backend cluster has active silos, so
no value says how many replicas to expect. The backend no longer exits at boot when the workload provider is Docker.

### Sign-in sessions are stored in PostgreSQL

Sessions live in the database, and a session that an older build stored in Redis is unknown to this one, so everyone
signs in once more after the upgrade. While builds are mixed, a sign-in counts only on replicas of the build that
served it, so a user can be asked to sign in again until the roll ends. The same holds for a sign-in or a step-up in
progress, which has to be started again, and for a 2FA reset link issued before the upgrade, which has to be issued again.

Two settings are named differently. A value under the old name is not read:

| Old name | Name |
|---|---|
| `Redis:SessionLifetimeDays` | `Sessions:LifetimeDays` |
| `Redis:SessionSlideIntervalMinutes` | `Sessions:SlideIntervalMinutes` |

### A multi-replica install accepts plugin pools

A multi-replica install accepts [plugin pools](plugin-pools.md): every backend replica is a
client of every pool's cluster, and no replica hosts a pool ([a pool on a multi-replica
backend](plugin-pools.md#a-pool-on-a-multi-replica-backend)). Two things follow:

- The alert `plugin.pool_not_connected` is raised while a replica's client of a required pool has been faulted for two
  minutes, whether or not an instance waits. It is marked as lost everywhere when every serving replica reports the
  fault, and it clears at the first check after the clients are connected.
- The migration adds the column `plugin_pools.required_processes`, 1 for every pool.

A multi-replica install takes [`Plugins:Pools:EgressProxy`](configuration.md) on every replica, each advertising its own
address, so a type that holds `http.outbound` runs in a pool there.

### The Matter bridge is a Reeve application

The chart and the Compose files no longer run the Matter bridge: Reeve deploys it as an
[application](matter-bridge.md#deploying-it) through its workload provider. An install that ran the chart's bridge
(`adapters.matterBridge`) or the Compose `matter-bridge` profile:

An install upgraded with `--reuse-values` carries the previous chart's default `adapters` block even if it never
enabled the bridge, and the new chart refuses it: upgrade with `-f values.yaml`, or with
`--reset-then-reuse-values`.

1. To keep the ecosystems' pairings, stop the old bridge first and keep it stopped: on the chart
   `kubectl scale deployment <fullname>-matter-bridge --replicas=0`, on Compose `docker compose stop matter-bridge`.
   Once it has exited, copy its `/data/matter-bridge` out before the upgrade (on the chart, the PersistentVolumeClaim
   `<fullname>-matter-bridge-fabric`; on Compose, the `matter-bridge-fabric` volume). A pairing made while the bridge
   still ran after the copy would be missing from it. A bridge that ran with a production attestation identity keeps
   no pairings this way: the application announces the test identity, and controllers pin a fabric's vendor identity,
   so commission it again in every ecosystem instead.
2. Chart: remove the `adapters` block from your values. The chart refuses any `adapters` value and says so. The
   upgrade then deletes the bridge's Deployment, its token Secret and its PersistentVolumeClaim.
3. Compose: remove `MATTER_BRIDGE_WORKLOAD_TOKEN`, `FEATURES_MATTER_BRIDGE` and the other `MATTER_BRIDGE_*` variables
   from `.env`, take `docker-compose.matter-bridge-secrets.yml` and `docker-compose.matter-dac-key-secrets.yml` out of
   `-f` and `COMPOSE_FILE`, and delete `secrets/matter-bridge-workload-token` and `secrets/matter-dac-key`. Run
   `docker compose up -d --remove-orphans` once to remove the old `matter-bridge` container. The `matter-bridge-fabric`
   volume stays until you remove it with `docker volume rm`.
4. Deploy the bridge from **Admin, Matter Bridge, Overview**. It keeps its fabric on a volume of its own, the
   workload's `fabric` volume. To keep the pairings, stop it from the same card, put the copied contents on that
   volume and start it; otherwise commission it again in every ecosystem. What Reeve stored, such as which devices are
   exposed and their names, stays either way.

The backend no longer reads `MatterBridge:WorkloadToken` or `Features:MatterBridge`. A
`MatterBridge__WorkloadToken_FILE` left in the environment is named in the start-up warning about unknown secret files.
The panel and the app show the bridge as deployed while its application exists. The application runs the test
attestation chain only, so an install whose bridge ran with a production attestation identity cannot keep it.

### The media plane is a Reeve application

The chart and the Compose files no longer run the camera media plane: Reeve deploys it as the `media-plane`
[application](media-plane.md#deploying-it) through its workload provider, with one image,
`ghcr.io/reeve-iot/reeve-media-plane`, that runs MediaMTX and the go2rtc remux in one container. It generates the
plane's password and ingest secret and keeps them protected with the Data Protection key ring, so nothing about the
plane is configured on the backend any more. What is gone:

- the chart's `cameras.mediaPlane` values, its MediaMTX and remux templates, the plane's Secrets and the backend
  variables the chart wrote for it;
- Compose's `media-plane` and `media-remux` services and the `media-plane` profile, `docker-compose.media-plane-secrets.yml`,
  `docker-compose.multi.profile-secrets.yml`, `deploy/mediamtx/` and the `CAMERAS_MEDIA_PLANE_*` variables;
- the backend settings `Cameras:MediaPlane:Enabled`, `ControlAddress`, `SignallingAddress`, `RemuxAddress`,
  `RtspAddress`, `Username`, `Password` (and `Password_FILE` and `Password_REF`), `IngestSecret` (and
  `IngestSecret_FILE` and `IngestSecret_REF`),
  `PlaneReadTimeout`, `IngestBudget`, `WhepWait` and `EncoderHardware`.

What refuses, and how to fix it:

- The chart refuses a values file that still has a `cameras.mediaPlane` block, and a `backend.extraEnv` entry that sets
  one of the settings above as `Cameras__MediaPlane__<Setting>`. Remove them. Viewer STUN servers move from
  `cameras.mediaPlane.viewerStunUrls` to `cameras.viewerStunUrls`. An install upgraded with `--reuse-values` carries the
  old block: upgrade with `-f values.yaml`, or with `--reset-then-reuse-values`.
- The backend refuses to start while any of the settings above is set, naming each one. On Compose, remove the
  `CAMERAS_MEDIA_PLANE_*` variables from `.env`, rename `CAMERAS_MEDIA_PLANE_VIEWER_STUN_URL_0` and `_1` to
  `CAMERAS_VIEWER_STUN_URL_0` and `_1`, take the two secrets overlays out of `-f` and `COMPOSE_FILE`, and delete
  `secrets/cameras-media-plane-password` and `secrets/cameras-media-plane-ingest-secret`. Run
  `docker compose up -d --remove-orphans` once to remove the old `media-plane` and `media-remux` containers.

Until the application is deployed, every camera plays through its plugin, as on an installation that never ran a
plane; a camera the plane alone carried, such as a Matter camera, has only what its plugin offers. To deploy it:

1. Have a workload provider that can run it: the Kubernetes provider on the chart, the Docker workloads overlay on
   Compose ([deploying it](media-plane.md#deploying-it)). The Docker provider runs only with a single backend, so a
   multi-replica Compose install cannot deploy the plane.
2. Open Integrations, Media Plane, Overview and carry the old values over as parameters: `lanHost`, `publicHost`,
   `stunUrls` (comma-separated now), `stunGatherTimeout`, `trackGatherTimeout` and `readTimeout` (whole seconds now),
   `logLevel`, and for the old `networkAttachment` set `network.mode` to `operatorNetwork` and pick the network in
   `camerasNetwork`. Hardware encoding is `encoder` `vaapi` with `gpu`
   or, on Kubernetes, `gpuResource` for the device plugin's resource the old remux requested
   ([hardware transcoding](media-plane.md#hardware-transcoding)).
3. Publish port 8189 for viewers with `network.externalService`: `host` on Docker, `loadBalancer` on Kubernetes, with
   `network.loadBalancerIP`, `network.externalTrafficPolicy` and `network.serviceAnnotations` for what
   `cameras.mediaPlane.loadBalancerIP`, `externalTrafficPolicy` and `serviceAnnotations` set
   ([publishing the media port](media-plane.md#publishing-the-media-port)). The published address is new: a new
   load balancer address on Kubernetes, the Docker host's own on Compose. Set `lanHost` and `publicHost` to the address
   viewers now reach, and move the router's forward of 8189 and any firewall rule to it; a network policy of your own
   names the plane's workload pod instead of the chart's `media-plane` component
   ([network policy](deployment.md#network-policy)).
4. Review and deploy. Confirm that live view plays over WebRTC from the local network and, where you published it,
   from outside.

After the upgrade, delete what the chart left behind that Reeve no longer reads, if your tooling kept it: the plane's
Secret with its password and ingest secret, and any PersistentVolumeClaim or Service named for the old `media-plane`
component.

### Plugin pools have a replica count and a health port

Every existing pool gets a replica count of 1 by a migration, so a pool runs as before. A count above 1 is set when a
pool is deployed or on its card ([a pool's replicas](plugin-pools.md#a-pools-replicas)). Docker refuses a count above
1; Kubernetes and the `kubernetes` and `helm-values` artifacts of the Manual provider run it, and the Compose artifact
renders one replica.

The `plugin-pool` workload now sets `REEVE_POOL_HEALTH_PORT` (8081) and exposes the port, and the pool process requires
it: the health endpoint answers 200 while the silo is active ([the health endpoint](plugin-pools.md#the-pools-health-endpoint)).
The workload's health is `http` on `/healthz` of that port as a readiness probe only, which Kubernetes and the
`kubernetes` and `helm-values` artifacts of the Manual provider use, and Docker shows as a degradation that leaves the
pool judged by its container. A pool that waits for the backend is shown as Degraded in Reeve ("Health signal lost
while running") and as NotReady by Kubernetes, and is not restarted. The variable comes with the new manifest, which
every pool is updated to as a cohort.

The new manifest also drops the pool's `files` volume. The pool's plugin files now live in a disk scratch directory at
`/var/lib/reeve`, which starts empty with each pod, so a pool needs no persistent volume to run several replicas. The
update of the pools needs no approval for it, because a dropped volume widens no consent. The update does not delete
the old volume, and nothing deletes it before the pool is deleted:

- **Kubernetes** keeps the pool's PersistentVolumeClaim `reeve-wl-plugin-pool-plugin-pool-files-<inst8>`, where
  `<inst8>` is the first eight hexadecimal characters of the pool workload's instance id. The claim carries the label
  `reeve-iot.dev/workload-instance=<instance id>`. It is unmounted and holds only plugin files the pool fetches again.
  Delete exactly that claim with `kubectl delete pvc` once the pool runs on the new manifest, to give the storage back.
- **Docker** keeps the named volume `reeve-plugin-pool-files-<inst8>` of the pool. Remove it with `docker volume rm`
  once the pool's container runs on the new manifest. The new directory is an anonymous volume that a short-lived helper
  container makes writable, with the helper image the pool's volume group already needed.
- **Manual** has nothing of its own: apply the artifact again, and remove the leftover the earlier artifact created,
  `reeve-plugin-pool-files-<inst8>`, which is a Compose volume or a Kubernetes claim of that name.

Deleting the pool removes the old volume as well.

Between the upgrade and that update a pool does not run. The image tag follows the backend and is computed again at every
reconcile, so each pool's workload moves to the new image while it still carries the old manifest's environment; the new
process finds no `REEVE_POOL_HEALTH_PORT`, ends with exit code 2 and is started again by the provider, over and over, and
its instances stay faulted with the alert `plugin.pool_not_connected` open until then. The `plugin-pool-follower` starts
the update within about a minute when every pool is started, its consent is in order and nothing widens it. It waits for
a review in the Pools tab when a pool is stopped or an earlier update of the pools did not complete: start or delete the
stopped pool, or press "Update the pools" once you have read the review. A pool on the Manual provider is applied again
from its revealed artifact, which carries the variable.

`REEVE_POOL_READY_FILE` is gone. A pool no longer writes the file, and a variable of that name is ignored. A healthcheck
that tests for the file asks the health endpoint instead.

### The workloads library is 1.13.0

Release 1.6.0 carries it and is [a full stop](#the-full-stop) already for the Orleans pools, so its `ReeveRollFrom` is
1.6.0 and the one-time applies below happen while the fleet restarts on it.

A provider that lacks what a workload asks for now degrades the workload instead of refusing it, and the workload shows
what changed ([three providers, one manifest](../architecture/workloads.md#three-providers-one-manifest)). The library
also adds replica spread, so some workloads are applied once after the upgrade:

- **Multi-replica workloads roll once.** A `service` workload with more than one replica on Kubernetes gets a soft
  topology spread over `kubernetes.io/hostname`, so it has a new spec hash and is applied again: a rolling update with
  one surge pod and no unavailable one. On the Manual provider the rendered artifacts gain the spread; render the
  artifact again and redeploy it. Nothing is pinned to a node. A single-replica, per-node or scan-per-node workload
  keeps its spec hash.
- **Disk scratch.** A scratch directory may use the `disk` medium. On Kubernetes it is an `emptyDir` bounded by its
  size. On Docker it is an anonymous volume per container without a size bound, empty whatever the image has at that
  path and writable by any user, which a short-lived helper container sets up before the workload starts. The daemon
  needs the helper image or must be able to pull it; otherwise the apply is refused and names the image, so load it or
  allow pulling. Removing a workload container now removes its anonymous volumes.
- **Scans on Docker.** A `scan-per-node` workload and an operator-triggered scan now run once on Docker, as one
  run-once container on the Docker host, which counts as every node. A run that exits non-zero, dies or outlives five
  minutes records the host as a node that contributed no results.
- **Pod patches on Kubernetes.** An `unsupportedPodPatch` that `allowUnsupportedOverrides` forbids, or that would grant
  more than the workload's spec, is skipped and the workload shows a degradation; it no longer fails. A patch that is not
  valid JSON Patch is still refused. A change of `allowUnsupportedOverrides` takes effect at the workload's next apply.
- **Namespace quotas on Kubernetes.** When a namespace `ResourceQuota` requires CPU or memory values a workload lacks,
  Reeve fills small ones, honouring the namespace's `LimitRange` defaults, and shows a degradation; only a quota with
  too little room left rejects the workload, naming the quota. The provider reads `limitranges` in the workload
  namespace: the chart grants `get` and `list` on it, and an install that manages the Role itself must add them, or a
  LimitRange is treated as absent.
- **Calmer degradations.** A degradation that costs nothing that matters shows as a blue note that needs no action.
  Amber is for a workload where part does not run or it runs less isolated. No degradation blocks an install.

Both library migrations, `WorkloadScratchMedium` and `WorkloadApplyDegradations`, only update the model snapshot and
change no table. A stored update document without a medium reads as `memory`, and a stored degradations document
without the `AtApply` flag reads as an entry of the spec, so no data is rewritten.

### The workloads library is 1.11.0

Release 1.5.1 carries it and is [a full stop](#the-full-stop): `ReeveRollFrom` is 1.5.1, because the library changes the spec
hash of every workload.

Every Kubernetes resource of a workload gains the labels `reeve-iot.dev/workload` and `reeve-iot.dev/module`, which
re-applies each workload once, so each restarts once on upgrade ([network policy](deployment.md#network-policy)). A
workload deployed with `network.mode` set to `operatorNetwork` and only an attachment slot filled is accepted and
pinned under the slot's network. A slot filled under `cluster` or `hostNetwork` is not applied, and the workload shows a
degradation.

- **Every workload re-applies once.** This happens on Kubernetes and on Docker alike; Docker containers are recreated
  once.
- **Recovery for parked instances.** An instance in `operatorNetwork` mode with both the reserved `network.attachments`
  and a slot filled was parked on 1.5.0 and stays parked. Recover it with two parameter edits that each change the
  network: clear the slot and save, then set it again and save. Alternatively, put the same name only in the slot.
- **Rollback to 1.5.0.** A slot-only `operatorNetwork` workload created on 1.5.1 is halted by 1.5.0 until its reserved
  `network.attachments` is set, and every workload re-applies once more.

### The workloads library is 1.10.0

The library never refuses a product image for having no digest, and its `AllowUnpinnedImages` setting is gone from
Reeve. Reeve's own images (`plugin-pool`, `media-plane`, `matter-bridge`) follow the backend's version tag, and
`Workloads:ProductImages:Components:<component>:Digest` pins one
([workloads configuration](workloads-configuration.md#settings)). A stored `allowUnpinnedImages` value in the workload
settings is ignored and not written again. A `Managed:WorkloadOrchestrator` section that still holds an
`AllowUnpinnedImages` key is refused with "AllowUnpinnedImages was removed in 1.5.0 and has no effect; delete the
key". The version applied before keeps serving, even when it holds the key, until you delete the key and the new
declaration activates. No workload is applied again.

### The workloads library is 1.9.1

The library adds the `network.externalService` parameter for a workload's external ports and
`privileges.deviceResources` for a device plugin's resource on Kubernetes; the media plane is the workload that uses
them ([publishing the media port](media-plane.md#publishing-the-media-port)). A workload that uses neither keeps its
spec hash, so nothing is applied again, and the schema migration only refreshes the model snapshot. On Kubernetes the
provider now deletes a Service carrying a workload's instance label that its current render no longer names, so a
Service an old render left behind goes at the next apply of that workload. Every application refuses a
`workload.replicas` other than `1` on deploy and on a parameter edit. 1.9.1 stores the reserved parameters an operator sets on deploy, such as `network.externalService` and `nodeSelector`, which 1.9.0 dropped.

### The workloads library is 1.8.0

A workload asks its provider for features, and a feature the provider lacks no longer blocks it: it runs with a
fallback that the workload panel and the preflight report ([workloads](../architecture/workloads.md#three-providers-one-manifest)).
Some workloads are applied once after the upgrade:

- A workload under `health.mode: http` gets its HTTP probes on Kubernetes and on the Manual provider's Kubernetes
  manifest and Helm values; a Manual install gets them when you render the artifact again and redeploy it. A
  workload whose declared paths do not answer is restarted by its liveness probe and never becomes ready: fix the
  paths in the manifest.
- On Docker, a per-node workload runs as one instance, operator config-map mounts and an `unsupportedPodPatch` are
  skipped, and `http` health follows the container's state. A `scan-per-node` workload creates nothing and is
  `Healthy` with a message that the scan is skipped.

A manifest that declares `health.mode: http` without a path, a health path that does not start with `/`, or `http`
health on a `scan-per-node` workload is refused at install and update. An `unsupportedPodPatch` that sets a DaemonSet
`updateStrategy.type` other than `RollingUpdate` is refused at its next apply, a rollback included: remove the
strategy from the patch. Kubernetes reports a workload ready only once the applied revision has rolled out, so an
update's health gate waits for the new pods.

The migration adds a nullable column to the workload instances, which a build one release back ignores.

### The C# Script block is a plugin

The backend no longer ships the C# Script block. The block `CSharpScript` is provided by the native plugin C# Script
(`csharp-script`), which you install from the plugin catalogue. Until it is installed and the backend has registered
its block, no workflow that holds the block runs:

- A start of such a workflow, or of one that calls it as a sub-workflow, is refused with the code
  `script-plugin-missing` (`403` on the execute endpoint, `409` on a debug-session start). The message says the block is
  not available and tells you to install the `csharp-script` plugin or check that its pool is running, since the block
  is also missing while the pool starts, after it crashed and when the registration was refused. A trigger start is
  logged as refused.
- While scripting is on and no `csharp-script` plugin is installed, the System status shows the Warning
  `workflow.script_plugin_missing` with the number of workflows whose current version holds the block, linking to the
  plugin catalogue. It clears once the plugin is installed.
- The editor marks the node with the `block-type-unknown` diagnostic. Saving a workflow that holds the block still needs
  `workflows.scripting`.
- A workflow import or a blueprint install that holds the block is refused with `400` and the message "missing block
  types: CSharpScript". A workflow bundle import is refused the same way.
- A run that was in flight or parked (`WaitForTrigger`, a wait) under 1.4.x ahead of a `CSharpScript` node is abandoned
  when it wakes while the block is not registered. A resume is not admitted again, so the pinned version fails to
  compile with `block-type-unknown` and the resumer abandons the run with the reason `pinned_version_uncompilable`. The
  same holds after any later period in which the block is not registered, such as a crashed pool. Install the plugin
  right after the upgrade, before such runs wake.

Grant the plugin `workflows.script-host` so scripts reach the home through `Host`, and `http.outbound` if a script calls
`CreateHttpClient`. Scripts that ran on the built-in block may need changes, listed in the changelog: inputs and
outputs crossing as JSON values, `HostCallFailedException`, the plugin's egress and the missing `Reeve.Api.Contracts`
types. A rollback to 1.4.x runs that release's own built-in block, which holds the id even while the plugin is
installed.

### Migrations that refuse

A migration that meets data it cannot resolve stops rather than guess, and applies nothing. The changelog names a release whose migration can do that, with the query that finds the offending rows beforehand.

A database outside the recognised schema states of the cluster library is refused at boot with `ClusterConfigurationException` (`UnknownSchemaState`). Restore a backup taken by a Reeve release, or start from an empty database.

### Settings the upgrade checks

| Setting | Requirement |
|---|---|
| PostgreSQL | 18 or newer. The cluster library's migration refuses an older server. |
| Redis | 8.4 or newer. A backend whose Redis reports an older version refuses to start and names it. |
| `statement_timeout` | 0 for the cluster library's role, the application's role, the database and the session. |
| `transaction_timeout` | 0 as well. |
| Redis `maxmemory-policy` | `noeviction` on an external Redis. The bundled Compose and Helm Redis do. A `volatile-*` policy refuses the start, because the host registers Redis claims. |
| Replica id | A distinct one on every process: `REPLICA_ID` or `Workflow:Engine:ReplicaId`, including the migration Job (the chart uses `reeve-migrate`). A host without one exits before it is built, naming both settings. The chart derives one per pod name. The Compose base service defaults to `reeve-backend`, and the multi-replica overlay assigns one per service. |
| `Redis:ConnectionString` | Required outside Development and E2E. The migration Job needs no Redis. |
| `ForwardedHeaders` | Unparseable entries fail the boot: a hostname, a bad prefix, a CIDR in `KnownProxies` or a bare address in `KnownNetworks`. |

A non-zero `statement_timeout` is refused with `StatementTimeoutNotZero`, on the cluster library's connections at start and on the application's fenced, claim and slot transactions. Check it with `SHOW statement_timeout;` as that role, and clear it with `ALTER ROLE <role> RESET statement_timeout;` and `ALTER DATABASE <db> RESET statement_timeout;`. Set the Redis policy with `CONFIG SET maxmemory-policy noeviction` and in `redis.conf`.

The workflow library's recovery sweep takes the host's settings `Workflow:Engine:ResumeIntervalSeconds`, `ResumeMaxBatch` and `RefusedReplayGiveUpAfterSeconds`.

Deployment-managed sections (`Managed:*`, see [managed configuration](managed-configuration.md)) that a release introduces are ignored by a replica of the previous build. Declare a new section only after every replica runs the build that knows it, because during a roll an older replica keeps reading and writing the stored settings the section replaces. A set `Managed:Directory` that is missing or unreadable refuses the boot.

## Upgrading a release rolls replica by replica

A multi-replica installation upgrades inside the window by a rolling update. The replicas of the old build are replaced one at a time, and both builds run side by side until the last old one is gone. A single replica has nothing to roll beside and restarts.

The chart's `cluster.fullStopUpgrade` defaults to `false`, which renders the rolling strategies. A plugin roll waits for as many live replicas as the backend cluster has active silos. A replica that stopped gracefully leaves the silos, so the roll does not wait for it; it waits for a replica whose silo is still active but which the census does not count, such as a fenced one or a crashed one until Orleans declares it dead.

In this page `<fullname>` is the release name, or `<release>-reeve` when the release name does not contain `reeve`.

### Helm, StatefulSet (`persistence.plugins.mode: perReplica`)

The StatefulSet renders `updateStrategy: RollingUpdate`. Apply the new chart version, or set the image tag, and the
controller replaces the pods from the highest ordinal down, one at a time. It replaces the next pod only after the new
one is ready. Readiness is the cluster library's serving state, so the new replica has joined and been admitted by then.
The roll waits on the readiness of the backend pods only: a pool pod is not part of it
([plugin pools](helm-values.md#plugin-pools)).

```bash
helm upgrade <release> oci://ghcr.io/reeve-iot/charts/reeve --version <version> -f values.yaml
kubectl rollout status statefulset/<fullname>-backend --timeout=30m
```

To try the new build on one replica first, set `cluster.rollingUpdate.partition` to `replicaCount - 1`. Only the highest ordinal takes the new template. Watch it for as long as you like, then lower the partition one step at a time, or to `0`. The partition applies only to a rolling StatefulSet.

The chart's migration Job runs before any pod is replaced and meets the old fleet. The new build admits it, because the old build is inside its window.

### Helm, Deployment

A Deployment (`persistence.plugins.mode` not `perReplica`) renders `RollingUpdate` with `maxSurge: 0` and `maxUnavailable: 1`. One pod is stopped, its replacement starts and must be ready, then the next pod follows. No spare pod starts, so the fleet never exceeds `replicaCount`. With `cluster.fullStopUpgrade` it renders `Recreate`.

The PodDisruptionBudget is rendered when `replicaCount` is above 1 (`podDisruptionBudget.enabled` overrides). It guards evictions only. Scaling to 0 and deleting pods, which the full stop does, ignore it.

### The pools during a roll

A pool's image is tagged with the version of the backend that renders its workload, and the tag is computed again at
every reconcile, so a pool moves to the new image without an update once a replica of the new build applies its
workload. Until then it runs its old build, and a replica of the other build still connects to it, so a call between the two builds may fail until the pool runs the
new image; a pool that keeps another build for more than 10 minutes is named in an alert. A release whose built-in `plugin-pool` manifest changed also needs the
pools' update: Reeve starts it within a minute once every replica runs the new build when it widens no consent, and
otherwise after you review it in the Pools tab ([updating the pools](plugin-pools.md#updating-the-pools)). The roll
waits on backend readiness only, so no pool holds it.

### GitOps (Argo CD)

Each release publishes its chart. A deploy is a change in your GitOps repository that moves the application's chart version (`targetRevision`) to it, as in the [Argo CD example](deployment.md#argo-cd). With `cluster.fullStopUpgrade` unset or `false`, the sync rolls the StatefulSet or the Deployment as above.

Pin the next release only once every backend pod runs the previous one and is ready. A pin over an unfinished roll halts at its first new pod if the old build is below the new window. A rollback is a revert of that change. Leave self-heal on, and pause automated sync only for [the full stop](#the-full-stop), which scales to 0.

### Compose

Compose has no controller, so replace the backends yourself, one at a time. Pass the same `-f` files the stack runs with (`docker-compose.yml`, plus `docker-compose.multi.yml` and your overlays).

The pools are not services of the stack: Reeve updates them after the roll ([the pools during a
roll](#the-pools-during-a-roll)).

```bash
docker compose -f … build            # builds the new release from your checkout
for svc in backend3 backend2 backend; do
  docker compose -f … up -d --no-deps "$svc"
  read -r -p "wait until $svc is active on the Cluster tab, then press Enter " _
done
docker compose -f … up -d            # the frontend, the balancer and anything else whose image changed
```

`--no-deps` leaves the database, Redis and the other services running and replaces only that container. A clean stop takes up to 214 s, so the requests it was serving finish first. Replace the next replica only once the new one is `active`, which means it has joined, passed the start-up window check and serves.

The final `up -d` also replaces the database container when a release moves the pinned TimescaleDB image. The database keeps the extension version it was created with, because the image still carries the libraries of older versions. After a backup, bring it to the image's version with `ALTER EXTENSION timescaledb UPDATE;` as the first command of a fresh session:

```bash
docker exec -it <container> psql -X -U <user> -d <database> -c 'ALTER EXTENSION timescaledb UPDATE;'
```

A restore needs the backup's TimescaleDB version on the target server ([backup and restore](backup-and-restore.md#restoring)).

### What you see during a roll

- The Cluster tab lists replicas of two versions, and System status shows the Version box as "Needs attention" with the versions and how many replicas run each. That is the expected state. It clears when every live replica reports one version.
- A new replica that cannot start beside an old one is listed `Refused` and raises `cluster.start_refused`. Nothing migrated and nothing split. Stop the roll and take [the full stop](#the-full-stop).
- A plugin install or update answers `409 host_builds_mixed`, and the auto-update pass skips its candidates, until the last old replica is gone.
- A gated change turns its new behaviour on once every replica runs the new build, not at the first new replica. A screen of the new web app that needs a new endpoint fails on a replica of the old build until the roll ends.

**What clients see.**

- Open tabs keep the web app they loaded, and the API keeps the shape the previous app expects.
- A tab whose lazy chunk a deploy removed reloads once. A repeat within its guard window is left to the error boundary, so a missing chunk cannot loop.
- An older backend inside the window may answer 404 without an error code, which the client reads as "the row is gone". An enum value the client does not know renders as its raw token.
- A configuration-flow submit that lands while another replica takes the flow over, or while its plugin type is still loading, is retried for a window that outlasts a replica stop: the chart's 214 s grace period, a 30 s lease that outlives a kill, and 5 s to spare. A deployment that shortens those values shortens that guarantee.
- A cluster refusal at admission is retried once after its `Retry-After` (5 s).
- The mobile app's HTTP timeout is 130 s, and long actions such as an action-flow submit wait past the host's 180 s polling-submit budget, so the client never gives up first.

**What a browser caches.** The frontend's nginx answers `no-cache` for the app shell (`index.html` and every deep link), `sw.js`, the manifest and every other unhashed public file. Only the content-hashed files under `/assets/` are cached, for a year, as `immutable`. `/api/` and `/hubs/` carry the backend's own headers. The service worker is stamped with a build id, so a new build installs a new worker, which deletes the previous build's cache. A reverse proxy or CDN in front of the frontend must not add its own caching to the shell or to `sw.js`.

### Behaviour that differs while builds are mixed

Anything a replica derives from what it received, rather than reads from a shared store, can differ between builds for the length of a roll.

**Fire de-duplication.** The claim that collapses one physical device event into one automation fire is derived this way. Its key is a hash of the event's cluster-stable identity and the trigger that fired. A release that changes what goes into that hash makes an old and a new replica claim different keys for the same event, so one event can fire an automation twice until the roll ends. The claim expires after `Workflow:Engine:FireDedupWindowSeconds` (5 s by default, at most 300). There is no second store, so the cost is at most one extra fire per key in flight, once. A `Single` automation is not affected, because its own run lock collapses the copies. The changelog names each release that changes the key.

**Plugin outcomes.** A replica of a release before 1.3 loads the assembly of a native plugin to register its workflow blocks, triggers and alert subscribers, and may report a part as loading after a restart: the block outcome *After restart* (`blocks after restart: <reason>`) and the replica state "loaded at V, needs a restart". A replica of this release reports *After restart* only for alert subscribers, and the state "loaded at V, needs a restart" when alert subscribers answered after restart or a block swap left the blocks at the earlier version. The roll counts a replica that needs a restart as done, and the reports converge when the last replica of the earlier release is gone.

**Plugin metrics.** The backend exports no `reeve_plugin_alc_*` instrument, so remove a dashboard or an alert built on `reeve_plugin_alc_unloading` or `reeve_plugin_alc_retained_total`. A native plugin runs in the pool; the backend exports no metric of the pool's restarts, so read them from the pool's workload.
A native plugin's HTTP calls export no trace span and have no entry in the plugin call log, and the runtime metrics the
backend exports do not cover plugin code ([traces](observability.md#traces)).

**Matter bridge.** The scene export flag, the light, plug or switch choice and a vacuum's area labels are read by the replica that owns the bridge link and by its sidecar. As link ownership moves between old and new replicas, scenes can appear and disappear in the paired ecosystems. An older sidecar ignores fields it does not know until it is redeployed.

### Rolling back during a roll

While an old replica is still active, move the pin back. Apply the previous chart version, run `kubectl rollout undo statefulset/<fullname>-backend` (or `deployment/…`), or run the Compose loop above with the old images. The old build is inside the new build's window, and no gate can have raised the version floor above it while an old member still held an active lease. A new pod that never becomes ready stops the roll. After the template is reverted, delete that pod and the controller re-creates it from the old template.

Once the last old replica has drained, a gate may have raised the floor above the old build, which then stays `joining` with `activation.version-floor`. Going back is then a full stop with the floor lowered ([rolling back after a floor raise](#rolling-back-after-a-floor-raise)), and rolling forward is preferred. A rollback below the release's `ReeveRollFrom` is a restore of the backup taken before the upgrade.

### Frozen names

Change-log types, owned-unit kinds, placer capability names, Ask kinds, bus channels and SignalR hub methods must stay
the same between an old and a new build for a roll to work. A release that renames or removes one keeps the old name
through a contract step, adding the new name for a rename, or becomes a full-stop release by raising `ReeveRollFrom` to
its own core. An owned-unit kind whose work no build needs any more is removed without a step: the placer places a kind
only on replicas that register it, so replicas of the earlier release keep it among themselves until the roll ends, and
its row in `reeve_cluster.owned` stays behind. The [host roll harness](../development/e2e-testing.md#host-roll-harness)
rolls forwards and back between the release a build's `ReeveRollFrom` names and the candidate.

## The full stop

Stop every replica on the previous release, then start the new one. Expect the downtime of one restart.

The full stop is for the two cases outside a build's window: a full-stop release, and a jump from below the new build's `ReeveRollFrom`. A mixed fleet outside the window is unsafe in both directions. A replica of the previous release may write without appending to the change log, and the new build has no backstop that would catch it.

On Helm, set `cluster.fullStopUpgrade: true` for the upgrade, which renders `Recreate` and `OnDelete`. Set it back to `false` afterwards, so the next release rolls.

### How start-up enforces it

Before it migrates anything, a replica reads `reeve_cluster.member` directly, judging leases on the database clock. It refuses to start while any other replica holds a lease, in any state including draining, on a build outside its window.

- The replica's own id is left out, because its row can only be a dead process's. The migration Job and the sweep join nothing and leave nothing out, so a Job started with a live replica's id counts that replica.
- The check runs in the migration Job (`--migrate-only`), in a replica that migrates at start-up and in one that does not, and in `--compilation-sweep`. The operator commands (`--cluster-skip`, `--cluster-floor`) do not run it.
- A fresh database has no `reeve_cluster` schema and no members, so it always boots.
- A build with an empty `ReeveRollFrom` accepts only the identical informational version. A release build `1.0.0` and a build `1.0.0+<build>` of one commit are different builds.

**What a refusal looks like.** The process writes `[window] Refusing to start: Replica '<id>' runs <version> (<state>) and holds a lease; …` to standard error and exits with code 76. It adds nothing to the replica's failure count, so repeated refusals never engage safe mode. The reason and time are written to the replica's `bootstrap.replica_boot_state` row behind the prefix `[window] `. The migration Job and the sweep record nothing. A refusal at the first read has migrated nothing, and one at the floor raise comes after the cluster library's migrations. Either way the replica has not joined, so it causes no split.

**Where you see it.**
- The Cluster tab and the Overview's cluster box list the replica as `Refused` with `Refused to start <time>: <reason>`.
- The alert `cluster.start_refused` (Warning, one per replica) is raised while the replica's latest boot-state record is a refusal younger than 10 minutes. It clears when the replica starts, when a boot failure replaces the reason, or when retries stop for 10 minutes.
- While the latest record is a refusal, `cluster.boot_failing` is not raised for that replica.
- A refused replica is not in the cluster registry, so like any silent replica it holds the clears of the other status alerts until it starts or leaves the missing-replica window. A replica that stopped cleanly leaves the expected replicas 5 minutes after its lease ended. Until then its old id holds the clears, and a new pod is counted when it reports.

**Retries.** The orchestrator retries: Kubernetes restarts the container, and Compose's `restart: unless-stopped` starts it again. A retry is admitted once the old replicas' leases have ended (`Cluster:LeaseTtl`, 30 s, after the last of them stopped). A refusal that does not clear means a replica of another build is still running. Stop it.

**The floor raise.** With `ReeveRollFrom` set, the replica raises the cluster library's version floor to `ReeveRollFrom` after the library's migrations, so no binary below it activates again. A member below it that holds a lease makes the replica refuse with code 76 until that lease ends. That member joined after the first read, or it is this replica's own stale row from a killed older process. A failure of the member read, or a lock timeout in the floor raise, is a boot failure (75). The floor raise also closes two gaps of the exact window: two different builds that both pass the first read before either joins, and an old fenced replica that rejoins after a database failover.

### The migration Job

The chart's migration Job runs before any pod is replaced. With `databaseMigration.enabled` (the default) the Job is a `pre-upgrade` and `PreSync` hook, so it always meets the old fleet and is refused (exit 76), and the upgrade or sync fails there. Neither the Job's backoff nor the sync's retry clears that while the old pods run.

With the Job on, the full stop is:
1. Scale the backend to 0.
2. Wait until every pod has terminated, and for `Cluster:LeaseTtl`.
3. Apply the chart or sync. The Job then finds an empty fleet.
4. Scale back to `replicaCount`.

With the Job off (`databaseMigration.enabled: false` and `databaseMigration.runMigrationsOnStartup: true`), the first start migrates and the update strategy does the stop.

On a mutable image tag with `imagePullPolicy: Always`, any backend pod re-created after a full-stop image is pushed (an eviction, a crash) refuses to start while an old one still holds a lease. It is restarted until the full stop has happened. A published chart version or a pinned image removes the surprise.

### Full stop per deployment

**Helm Deployment.** Set `cluster.fullStopUpgrade: true`, and the chart renders `strategy: Recreate`. On an unchanged tag an upgrade changes no pod template, so run `kubectl rollout restart deploy/<fullname>-backend`, which honours `Recreate`.

**Pools.** A pool of the previous release exits when the stop ends its session with the backend, and its image has no silo
for the clients to reach. The first reconcile of the new build applies each pool's workload with the image of that build,
and the clients connect to its silo once that image runs ([updating the pools](plugin-pools.md#updating-the-pools)).

**Helm StatefulSet (`persistence.plugins.mode: perReplica`).** With `cluster.fullStopUpgrade: true` the chart renders `updateStrategy: OnDelete`. A new chart or image then changes no pod by itself, and neither does `kubectl rollout restart`. A pod takes the new template whenever it is re-created, one that crashed or was evicted included. The full stop is:

```bash
kubectl scale statefulset/<fullname>-backend --replicas=0
kubectl wait --for=delete pod -l app.kubernetes.io/instance=<release>,app.kubernetes.io/component=backend --timeout=240s
# wait for Cluster:LeaseTtl, then apply the new chart or image tag
kubectl scale statefulset/<fullname>-backend --replicas=<replicaCount>
```

The wait's timeout must exceed the pod's 214 s grace period. With the migration Job on, this is the only full stop. With the Job off, deleting every backend pod at once after the chart is applied is a full stop too. `podManagementPolicy: Parallel` re-creates each pod as soon as its predecessor is gone, and a new pod that meets an old one still draining refuses (exit 76) until the old ones have gone.

**Switching the flag.** Turning `cluster.fullStopUpgrade` on or off applies with no patch, under a client-side apply (Helm 3) and a server-side apply (Argo CD with `ServerSideApply=true`, Helm 4) alike. The rolling render owns the `rollingUpdate` fields the API server can default (`partition` and `maxUnavailable`), so the apply that switches to `OnDelete` removes them.

An API server whose `MaxUnavailableStatefulSet` feature is off drops `maxUnavailable`, so Argo CD must compare on the API server. Give the Application the annotation `argocd.argoproj.io/compare-options: ServerSideDiff=true` (Argo CD 2.10 and later, and the [example Application](deployment.md#argo-cd) carries it), or run Argo CD 3.6 or later with `ServerSideApply=true`. Below 3.6, `ServerSideApply=true` alone compares locally, and the StatefulSet stays OutOfSync on such an API server.

**The one refusal.** `only allowed for updateStrategy 'RollingUpdate'` comes from the first server-side apply that turns the full stop on over a StatefulSet that was last applied client-side (Helm 3, or an Argo CD Application without `ServerSideApply=true`). Sync once server-side with the full stop off, and turn it on in a later sync. Where the release itself needs the full stop, pause automated sync first as the next item shows (self-heal would restore the block), then run this once before the sync:

```bash
kubectl patch statefulset/<fullname>-backend --type=json -p '[{"op":"remove","path":"/spec/updateStrategy/rollingUpdate"}]'
```

**Helm StatefulSet under a GitOps controller with self-heal.** The controller owns `spec.replicas` and reverts a manual scale. Pause automated sync first, on the application and on any parent application that would restore it.

- In Argo CD, `argocd app set <app> --sync-policy none` pauses it (or set `spec.syncPolicy.automated.enabled: false`). `argocd app set <app> --sync-policy automated --self-heal --auto-prune` resumes it.
- An Application generated by an ApplicationSet gets its sync policy back from the template. Set `spec.template.spec.syncPolicy.automated.enabled: false` in the ApplicationSet instead, and `true` to resume.
- Do the steps above and re-enable sync, child first.
- Setting `replicaCount: 0` in the values instead also scales the frontend when `frontend.replicaCount` is unset.

A GitOps application that ignores `.spec.updateStrategy` hides the StatefulSet's strategy from its diff. A change to `OnDelete` then reaches the cluster only when something else on the StatefulSet syncs. Remove that ignore entry.

**Compose.** Pass every command the `-f` files the stack runs with.
1. Build and pull the release's images (`docker compose -f … build`, then `docker compose -f … pull --ignore-buildable`). The multi-replica peers run the image `backend` builds and are never pulled.
2. Stop only the backends, leaving the database and Redis running: `docker compose -f … stop backend`, adding `backend2 backend3` with the multi-replica overlay. The pools are workloads, not Compose services: they keep running and wait for a backend.
3. Run `docker compose -f … up -d`, which recreates every service whose image changed. The first reconcile of the new build moves the pools to its image; with the Manual provider apply each pool's artifact again ([with the Manual provider](plugin-pools.md#with-the-manual-provider)).

### Shutdown windows

| Deployment | Stop sequence |
|---|---|
| Compose | The backend stops within 204 s (`Hosting:ShutdownTimeoutSeconds`). The container is killed at 214 s. |
| Chart | `preStop` sleeps 5 s first, so the gateway stops routing to the pod before it stops accepting. The backend then stops within 199 s, and the pod is killed at 214 s, counted from the start of the sleep. |

A stopping replica first finishes the requests it took from peers (5/16 of the timeout), then the cluster library drains. A custom manifest needs a grace period above the sum of 5/16 of the timeout plus `StopBudget` + `ProxyReadTimeout` + 2 x `RenewTimeout` (131 s with the defaults), and a shutdown timeout of at least that sum. The compiled default is 204 s, so only the grace period needs setting. A chart `backend.shutdown` pair below the sum does not render. With the defaults, 191 and 206 are the least that render, and the grace period is checked less the preStop sleep.

### The published chart

Every release tag publishes the chart as an OCI artifact, `oci://ghcr.io/reeve-iot/charts/reeve`, at a version equal to the tag without its `v` (`1.0.0`, or `1.1.0-rc.1` for a release candidate). Its default image tags are the tag's images, so pinning the chart version pins the images too. Only a release moves `latest`, never a candidate. `image.backend.digest` and `image.frontend.digest` name an image by digest instead of by tag. A registry without TLS, such as a mirror you run, needs `--plain-http` (`helm pull oci://… --plain-http`, or an insecure OCI repository in Argo CD).

### Rolling back after a floor raise

A release that gates a change raises the cluster's version floor above the build before it, and a release with a `ReeveRollFrom` raises it at start-up. An older replica then stays `joining` with the readiness reason `activation.version-floor` and never serves (`reeve_cluster_activation_refusals_total{reason="activation.version-floor"}` rises).

If the old build is below the release's `ReeveRollFrom`, there is no rollback: [restore the backup taken before the upgrade](backup-and-restore.md#restoring). Otherwise rolling forward is preferred, and going back is a full stop:

1. Stop every replica of the new build. The floor command refuses (exit 3) while any member holds a valid lease in a state other than `joining`. A cleanly stopped or killed replica blocks it until its lease ends (`Cluster:LeaseTtl`, and a clean stop marks the member draining without ending the lease), so wait and run it again. The check is a read before the write, so a replica that starts, or is still joining, is not seen and does not replace the stop.
2. Lower the floor with the host binary, which does not start the host or join the cluster: `--cluster-floor lower-version --version <X.Y.Z|none> --by <name>`. Pass the old build's plain `X.Y.Z` (the core of its `/version`), or `none` to clear the floor. `--cluster-floor lower-protocol --protocol <N> --by <name>` does the same for the protocol floor. Run it from a one-off container of the backend image with the backend's environment and a `REPLICA_ID` no member uses:

   ```bash
   docker compose run --rm -e REPLICA_ID=floor-cli backend dotnet Reeve.Api.dll --cluster-floor lower-version --version 1.0.0 --by ops
   ```

   On Kubernetes, use a pod from the backend image with the backend's secrets, as the migration Job is.
3. Start the old build. A replica already stopped at `joining` is admitted by its next activation round, without a restart.
4. Accept what the changelog says an older build makes of the data written since. The command lowers a number and undoes no data.

`--cluster-skip` opens, closes or lists change-log skips for an entry no replica can apply. It exits 0 on success, 2 when the library refuses an open, and 1 for a malformed command or an error. A listing from a lagging member may still show a closed skip. Both commands strip control characters from the fields they print. They are described with the other host-binary commands in [running multiple replicas](running-multiple-replicas.md#lowering-a-version-or-protocol-floor).

## Plugin compatibility

A plugin manifest declares the minimum SDK it needs. A plugin with no floor, or one built for another SDK major, is refused in both modes. `Repositories:CompatibilityEnforcement` defaults to `Enforce`: a plugin whose floor is above the SDK this backend provides is not loaded, and the refusal is audited, naming the SDK floor and the SDK this backend provides. `Warn` loads only that case (`sdk_too_old`) anyway. The check runs at install, at reload and at cold start. A reload judges its target before it stops the instance, so a reload the check refuses leaves the running instance running and answers 409 with the reason.

At install, under `Enforce`, an install refuses with `sdk_too_old`, `sdk_major_mismatch`, `sdk_floor_missing` or `target_framework_unsupported` before anything is written: no artifact is fetched, no version pin moves, and the running instance keeps serving its version. Under `Warn` the install proceeds. If the instance's hot reload then fails, what the install reads is what [the table of an install's outcome](../architecture/plugins.md#an-install-reports-one-blocked-outcome-and-requires-restart-only-when-a-restart-could-help) gives.

Auto-update is stricter: `Warn` is an override for an operator's own install. Auto-update judges every release as `Enforce` would, in both modes. It takes the newest release this host can load, and when none newer than the baseline is loadable, it holds the subscription on the newest one. The marketplace page shows the hold as `Needs a newer Reeve backend` (or `Needs a newer .NET runtime`) with Approve disabled. Upgrading the backend releases it on the next sync, and Reject skips that version. A release no upgrade of this backend can run (no declared floor, or built for an older SDK major) is held the same way, and the page says that no upgrade helps; a newer compatible release releases it.

A native plugin instance whose version loaded only because of `Warn` and whose start then throws is faulted as `sdk_too_old`, naming the SDK floor, the SDK this backend provides and the start error. The host does not fall back to an earlier version, because the installation record pins one version and loading another would run code the cluster did not install. Run a backend the version supports, or install a release this host supports from the marketplace page. What an install reads for such an instance is in [the table of an install's outcome](../architecture/plugins.md#an-install-reports-one-blocked-outcome-and-requires-restart-only-when-a-restart-could-help).

A reload the judgement refuses before it stops the instance leaves the running copy serving. [The table of an install's outcome](../architecture/plugins.md#an-install-reports-one-blocked-outcome-and-requires-restart-only-when-a-restart-could-help) holds the conditions.

A plugin's floor, `minSdkVersion`, is derived from the plugin SDK its build resolved. Bumping the SDK raises that floor silently: nothing fails at build or publish, and the plugin refuses to install on a Reeve that provides an older SDK (`sdk_too_old`). A freshly published plugin that will not install on a Reeve that ran it before is almost always this; upgrade Reeve to a release that provides the SDK.

An existing installation does not gain a newly requested permission on upgrade. The new code path is denied until an administrator re-grants it, so a plugin missing a capability degrades to an actionable unhealthy state. A release that newly marks a permission as required parks instead of installing.

Auto-update is opt-in per instance and accepts only strict three-part versions. Following patch releases stays within the same minor, and following minor releases stays within the same major. Neither crosses a major, and a prerelease ranks below its release core, so a stable install is never moved onto one. Auto-update skips a candidate the host cannot run rather than retrying it every sync. A failure never marks the running instance broken: it is audited, the old version keeps running, and the loop continues.

Removing a repository deletes the repository's cached release metadata and uninstalls nothing installed from it. It retires the auto-update subscriptions that follow it (audited as `plugin.autoupdate.unsubscribed`). It is refused while an active update loads from it ([below](#what-give-up-cannot-reach)).

### Hot installs and live swaps

What a hot native install reads is stated once, in [the table of an install's outcome](../architecture/plugins.md#an-install-reports-one-blocked-outcome-and-requires-restart-only-when-a-restart-could-help), in the order the classifier decides. An instance whose start or reload fails at the new version can leave the install with no outcome; its health shows the fault and the recovery sweep retries.

The backend registers the blocks, triggers and alert subscribers of a native plugin from its declaration, so a changed or dropped block needs no restart; the table names the part that can.

**Workflow blocks.** Each replica swaps them live from the installed manifest's declaration when the instance reload succeeded, whatever changed in their shapes. A replica logs one of:
- `blocks swapped live`
- `blocks not swapped: <reason>` (a failed reload or start, which a retried turn can still swap)

A roll turn's reason shows the first. What an install reads and what an instance's badge shows after an activation is stated once, in [the table of an install's outcome](../architecture/plugins.md#an-install-reports-one-blocked-outcome-and-requires-restart-only-when-a-restart-could-help); the replica's log names the failed call. After a start or reload that failed at the new version the plugin's replica outcomes and the log carry `blocks not swapped`, as they do for every outcome of a plugin without instances. A changed or dropped block needs no restart. After a failed reload or start the plugin's blocks, triggers and alert subscribers keep running the code of the version before from its directory while the type list shows the new version, until an activation of the new version succeeds or the backend starts again; the log line and the replica's outcome name the version that was not activated, not the one still running.

**Alert subscribers.** Each replica swaps them in place after its instance reload succeeded. A replica logs `alert subscribers swapped live`, `alert subscribers after restart: <reason>` (a subscriber that could not be built or activated) or `alert subscribers not swapped: <reason>`. An uninstall withdraws the plugin's subscribers on each replica without a restart.

### Anomalous updates

Before any bytes are written, the candidate is compared with the installed version. Any of these makes the install return a conflict listing every anomaly:

- a changed signing key
- a dropped signature
- a changed signer
- a changed artifact name
- a changed plugin type identifier
- a broadened capability set
- a first install with no verified signature

Re-call the install with acknowledgements bound to that exact release, and the server re-verifies hash and signature from scratch. An update that resolves an anomalous candidate parks rather than installing, so watch for parked updates. An unnoticed one freezes the plugin at its old version.

The order is fixed: hash verification, then signature, then acknowledgement. There are no blanket acknowledgements, and a routine update (same key, same names) costs no extra step. The check compares the identity of the signer, which is what a repository or publisher-account takeover changes. Signature bytes differ in every release and are not compared.

## A plugin update that halts

An update's plugin roll reloads one replica at a time. It halts at a turn that fails, a turn that does not finish, or a fault at the new version reported by any live replica, including a replica that entered safe mode after boot failures.

While it is halted, no replica starts a turn, and the replicas the walk has not reached keep running the old version until they restart or something reloads the instance. The update cannot be abandoned. The version is already committed, so a replica that restarts loads the new version, and a restart does not clear the halt. Retry or Give up ends it.

The calls need `integrations.manage` and `workloads.approve`. The update's id comes from `GET /api/workloads/updates?pluginInstanceId={instanceId}`. The roll's settings (`TurnBudgetSeconds`, `TurnDrainSeconds`, `NudgeRetrySeconds`) are in [configuration](workloads-configuration.md#the-plugin-roll).

### Reading where the walk stands

The System status Alerts tab shows the `plugin.roll_incomplete` alert (Plugin update incomplete) on the plugin instance for as long as the roll has not finished. Its message ends with the walk's detail:

| Detail | What it means | What to do |
|---|---|---|
| `{replica}'s turn, {age}` | A turn is running | Wait. A turn still running after `TurnBudgetSeconds` (300 s) halts the walk |
| `waiting for {replica}` | The replica was sent its turn and has not claimed it yet | Wait |
| `{replica} did not run its turn: {reason}` | The replica's reload answered that it could not run, for example an invalid manifest. It is sent the turn again `NudgeRetrySeconds` after each such answer | Fix the reason, or Give up |
| `{replica} has not started its turn` | The replica has been sent turns for a turn budget without claiming one. It does not hear them, or an earlier hung turn still holds its install lock | Restart that replica, or Give up |
| `waiting for the fleet: {k} of {n} replicas live; restore the missing replica or Give up` | Fewer live replicas than the backend cluster has active silos | Let the missing pod come up, or Give up |
| `the backend cluster is not readable: {reason}` | The leader cannot count the active silos. It never finishes on a count it could not read | Check that the replicas reach each other's silo port and that the cluster store answers, or Give up |
| `asking the fleet for fresh reports`, `waiting for fresh reports from {…}` | Every replica is at the new version and the roll is confirming it | Wait. A replica that never answers holds it here |
| `the live replicas run different host builds; waiting for the host rollout (…)` | A host rollout is in progress or stalled | Finish the rollout, or Give up |
| `the row belongs to update {id}: {why}` | Another update of the same plugin type still holds the roll | Let that update end |
| `this replica is stopping; the next leader carries on` | The leader is shutting down | Wait |
| `… could not be read: …`, `the pin could not be committed: …`, `the faults at {version} could not be written: …` | A read or write the walk needs failed. It retries on its next tick | Fix the named cause; for `has no release with an artifact digest`, sync the plugin repository so the release row returns |
| `the halt changed; deciding again` | Another replica changed the halt while this one was writing it | Wait. The next tick decides again |
| `the census is empty` | No replica reported itself to the roll | Wait. It retries on its next tick; if it persists, check that the replicas run |
| `a fault at {version} is not recorded yet: {replica} {reason}; deciding again` | A replica reported a fault the roll has not written down yet | Wait. The next tick records it and decides |
| `halted: {replica} {reason}[; and n more faults at {version}]; halt {haltId}` | Halted | Retry or Give up |

`GET /api/workloads/updates/{intentId}/roll` returns the roll as the walk reads it:
- the current or last turn (`turnId`, `replicaId`, `outcome`, `outcomeReason`, `live`, `released`)
- `halted`, `haltId`, `haltedReplicaId` and `haltedReason`
- the `faults` the halt covers, each with `key`, `replicaId`, `latestSequence`, `count` and `reason`
- `fenceBoundUtc`, and who retried or gave up

It answers 404 for an unknown update, or when the plugin type's roll belongs to another update.

For a native plugin with workflow blocks, the `outcomeReason` of a turn whose activation succeeded ends with what that replica did with them: `; blocks swapped live`. A fallback alone does not fail the turn. An instance call that did not succeed, or that left an instance at another version, fails the turn, and its reason names that call. The replica's log then reads `blocks not swapped: <reason>`.

For an instance whose pool supervisor runs it, the turn's activation asks the pool for the new build and waits up to 80 seconds for the instance to run it. The waits of all such instances of the type share that bound. When the instance does not run the new build in time, the turn fails with a reason that names the version the pool runs (`Plugin instance {id} runs {version} in its pool, not {target}, 80 seconds after the pool was asked for it; its pool supervisor carries on.`), followed by the pool's fault text when the instance stands faulted. The version recorded for a pooled instance leaves out SemVer build metadata (`+…`), so an assembly whose informational version is not the manifest's version shows up in that reason.

A pod stopped during its turn lets the turn finish for up to `TurnDrainSeconds` (10 s). A turn that releases in that time records its outcome, `interrupted` if the stop cut it short, and the walk carries on. A second interrupted turn in one update halts with `two turns ended with their replica stopping`, so two host rollouts inside one update's walk need one Retry.

### A halt on a build the pool refuses

A halt whose faults carry a refusal of the build itself (`declaration_mismatch`, `assembly_not_loadable`, `type_not_found`, `factory_failed`, `preflight_host_type_missing`, `plugin_failed`, `response_too_large` or `malformed_response` as the start of the fault's reason) is a release the pool refuses. Retry does not change that: it acknowledges the refusal, and when every replica then reports the type registered at the target version, the roll ends with the refused version pinned. A release is refused when its declaration does not describe its code, when its factory fails in the pool, or when its assembly does not load. A package made by hand or broken reaches this, and so does a release whose declaration or factory depends on the host's environment, on the hosts where it differs ([declarations](../development/plugin-authoring.md)). An update of a deployment-bearing plugin does not judge the code at the install, so the refusal shows when the roll's first turn asks the pool for the new build. The alert's fix hint says what Retry does and names the way out.

The way out is Give up, then an install of the version the type had before. The give-up reason names the replicas that refused the build and the code each refused it with, and carries the clause `install the version the type had before {version}`, after which the stored error has a further clause, the stage's irreversibility note. Until the update has ended:
- Read the instance's health and the roll's faults rather than assume which code runs. A refused reload drops the adapter session of its workload, so the instance can read Unhealthy. A reload whose judgement could not reach the pool, or overran, has stopped the old copy, and the instance then reads Faulted with the refusal.
- A restart of the replica, or a disable and enable of the instance, starts it at the registered version, which the pool refuses: the instance faults with the refusal and its devices go Offline.
- An install of the previous version answers 409, because the update has not ended. Give up first, and wait for the update to end.

### Retry, once the cause is fixed

```http
POST /api/workloads/updates/{intentId}/roll/retry
Content-Type: application/json

{ "haltId": "<the haltId from the alert or from GET …/roll>" }
```

Retry acknowledges the faults the halt lists and clears the halt, and the walk sends the next turn at once. It answers 409 with a reason when:

- The halt changed since it was read, because a fault was added or a later turn halted. The problem's `currentHaltId` is the halt shown. Read `GET …/roll` again, check the faults, and retry with that id.
- The turn is unreleased: it is still running, or it did not finish and a fence it raised may still stand. The problem's `notBeforeUtc` is the fence bound. For a turn that did not finish, retry after it. A turn still running moves it forward with each renewal, so wait for the turn to end.
- The roll is not halted, the update was given up or has ended, or it is not at its plugin roll.

**A halt from a turn that did not finish** (`did not finish its turn`). Restart the named replica first, if it is still running. A hung turn holds that replica's install lock until its process ends. Without the restart, the retried turn does not start and the detail becomes "has not started its turn".

**A fault that repeats.** Retry means "the cause is fixed". An acknowledged fault that recurs with a higher sequence halts again, and the recovery sweep re-records a persisting one every 60 seconds. The fix hint then offers: fix it and retry, disable the failing plugin instance and retry, or Give up.

### Give up, and fix forward

```http
POST /api/workloads/updates/{intentId}/roll/give-up
```

Give up ends the update where it stands. It answers `given up, unless the update completes first — see its status`, because an update that completes before the walk's next call is not given up. It answers 409 while a turn is live or its fence may still stand (with `notBeforeUtc`), when the roll was already given up, after the update has ended, and when it is not at its plugin roll.

On its next call the roll clears its alert and fails with a reason of one of two forms. After a halt on a build the pool refuses: `given up by {user id} at {time}: {where the walk stood}; pin: committed at {version} | pin: not committed: {error}; the pool refused the build of {version} on replicas {replica} ({code}, …), …; install the version the type had before {version}`. Otherwise, and also after a Retry has cleared the halt's faults: `given up by {user id} at {time}: {where the walk stood}; pin: committed at {version} | pin: not committed: {error}; replicas {replicas} report {version} | no replica reports {version}`, or `which replicas run {version} could not be read` when the reports could not be read. The update ends `RollbackFailed` with nothing undone, and the Alerts tab shows `workload.{id}.rollback_failed` with that reason.

- **Pin committed.** The replicas the walk reached report the new version. Each replica's plugin catch-up applies the pinned version once the update is no longer open, retrying at `Plugins:TypeCatchUpRetryDelay` and doubling up to `Plugins:TypeCatchUpRetryMaxDelay` (15 s to 5 min), with no restart. A replica whose pool refuses the build registers the version and refuses its reload; after a [halt on a build the pool refuses](#a-halt-on-a-build-the-pool-refuses), install the version the type had before, as the reason says.
- **Pin not committed.** The version is not pinned, so no replica's catch-up applies it. The reason carries the error.

To fix forward, start an update to another version; after a halt on a refused build, that version is the one the type had before. The given-up update is terminal, so a new one can start, and it walks the fleet from the start.

### What Give up cannot reach

**A re-published version.** When the update's repository re-publishes the target version under the same number with a manifest this build refuses, the next sync rewrites its release row, and a leader that does not have that version on disk cannot plan the update. The roll's alert stops changing, Give up has no effect, and the leader logs `Could not build the update plan for intent … ; staying in … to retry` on each tick. Restore the version's manifest in the repository and sync it.

**A deleted instance or source.** The host refuses these while the update is active:

| Call | Refused while |
|---|---|
| `DELETE /api/plugins/instances/{id}` | the instance has an active update |
| `DELETE /api/plugins/repositories/{id}` | an active update's module loads from that repository |
| `DELETE /api/resource-indexes/{id}` | the index created a repository an active update's module loads from |

Each answers 409, naming the update. Let it complete, abandon it before its plugin roll, or give it up at its plugin roll, then delete. An instance delete that meets an update of its type being started answers 409 without an update, so try it again. An index sync that stops listing such a repository keeps it and logs that it is kept until the update ends. The first sync after the update ends deletes it.

## Workload consent on upgrade

Whether an update escalates anything is computed on the server by comparing the recorded consented profile with one derived from the release manifest and the resubmitted parameters. It fails closed on a fresh install, a missing recorded profile, an added workload or any derivation error.

The profile has two axes:

| Axis | Covers | On growth |
|---|---|---|
| Security | Workload kind, network mode, privilege flags, capability set, resolved device, message-bus and host paths, and the digest of any raw patch | Parks and asks on any increase |
| Volumes | Volume sizes | Informational. Growth flows through auto-update with a note, which keeps the prompt rare enough that an operator reads the one that asks for host administration |

The image digest is not a consent axis. A new build of a privileged plugin's workload applies with no consent signal. It is visible afterwards in the informational note and the audit trail.

### Consent a host upgrade needs again

A host release can change what an installed workload requires without any plugin update, for example when the workload provider starts to run a workload that binds a device as privileged. The recorded consent does not cover the new requirement, so consent enforcement suspends the workload when the upgraded host boots. It stays suspended, and nothing is lost: its volumes stay. The changelog names a release that does this.

To run it again:

1. Open the plugin's page under Plugins, Marketplace. It shows a *Workload consent needed* notice for each installed plugin whose workloads are held this way.
2. Choose **Review and consent**. The dialog lists what each held workload requires now and what the recorded consent does not cover.
3. Choose **Consent**. This needs `workloads.approve`. A widening code such as `privileged` also needs the `PrivilegedInstall` switch on ([configuration](configuration.md)). The consent is recorded, audited as `plugin.workload_consent.renewed`, and the workload resumes on the next reconcile. If what the workloads require changed after you opened the dialog, the consent is refused. Review it again.

When a workload's kind, network mode or unsupported pod patch changed, the dialog says so and offers no consent. Reinstall the plugin, which reviews and records the full consent.

The same is reachable over the API. `GET api/workloads/consent/{pluginTypeId}` lists the held workloads and the `requirementsFingerprint` of what consenting records. `POST` to the same route with that `requirementsFingerprint` in the body consents. Consenting widens the recorded consent only. It changes no grant, parameter or artifact.

## Alerts raised by an upgrade

| Alert | Raised when | What to do |
|---|---|---|
| `cluster.start_refused` | A replica refused to start beside a build outside its window (exit 76) | Stop the roll and take [the full stop](#the-full-stop) |
| `plugin.roll_incomplete` | A plugin update's roll has not finished | Read the detail ([a plugin update that halts](#a-plugin-update-that-halts)) |

## Rolling a release back

On Helm, `deploy/scripts/rollback-helm.sh` wraps `helm rollback`. Helm restores the chart and values stored with the target revision, so nothing is rendered from your checkout and no values file is passed. The script takes `--revision N` (a positive integer, required), `--release` (default `reeve`), `--namespace` (default `default`), `--dry-run` (the default) and `--no-dry-run`. Any other flag, a flag without a value or a revision that is not a positive integer exits 64. Both modes need a reachable cluster (`KUBECONFIG` or a current `kubectl` context).

1. Read the release history (`helm history <release> --namespace <ns> --max 10`) and pick the target revision, usually the previous one.
2. Run the script in its default dry-run posture. It prints the last ten revisions and runs `helm rollback --dry-run`, which changes nothing: `./deploy/scripts/rollback-helm.sh --release <release> --namespace <namespace> --revision <N>`.
3. Re-run it with `--no-dry-run`.
4. Probe `/health/live` and `/health/ready`. Both must answer healthy.

The script exits 0 on success, 64 on a usage error, 65 when `helm` or `kubectl` is missing, no cluster is reachable or the release history cannot be read (in both modes), and 67 when `helm rollback` fails. `helm rollback` runs no migration Job (the chart declares no `pre-rollback` hook), so a rollback changes the image and nothing in the database.

**It does not revert the schema.** There are no downgrade shims, and no `Down` migration runs. Tables a newer release added must be dropped, and columns it removed re-added, by hand before an older binary starts. The changelog gives the statements where a release needs them. Prefer a restore from backup over a hand-reversal ([backup and restore](backup-and-restore.md#schema-surgery)).

**It does not clean up workloads.** The workloads the orchestrator manages keep running whatever the backend does, so a binary-only rollback leaves them in place. If you remove the orchestrator altogether, nothing reconciles or revokes them, no chart owns them, and they keep the host access they were granted. To clean up:
1. Inventory them by the installation label, never by a reconstructed name.
2. Delete the controllers, services and secrets while retaining the data volumes.
3. Audit the nodes that ran privileged workloads.

**Workload settings.** They live in `integration.workload_settings`, and the pause lives in `core.runtime_settings`. They can also be declared as `Managed:WorkloadProviders` and `Managed:WorkloadOrchestrator` ([workload settings (managed)](workloads-configuration.md#managed-workload-settings)). While either feature is managed (or held by its applied version after a refused hand-back), no workload settings write happens, the pause included. To go back to the rows, restart the replicas without the sections, which copies the active versions into the rows.

## Introducing the cluster Ask key

From this release replicas authenticate the requests they send each other over Redis with a shared key
([authenticating requests between replicas](configuration.md#authenticating-requests-between-replicas)). A replica of
the new release refuses unsigned requests, and the release before it does not sign, so a roll that simply adds the key
fails those requests between old and new replicas until the roll ends. Introduce it in two rollouts:

1. Upgrade with unsigned requests still accepted:
   - Compose: run `./scripts/bootstrap-secrets.sh` (it adds `secrets/cluster-ask-key`), set
     `CLUSTER_ACCEPT_UNAUTHENTICATED_ASKS=true` in `.env`, and replace the backends one at a time as above.
   - Helm: `--set cluster.ask.acceptUnauthenticated=true`. The chart generates the key unless `cluster.ask.keySource`
     names one; under Argo CD create the Secret first (the render's refusal gives the commands).
   - Elsewhere: give every replica `Cluster__Redis__AskAuthenticationKey` (or `_FILE`) and
     `Cluster__Redis__AcceptUnauthenticatedAsks=true`.
2. Once every replica runs the new release, roll out again with the flag off (remove it from `.env`, or
   `cluster.ask.acceptUnauthenticated=false`). Each start warns while it is on.

A single replica and a [full stop](#the-full-stop) need only the key. A host started without one refuses to start
naming `Cluster:Redis:AskAuthenticationKey`; `Cluster:Redis:AllowNoAskAuthenticationKey=true` (Helm:
`cluster.ask.allowNoKey`) keeps the relay unauthenticated.

## Changes that cost the operator something

| Change | Consequence |
|---|---|
| Changing the deployment domain | Every passkey must be re-enrolled. Credentials bind to the relying-party identifier at the authenticator |
| Swapping the Matter bridge to a production attestation identity | Every ecosystem must re-commission. Controllers pin a fabric's vendor identity |
| Losing the bridge's fabric volume | The same, and there is no other recovery path |
| Deleting a plugin instance | Every logical device whose sources all belong to that instance is hard-deleted, with its telemetry, state events, command logs, scene actions, cloud exposures and per-device overrides. A device with a second source only loses that source. This is the destructive plugin operation. Uninstalling the type is not |
| Removing the last instance of a plugin type | The recorded consent grant is dropped, so a re-install asks again. A hijacked plugin cannot reuse an old grant |
| Uninstalling a plugin type | Refused while any instance exists, naming them, and it cascades nothing an instance owns. It removes the installation record, the permission grant, the recorded consent, the on-disk artifact and the registry entry on every replica, so a re-install asks for consent again. Workflows that use a native plugin's blocks stop starting at once (refused with `plugin-uninstalled`: `403` on the library's execute endpoint, `409` on a debug-session start). The request waits up to 30 s (or `Cluster:ActionTimeBudget` when that is shorter) for their live runs and answers `removed`, or `kept` with the runs still going, whose blocks then stay until the restart. It answers `none` for a type without native blocks, and `ended` when a reinstall or a stop ends the wait first |
| Reloading a plugin | Every device it owns is offline from stop until restart. The confirmation lists them |
| Appending a capability-kind value | Values persist as numeric ordinals and are append-only. Inserting or reordering mis-decodes every stored capability descriptor and scene action |
| Changing a Switch gang's Matter export type | The gang changes Matter device type at the bridge. Google Home keeps the type it knows until the device is recreated (Expose off, Resync, Expose on, Resync, then set it up again, which loses its room, name and routines). See [the Matter bridge](matter-bridge.md) |
