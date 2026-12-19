# Plugin host

A plugin is a driver: it owns the translation between one vendor protocol and Reeve's canonical device vocabulary. This
page describes the host that loads, grants, distributes and runs plugins, and the rules that hold that host together
across replicas. Plugins are built and released in their own repositories against the published SDK packages. The
cross-cutting plugin rules live in [constraints](constraints.md#plugins) and are linked here, not repeated.

- What an operator is trusting when they install one: [plugin trust](security/plugin-trust.md).
- Endpoints, manifest fields, refusal codes and settings: [plugin reference](../reference/plugins.md) and
  [plugin distribution](../reference/plugin-distribution.md).
- Writing one: [plugin authoring](../development/plugin-authoring.md).

## A plugin is trusted code

A plugin is a .NET assembly in a collectible assembly load context in the pool process of its type (the pool the type is
placed in, a process that connects to the backend). There is no boundary: it has full trust, as the pool process's
operating-system user, its operator's. That suits arbitrary .NET libraries, native SDKs and raw sockets.

The backend loads no plugin assembly: it builds a plugin's types, blocks, triggers and alert subscribers from
the `declared` section of the plugin's manifest, and the pool process runs the code
([constraints](constraints.md#the-backend-loads-no-plugin-assembly-and-the-manifests-section-is-the-only-source)). The
load context of a plugin keeps plugin and host from coupling by accident and lets a plugin
unload; it is not a security boundary, and the grant facades only prevent accidents
([constraints](constraints.md#a-native-plugin-is-trusted-code-not-a-sandbox)). Network-level controls are the
only real containment for a plugin.

## Type, installation and instance

A plugin type is three things that can disagree:

- Registered: loaded in this replica's plugin registry. Per replica.
- Installed: the installation record in PostgreSQL, cluster-wide and durable. It survives having zero
  instances.
- Instances: the configured instance rows, zero or more per type. An instance runs in the pool its type is
  assigned to, at the host of that pool only.

Installing a type creates no instance. The install adds the artifact, the installation record and the
permission grant; instances are added afterwards, and the install dialogs create the first one as a second
call, so the two steps can fail independently.

### Configuration defaults and the grant's lifetime belong to the installed type

A create fills a required configuration field the request leaves out with the default the loaded factory declares,
because only the server loads the factory and a manifest may declare no schema. A value sent blank is still refused, and
an update is never filled, because it replaces a configuration the client already holds. The server fills the default
because every client would otherwise need the same fix. Deleting the last instance of an installed type keeps its grant
and recorded consent; the type's uninstall removes them, and the type's pool assignment with them. A bundled type,
which has no installation record and is never uninstalled, loses its grant with its last instance and keeps its pool
assignment: a placement is removed only by an uninstall.

Deployment parameters are the caller's alone: an instance added without parameters resolves the author's defaults. The
install's parameters are not copied onto the grant, because every writer of the consent and the rows would have to keep
such a copy current.

### Auto-update and permissions are addressed by the type, and one type has one subscription

Auto-update subscriptions and permission grants describe the artifact, not a configured instance, so both are
addressed by plugin type and are reachable while a type has no instance. A subscription is unique on the
plugin type, with the repository it follows as an ordinary column: two instances of one type
cannot run different versions, so one type cannot follow two sources. Only an uninstall retires a
subscription. A re-subscribe re-points a surviving subscription at the repository the installation record
names and leaves the version baseline alone.

Approving a parked, deployment-bearing update for a type with no instance demands `workloads.approve`: the
escalation diff is addressed by instance and an approve records the consented profile, so a diff that cannot
be computed fails closed rather than passing as an all-clear.

## Grants

A manifest declares permission codes, a device-type scope and an outbound host allowlist; the operator grants
a subset. Enforcement reads granted only, re-clamped to requested at build time,
and every gated capability is a sub-interface that is simply absent when its code is not granted
([clamping](constraints.md#granted-is-clamped-to-requested-and-the-code-set-is-closed),
[present or absent](constraints.md#capabilities-are-present-or-absent-never-nullable)). A plugin always
reaches its own devices. Reaching another plugin's devices needs both a permission and a device-type scope,
where an absent or empty scope means all types and an operator narrowing a requested set down to nothing
means deny. The vended HTTP client is the only gated network path
([constraints](constraints.md#only-the-vended-http-client-is-gated)).

### Grants are keyed on the plugin type, and a required permission blocks the install

A grant row is keyed by repository and plugin type and shared by every instance of the type, so consent is
captured once per type and a second instance neither re-asks nor clobbers it. An in-place update reuses the
existing instance row and keeps its enabled state. A code the manifest flags as required must be present
when a grant is first created, or the create is refused; a plugin that cannot work without a capability never
reaches a half-installed state that reports unhealthy forever. Editing a grant applies a transition rule:
removing a currently granted required code is refused, while a save that leaves an already-missing one
missing is allowed, so grants that predate a requirement stay editable. Mark a code required only when the
plugin cannot start without it.

### A provisional grant fails closed

When the repository identity of a grant cannot be resolved while starting a running
instance, the component receives an empty grant until resolution succeeds; falling back to the manifest's set
during an outage could exceed a narrowed or revoked grant. The `plugin_grant` convergence retries provisional
triggers and instances and re-arms or reloads them on the resolved grant. A configuration or repair flow that
cannot resolve its grant also runs on an empty grant; it has no running snapshot to retry, so its next attempt
resolves afresh. A start that ran provisionally after the last grant generation's walk ended is corrected only
by a later grant generation: that case needs a database fault between two reads and fails closed.

### A permission change reloads the plugin's instances

A facade links its capabilities once, at instance start, so a grant change is applied by reloading what it
would have changed. The serving replica writes the row; the `plugin_grant` generation reaches every replica,
and each reloads its own instances of that type whose facade holds a grant that no longer resolves to the
row. The comparison (resolve the row again, compare with what the facade holds) is the whole mechanism and is
the same on the writer and on a peer, so a no-op change reloads nothing. A plugin
alert subscriber carries the grant its facade was built from and is compared the same way: the subscriber is rebuilt by the pass itself, and a rebuilt
slot of a pooled type gets a new pooled subscriber on the new facade, whose scope opens at its first ensure. The
convergence passes again at doubling intervals until one finds every facade, trigger and subscriber agreeing,
so a refused or failed reload is issued again; while the grant row cannot be read, no pass reloads anything.

The change is in effect on a serving replica once the write is acknowledged, because a facade that disagrees
with the pinned grant row is not dispatched to
([constraints](constraints.md#a-facade-built-from-a-grant-is-re-checked-against-the-grant-row)). A removed
code reloads every instance of the type cluster-wide, so a plugin that keeps in-memory work across a grant
change loses it, as at any reload. The grant is not checked on every capability call: that would put a
database round trip on the plugin call path and still could not recall a capability already handed out through
an open handle.

### During a setup wizard the facade is built from the requested set

A setup wizard runs before any instance row exists, so the host builds its facade from the *requested*
permission set, which lets a connection test use capabilities the operator is about to grant. The issue
registry is inert in that facade, because there is no instance to attach an issue to.

## Artifact identity, signing and anomalies

What the operator is deciding at each of these steps is on the [plugin trust](security/plugin-trust.md) page.
The install order (hash, then signature, then anomaly acknowledgement) is fixed
([constraints](constraints.md#the-install-order-is-fixed-and-non-bypassable)).

### Artifact identity is verified by content, not by name

The backend resolves an installed plugin's entry assembly from the manifest persisted into the install
directory, never from a filename pattern, so authors keep their own artifact names. The artifact must be a
genuine managed assembly and the fetched bytes must match the declared hash; the backend builds the type from the
manifest's declaration and loads no plugin assembly. An assembly that
declares factories but no registration is refused at install instead of installing and contributing nothing.
Artifacts are streamed, hashed and extracted under path-containment and size caps. Every entry path, hash,
signature and floor is read through one resolver
([constraints](constraints.md#a-plugins-entry-hash-signature-and-floor-come-from-one-resolver)).

### Signing is opt-in over the artifact hash, and the trusted key list is global

A manifest may carry an ML-DSA-65 signature over the build's file-listing digest, or a single file's hash, together with the manifest's digest. Verification always runs and its outcome
(verified, unsigned or failed) is always recorded on the instance; the enforcement setting decides only
whether a non-verified install is refused. Operators trust publisher keys in one global list, and an active
key there verifies releases in any repository, including ones added later. A per-repository pin is exclusive:
while it is set, the global list is not consulted for that repository. A key an index advertises lands in
separate proposed columns and verifies nothing until an operator compares the fingerprint and accepts it.
Revocation is soft, so who admitted a key stays answerable.

### An anomalous update stops and asks; a routine one does not

Before any bytes are written, the candidate is compared with the installed version for a signing-key change,
a dropped signature, a changed signer, a changed entry assembly, a changed plugin type id, broadened
capabilities, or a first install with no verified signature. Any of these makes the install return a conflict
listing them; the operator re-calls with acknowledgements bound to that exact release, and the server
re-verifies from scratch. The invariant compared is the signer's identity, never the signature bytes, which
differ in every version. A routine update costs no extra step, or the mechanism would be ignored. An
auto-update subscription that resolves an anomalous candidate parks awaiting approval and installs nothing; an
unnoticed park freezes the plugin at its old version.

## Distribution

A plugin ships as an OCI artifact or as a release asset; OCI is the primary channel. The pull verifies the fetched blob
against the digest declared in the manifest, and that digest is the integrity anchor: an OCI plugin is never refused on
signature grounds, but its signature is still verified and recorded, because signature status describes the artifact and
not the transport.

A publisher index is its own entity listing, per entry, the resource type, source, latest version, digest and
an optional yanked flag. One credential attaches to the index, only when its host and port match the index URL's (the GitHub hosts count as one),
and is inherited by its children, where the repository token rule decides each request; a priority
field decides between indexes. An index carries metadata only, so it can be public while artifacts stay
private, and a public index listing private resources reveals that they exist. A compromised index can point
at a bad artifact; the defence is transport security plus digest verification.

### An index entry outranks a standalone repository of the same resource

When an index lists a source an operator already added as a standalone repository, the index adopts that
repository row instead of creating a duplicate, and releases it back to standalone if the index is deleted.
A duplicate row would list the resource twice; deleting the standalone row would let an index deletion
silently remove an operator's own repository.

### Marketplace search matches prefixes

Marketplace search builds an AND-joined prefix full-text query (`term:*`), because the box searches as the
operator types and a whole-lexeme query never matches a partial word. Operator characters typed by the user
are neutralised, and an empty query matches nothing.

## Version compatibility

### A plugin's floor names the SDK, and one rule judges it

A plugin does not depend on an application version. It depends on the plugin SDK, the packages it compiles against
(`Reeve.PluginAbstractions`, `Reeve.Contracts`, `Reeve.PluginAuthoring` and the protocol libraries), which are released
from [the SDK repository](https://github.com/reeve-iot/reeve-sdk) on their own version line. A manifest's build carries
`minSdkVersion`, the lowest SDK the build runs on. `pack` writes it as the higher of the committed floor and the
`Reeve.PluginAbstractions` version in the build's `deps.json`, so the floor follows the SDK the plugin was built
against instead of a number someone remembers to bump. Bumping the SDK package raises a plugin's floor without failing
anything at build or publish: the plugin refuses a Reeve that provides an older SDK. A plugin has no application
version range: a manifest that declares `minSdkVersion` beside `minBackendVersion` or a `compatibility` block is
invalid.

The host provides one SDK version, `ReeveSdkVersion` in `Directory.Packages.props`, which pins every SDK package the
host references. The version the running host reports is the informational version of the `Reeve.PluginAbstractions`
assembly it loaded (`IHostRuntimeVersion`). The system status API returns it as `sdkVersion` and the status page shows
it beside the application version.

A build with floor `M` runs on a host that provides SDK `H` when `H.Major == M.Major` and `H >= M`. The SDK's
`SdkCompatibility.Judge` decides it, and every place that judges a floor calls it: the install, the reload, the load,
and the auto-update gate. Otherwise the build is refused with one of three reasons:

| Reason | When | Does upgrading Reeve cure it |
|---|---|---|
| `sdk_too_old` | `H < M` in the same major | Yes, a release that provides SDK `M` |
| `sdk_major_mismatch` | the majors differ | Only when `M.Major > H.Major`; otherwise the plugin needs a release built for SDK `H.Major` |
| `sdk_floor_missing` | the build declares no `minSdkVersion`: it was built before the SDK split | No, the plugin needs a release built on the SDK |

Whether an upgrade cures a refusal travels with it, and an auto-update hold persists it: a plugin built for a newer
SDK major is released by an upgrade of Reeve, and one built for an older major or without a floor is not.
`Repositories:CompatibilityEnforcement=Warn` loads a build refused as `sdk_too_old` only. A major mismatch and a missing
floor are refused in both modes, because the members a plugin binds may not exist. The assembly version of every SDK
assembly is `{major}.0.0.0`, so the runtime binder never refuses a plugin inside one major, and this rule is the only
place the compatibility of a plugin with the host is decided. A build whose floor is below, or in another major than,
the SDK recorded in its signed `deps.json` is refused with `sdk_floor_below_build` once its signature verifies.

The application version has its own role. `<Version>` in `backend/Directory.Build.props` is the host version: the line
`ReeveRollFrom` and the rolling window are measured on, and the version a widget's or blueprint's own range
(`minBackendVersion` on a widget, which drives the gallery's compatibility filter) is checked against. Adopting a new SDK
major is an application minor release. The Matter bridge protocol library under `services/adapter-protocol/` imports the
host's `Directory.Build.props`, so a build without `-p:Version` stamps it with the host version. The gate parses SemVer
build metadata away, but a prerelease label sorts below the bound, so a release candidate of `X.Y.Z` does not meet a
range that starts at `X.Y.Z`. The parser refuses a fourth dotted part.

### One artefact carries one build per target framework, and the host picks at load

An OCI manifest lists its builds in `builds`, one per target framework, each with its own entry hash,
signature and minimum SDK version; a build's files are the `<tfm>/` directory of the layer. What belongs
to the plugin (identity, entry DLL name, signer, permissions) stays top-level. At every load the host picks
the highest framework not above its own runtime major whose floor it meets, and refuses the plugin, at install
and at every load, when no build fits; a manifest without `builds` is read as a list of one. Every build is
signed separately by the same key. A DLL inside a version directory is admitted only through the manifest that
owns it, so an install is verified in a staging directory outside the plugin roots and a refusal never leaves
files a glob could load.

### `pack` holds a build to the versions its framework provides

`reeve-plugindev pack` ([the SDK repository](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md))
refuses a build that references a host-shared framework assembly at a higher version than that framework's targeting
pack supplies, and names the package that pulled it in; a host provides a framework assembly at its framework's
version, so such a build would fail at load. Reeve's own host-shared assemblies, such as `ReeveWorkflow.Abstractions`,
version on their own cadence, are governed by the SDK floor and are not checked.
Comparing every host-shared assembly's major with the framework major would refuse every build for the older framework
as soon as the first Reeve assembly reached a new major, so it is not done.

## Install convergence across replicas

Each replica owns its install root ([constraints](constraints.md#each-replica-owns-its-plugin-install-root)),
and the cluster shares the installation records in PostgreSQL and one copy of each artifact in object
storage. A type's registry writes happen inside the `plugin_type` generation's swap
([constraints](constraints.md#plugin-type-registry-writes-happen-inside-the-swap-under-the-types-gate)).

### The artifact is stored in the cluster before the installation is recorded

An install puts the verified artifact into cluster object storage, keyed by its content hash, before it
commits the installation record, so a record always names an artifact some replica can obtain. The reverse
order would produce records nothing can repair, while an object nothing names is reclaimable. Orphan objects
are therefore possible, and they are deleted only by digests known to be finished, never by sweeping the
namespace. A failed put is a retryable refusal, and an artifact larger than the active storage backend's
per-object cap is refused before download.

### Installs reach peers through the installation record, and the deferred work retries itself

The installation record, not a bus message, carries an install to every replica. The `plugin_type`
generation's deferred work retries what it could not finish (a pull cut off by a slow node, a transient fault,
a busy lock) after a growing wait, until it succeeds or a newer generation replaces it; generations come only
from writes, so without its own retry one fault would last until an unrelated write or a restart. A record
written after a failed reload on the origin still reaches the peers, so a native version whose reload failed
there is applied on every peer at once: each peer loads the type, and the host of the pool reloads the instances. A
plugin without workloads has no staged rollout.

### Uninstall convergence requires a tombstone

A replica deletes and evicts a loaded install-root type only when the type's normalized id has a durable
uninstall tombstone and no installation record. The tombstone is written in the same save that deletes the
installation rows and cleared by the next write of an installation record. An absent row alone is not
evidence: it is the state of a development drop and of plugins a workload plane uses that the type sweep does
not inspect, and acting on it would delete a live plugin. The `plugin_type` generation hands each tombstoned
type to every replica's sweep, which protects in-flight installs and re-reads the tombstone under the locks
before it deletes; a replica that missed the uninstall converges at its next generation and by its own
retries. Artifact and manifest timestamps are compared with the tombstone time, so copied files that kept
older timestamps can be removed, and a filesystem clock ahead of PostgreSQL can preserve an artifact for
operator review. Two observations of an absent row would not be enough either, because the second can
still delete a live artifact whose record never existed.

### An uninstall retires a native plugin's blocks once no live run uses them

Each replica retires an uninstalled native type's workflow blocks when it evicts the type: the serving replica inside
the request, a peer in its uninstall sweep. Both do it under the type's activation gate, so a pooled type's parts
registration either commits before the retirement lists the blocks or is refused after it; the type's owner is forgotten
before the retirement begins, which keeps that order true on its own. From that moment the replica's start admission
refuses a `Manual` or `Trigger` start whose version, or a workflow it calls, holds one of the blocks (code
`plugin-uninstalled`, the message naming the plugin; `403` on the library's execute endpoint, `409` on a debug-session
start); a sub-workflow start is admitted, because its root run was admitted earlier.
The replica then waits up to 30 s, or `Cluster:ActionTimeBudget` when that is shorter (the request is a writing
handler), for the live runs that use the blocks: state rows in any status that is not terminal
(`Pending`, `Running`, `Sleeping`, `Waiting`, `Suspended`) whose own version, or any version their pins name, holds a
block id; a run whose pins cannot be read counts as using them (`ILiveRunsUsingBlocks`). A parked run is among them:
the workflow library begins a state row for every run when a state store is configured, as Reeve's is, and parks it
`Suspended`, so parked suspensions are not counted on their own. The count is read from the database, so every
replica judges the same runs. At zero it removes the plugin's block ids, owner-checked and under
the type's activation gate, and the ledger stops counting the blocks against the restart verdict. Otherwise the
blocks stay until the restart, the refusal stays with them, and the runs still going are reported. The wait runs
outside the sweep's locks and the type's gate, which it takes only for the removal, so a peer's sweep does not hold
them for the wait. A second uninstall of the type during the wait joins it and gets the same outcome. A
reinstall ends the retirement and its refusal when its registration starts, and forgets the uninstall's
outcome; that activation then decides about the blocks as any update does. Each replica keeps its outcome in its runtime records
(`blocks retiring`, `blocks removed`, `blocks kept until restart`) and publishes it in its state report, which a
type with a block outcome gets even without instances or after its uninstall; the report carries the result, the
count of runs still going and the reason, not the runs. The serving replica answers the uninstall with its own outcome
to a caller that asks for it (`Prefer: return=representation`, allowed by the CORS policy): `none` when the type had
no blocks, `removed`, `kept` with each run's id, workflow and status (and a reason when
the runs could not be counted), or `ended` with its reason when a reinstall or the replica's stop ended the wait first;
any other caller gets `204`, the plain acknowledgement. The web dialog stays open on
the answer: a success note for `none` and `removed`, a warning for `kept` that lists the runs with links, says new
starts are refused until the restart and links to every live run of the plugin, and a note with the reason for
`ended`. The audit row `plugin.type.uninstalled` commits in the uninstall's own save, so a caller that goes away
during the wait loses only the answer; the retirement goes on without the request. A start admitted on a peer that has not begun retiring yet is
counted by the others' wait; one that slips past a replica's zero reading fails at the block or is abandoned on
resume, as such a run is after a restart.

### Versions are pruned after an update, and a type without an installation record is not loaded

An update, once it has taken effect, keeps its target, the version it replaced and the highest version below
the replaced one, on the volume and in the object store, and deletes the rest: three versions leave a rollback
and a roll back from it. Each replica prunes only its own install root at the end of its own turn, waiting for
the in-process install gate within a budget and taking no cluster lock. The shared object store is pruned once,
when the roll reports every live replica at the target (an in-place install prunes after its record commits),
under the cluster install lock and the update-start lock in the order an install takes them. A digest that any
record, kept version or other release names is never deleted, because a replica that restarts downloads the
version its record names. A pass still blocked when its budget ends logs a warning and deletes nothing.

A version directory is kept while this process still uses it, whatever the records say: when it holds the assembly of
a running instance, of a registered pooled type, of the current owner of a pooled type's blocks, trigger types and alert
subscribers, or of an open scope, the pruner leaves it and logs that it kept it
([version retention](../reference/plugin-installs.md#version-retention)).

At boot, a type whose directories sit in a separate install root with no installation record is not loaded and
its files are removed, so a half-finished or hand-copied drop never runs; an unreadable record table fails the
boot. Directories already on disk are not swept at boot, because a boot cannot tell a replaced version from an
old one.

### Installed artifacts missing from the artifact store are stored by a leader-owned pass

An installation record whose digest names an object no backend holds is repaired by one leader-owned pass that runs when
its unit is assigned and every six hours. It obtains the artifact (from this replica's disk where the artifact is the
entry asset, from the repository otherwise) and stores it; it is leader-owned because it downloads. The pass never
rewrites a record: a record is never re-pointed, even where its release row names other bytes, because the record is the
only witness of what was installed. A version move the orchestrator commits against a release row without a valid digest
is refused, so a record never loses its snapshot at runtime. For an OCI plugin whose repository has been deleted no copy
is possible, because the artifact is the layer blob and cannot be rebuilt from its extracted directory.

### An install reports one blocked outcome, and *Requires restart* only when a restart could help

An install that leaves the committed version inactive on the serving replica reports exactly one of three outcomes:
*Requires restart*, *Backend too old* or *Rejected*. One classifier reads the activation of the replica that served the
install, which is built from the results of the activation's calls, and it decides in the order of this table. The first
row that matches is the answer.

| The activation | The install reads | The instance's badge | Where the cause is named |
|---|---|---|---|
| A call failed with a reason that begins `sdk_too_old` (the backend provides an older SDK than the build's floor), carries a major mismatch that a newer Reeve cures, or begins `target_framework_unsupported` (the build targets a .NET major the backend does not support) | *Backend too old* | That reason | The response (`hostUpgradeReason`), the badge and the replica's log |
| A registration, start or reload was refused and the refusal repeats on boot | *Rejected* | The refusal's text | The response (`artifactRejectedReason`), the badge and the replica's log |
| The activation failed with no host failure, and every call that did not succeed is a start or reload that failed at the target version or that waits for a pool, such as a failure in the plugin's own code, a saved secret that cannot be decrypted, a type id that differs from the manifest's, the pool's refusal of the instance id (`previous_copy_running`, `instance_exists`), a native assembly that is missing, a start or reload refused for a missing egress proxy address (`egress_proxy_not_configured`), a start or reload that met no pool, or whose pool's session ended during the call, or whose describe overran its budget (the pool comes back without a restart of the backend, and the replica retries the start) | No outcome | None; the badge is cleared | The instance's health and the replica's log; for a reload refused for the address, whose running copy keeps its status and is not marked faulted, the instance's occurrence at the target version and the replica's Information line |
| It succeeded, and a part answered after restart (alert subscribers) | *Requires restart* | `Version <v> is registered, but some of its parts load only after a restart. (<parts>)` | The badge and the replica's log |
| It succeeded otherwise | None | None; the badge is cleared | Nothing to name |
| Anything else: a call failed for another reason (a refusal that does not repeat on boot, such as `manifest_missing`), a call left an instance at another version, or the activation was cancelled or interrupted | *Requires restart* | "Native plugin updated but could not be loaded without a service restart." when the instance's own start or reload fell short, otherwise "Native plugin updated, but its type could not be registered without a service restart." | The replica's log; the response carries only `requiresRestart` |

The table is the road without a workload. An update of a type with a workload is answered 201 with an intent and no
outcome, and the pool judges the release when the roll's first turn reloads an instance; a refusal of the build there
shows as the faults of the halted roll (`plugin.roll_incomplete`, the roll's `faults`) and as the instance's health
after a restart, not as *Rejected* on a response, and the instance's badge is not written, because only the serving
install writes the markers. See
[a halt on a build the pool refuses](../operations/upgrading.md#a-halt-on-a-build-the-pool-refuses).

A refusal that repeats on boot is a registration the next boot would repeat, the pool's verification of the build
against its declaration, or the manifest's selection of the build, at a start or at a reload; a kept verification
refusal is per process, and `plugin_failed` and `factory_failed` are among the judging codes, so a restart is not a
promise. The selection of the build does not repeat on boot when it finds no manifest that owns the assembly
(`manifest_missing`), cannot read the entry file, has no signing information available, or meets a signature rejection
that names no rejected version, as a key that is not configured does; the table's last row reads such a refusal as
*Requires restart*. A reload that the judgement refuses before it stops the instance leaves the old copy running until
that copy stops for any reason; its next start is at the new version and meets the kept refusal. When the judgement
could not reach a pool or was not answered within its budget, the old copy is stopped and the new copy's start verifies
the type again: the answer depends on that verification, and it is *Rejected* with no copy running when the start meets
the verdict. A failure that carries no version is not a failure at the target
version. A failure that carries a pool, because the start or reload met no connected pool, the pool's
session ended during the call or the describe overran, is taken as succeeded and the verdict asked again, so it alone
asks for no restart and the instance's health names the pool and the cause.
The classifier reads the call results, not the activation verdict: once the replica is stopping the verdict turns every
non-ok result into an interruption, so a floor or a repeating refusal would read as a restart that could help.

The pool describes the workflow blocks, workflow triggers and alert subscribers of a native type and the backend
registers them from the declaration, so of the parts only the alert subscribers' replacement can answer after restart.

The table is the serving replica's. A type is classified once per instance: each instance's badge is its own
row, and the install response reads the most severe of them (*Backend too old*, then *Rejected*, then *Requires
restart*). A plugin
without instances has no badge: the response and each replica's log carry the outcome. A replica applying the install
from a peer builds its own activation, which can carry a host failure too. Rolling the
deployment converges the replicas.

At most one of `RequiresRestart`, `HostUpgradeReason` and `ArtifactRejectedReason` is set, on the install response and
on the instance badge, so no surface reconciles a restart promise with a deterministic refusal. The markers live in
memory on each replica, and a successful start of the instance clears them. Only the install path of the replica that
served the install writes *Requires restart* and *Rejected*. A peer's activation writes neither: a surface reads the
serving replica's markers and a peer's would flap. A start or reload on any replica, at an install's activation, at boot
or in the recovery sweep, can write *Backend too old*, as the first row of the table says.

The write that registers a native factory also replaces its matchers in the index.

Workflow blocks are swapped live on each replica. The hot registration reads the blocks the new manifest declares and
the pooled parts registrar builds a factory for each; the replica compares them with nothing it has registered, so a
changed shape, a dropped block and a new id all take effect at once. When the activation's calls answered at the target
and no host failure cut it short, one registry write after them replaces the plugin's block set and the ledger records
the blocks at the new version, so the swap leaves no part kind behind. Otherwise the blocks stay until an activation of
the version that succeeds or the next boot (`blocks not swapped: <reason>`). A host failure or a call that did not
succeed fails the activation; the table above says what the install and the badge read then. The plugin's replica
outcome (`blocks not swapped: <reason>`) and the log name the failed call. Until an activation of the version
succeeds or the backend starts, the type's blocks, triggers and alert subscribers keep running the code of
the version before from its directory while the type list shows the new version, and the log line and the replica's
outcome name the version that was not activated, not the one still running. A swap that the registry refused some ids
for names them (`blocks swapped live, except …, which the block registry refused`), for an id another owner holds or a
block that is not an action. A plugin that exports only blocks counts as registered at the new version once they are
swapped, and a first install's blocks register at once. Each replica logs its own outcome and keeps the last one in its
runtime records and in the state report it publishes, on every door, an uninstall clearing it. A type is reported while
it has instances or a block outcome (the last update's or the uninstall's), and once more when its last outcome is
cleared, so a plugin without instances is reported too; The plugin's admin page reads the serving replica's records and
the peers' last reports for every counted member (`GET api/plugins/types/{id}/replica-outcomes`); a replica that does
not serve the route answers `404`, and the page says the outcomes are not available there. The page reads them again
every two seconds while a retirement waits for live runs, and for up to a minute from each new disagreement among the
reporting replicas (one recorded the uninstall and another has not yet, or their last updates name different versions),
since a peer's outcome arrives with its next report. A retirement outcome carries the block ids the replica retired, so
the executions list's plugin filter finds the runs a peer's kept blocks serve after this replica removed or never loaded
its own. A roll turn's reason carries the outcome only when the turn's activation succeeded.

Alert subscribers are swapped in place after the same instance calls. The hot registration reads the subscriber types
the new manifest declares; when the calls answered at the target and no host failure cut the activation short, the alert
bus builds a subscriber for each type on the plugin's current grant and, after the activation's registry commit, swaps
each of the plugin's slots in place under its lock, adds a slot for a new type and withdraws the slot of a dropped one,
so an alert reaches the old or the new subscriber and never neither. The ledger then records the kind at the new
version, and a plugin with blocks and a subscriber that both swap needs no restart. A subscriber that cannot be built or
activated leaves all the plugin's slots as they were (`alert subscribers after restart: <reason>`), a failed call or
host failure leaves them too (`alert subscribers not swapped: <reason>`), and the outcome is recorded and reported like
the block outcome. A replaced or withdrawn subscriber's facade is disposed once the deliveries in progress on its slot
end, waited for at most 30 seconds. An uninstall withdraws the plugin's slots on every replica that removes the type.
The subscribers of a native type are slots built from the manifest's declaration, and a retired slot's scope in the pool
is closed before its facade is disposed ([the backend delivers an alert to a pooled subscriber through its
slot](#the-backend-delivers-an-alert-to-a-pooled-subscriber-through-its-slot)).

### A move reports

A move of a type from one pool to another has two roads with different rules. The request that assigns the type refuses
before it writes, and the table's first block lists what the request answers, in the order of the checks: the first
check that fails is the answer, the assignment is not written and nothing stops. The convergence that follows a written
assignment does what a reload does, with the assigned pool as its target, and the table's second block lists what it
reports per running instance. The third block lists what is cut while a type moves.

| Where | What was found | What it reports | What follows |
|---|---|---|---|
| The request | The feature `plugin-pools` is managed by the declaration | `feature_managed`, 409 | Nothing is written and nothing stops; the capability switch and the permission are not asked |
| The request | The capability `plugin-install` is switched off | The refusal of the capability switch | Nothing is written and nothing stops; the permission is not asked. Rotating a pool's token and deleting a pool do not check the capability |
| The request | The caller lacks the permission `integrations.manage` | The refusal of the permission | Nothing is written and nothing stops |
| The request | The type was uninstalled, or has neither a state entry nor a registration | The type is not found, 404 | Nothing is written and nothing stops |
| The request | The type is installed, and this replica does not hold it registered at the installed version | `type_not_offered`, 409; the text names the installed version and sends the operator to the type's registration record and its instances; the route does not read the cause | Nothing is written and nothing stops |
| The request | The type is not a native type that runs in a pool | `type_not_pooled`, 409 | Nothing is written and nothing stops |
| The request | The pool has no row of `plugin_pools` | `pool_unknown`, 404 | Nothing is written and nothing stops |
| The request | The assignment already names the pool | The request is answered, 204 | Nothing is written, nothing is verified and nothing stops. A type with no row is assigned like any other: the pool verifies it and the save writes the row, which starts the type's waiting instances on every replica |
| The request | The host is clustered and this replica holds no session of the pool (`IPoolHostRule`) | The request is forwarded to the replica that hosts the pool (`pool.assign` of [the type forward](cluster.md#a-call-for-a-type-of-a-pool-another-backend-hosts)). The host runs the grace and egress checks of the two rows that follow, the verification and the write under the acting user and answers with its own refusals, each with its own status. `not_pool_host`, 409, before the grace and egress checks and only when the host table is not known, names no host for the pool, or names a host that has no process or is this replica; the text names the pool and the type, and says that the pool is hosted by a replica it names, that no replica reports the pool now (check that the pool's host is running with its token, then try again), or that whether it is connected cannot be told now (`PoolHostRefusals.AssignmentRefusal`). The host answers `not_pool_host` itself when it lost the pool's session between the forward and the verification | The forwarding replica writes nothing, verifies nothing and writes no audit entry; the host does all three, so the request is answered as on a backend that is not clustered. The grace of the type's current pool is read by the host from its own sessions and the forwarding replica does not read its own, so a move made while another backend holds that grace can run the instance in two processes for at most one grace (30 seconds with the default heartbeat), which shows as a short double device connection that the grace ends |
| The request | The pool the type is assigned to had its session end less than one grace ago ([the grace](#one-session-per-pool-the-slot-and-the-grace)), the stretch in which the gateway answers `pool_already_connected` | `pool_in_grace`, 409; the text names the pool, says its instances are freed one grace (30 seconds with the default heartbeat) after its session ended and tells the operator to try again then | Nothing is written and nothing stops. The old process may still hold the instance until the backend frees it, and a start in the target pool before that would run the instance twice |
| The request | The host has no egress proxy address (`Plugins:Pools:EgressProxy` is not set), and the type's effective grant holds `http.outbound`: the type's requested permissions limited by the stored grant, resolved without building host services | `egress_proxy_not_configured`, 409; the text names the type and the pool and tells the operator to set the section, restart the backend and try again | Nothing is written and nothing stops; the pool's connection is not looked at |
| The request | The pool has no published replica | `pool_not_connected`, 409; the text says the pool is "not connected" | Nothing is written and nothing stops |
| The request | The type's assembly cannot be read on this replica, or its build cannot be listed or offered to a pool | Not a refusal of the pool: the request fails with `PluginFilesUnreadableException` (`plugin_files_unreadable`, 409), whose text says what is wrong with the build's files; a text that names a file names it by its path within the build, never a directory of the host | Nothing is written and nothing stops |
| The request | The pool's verification of the type refuses the build (a verdict) | `verification_refused`, 409, with the verification's problem text, which ends with the pool's name and with the sentence that says what ends the kept refusal | Nothing is written and nothing stops. The refusal is recorded as every refusal of a verification is, each naming the pool: the Error log, the occurrence on the type's registration and the audit `plugin.load.rejected`. It is kept for that pool. The type's blocks, triggers and alert subscribers are not withdrawn, because the type serves in its own pool. The occurrence is keyed by replica, incarnation, subject and version, without the pool, so refusals of one version by two pools show as one occurrence with the summed count and the reason of the pool that refused last; nothing clears the occurrence until the backend's process restarts, and the kept refusal ends when the type is registered again, when it is released, when a later verification of the same file and declaration passes in the same pool, or at the backend's restart; a restart of a pool's process, the default pool's included, clears no refusal |
| The request | The verification call to the pool failed: the pool was not connected (`pool_not_running`), its session ended (`session_ended`), the describe overran its deadline, or the pool answered the call with a failure that is no verdict (such as `busy`, or `plugin_files_unavailable` when it could not fetch or check the build's files) | `pool_not_answering`, 409, with the failure's text | Nothing is written and nothing stops |
| The request | Another request wrote the type's assignment between this request's read and its save: the same type was assigned for the first time, or the row was moved or removed | `assignment_changed`, 409 | Nothing is changed by this request and it writes no audit entry; no lock is taken and nothing is retried, the operator reads the assignment and tries again |
| The request | The pool was deleted between this request's read and its save | `pool_unknown`, 404 | Nothing is written and no audit entry is made |
| The convergence, per running instance | The assigned pool verifies the type | The instance is moved: the old copy stops and the start binds in the assigned pool | The instance's log names the pool it started in |
| The convergence, per running instance | The reload's judgement finds the same condition: the host has no egress proxy address and the type's effective grant holds `http.outbound` | The instance is kept running in its pool: the reload is refused before the old copy stops, with the text of the start's refusal (`egress_proxy_not_configured`), and the refusal does not repeat on boot | The refusal carries the version, so the install's classification reads it as one of the version's own faults and sets no restart badge. The text is the instance's move refusal in the pool list; the failed move logs a Warning that names the instance, the type, both pools and the result, and the walk repeats until the assignment changes or the backend restarts with the section |
| The convergence, per running instance | The assigned pool refuses the build (a verdict) | The instance is kept running in its pool | The cause is named in the instance's log, in the occurrence and in the audit `plugin.load.rejected`. As for any refusal in the pool a type is assigned to, the type's workflow blocks, trigger types and alert subscribers are withdrawn ([the pool verifies a type before its first use](#the-pool-verifies-a-type-before-its-first-use)). The failed move logs a Warning that names the instance, the type, both pools and the result, and the walk logs a second one for the instance it left misplaced and repeats until the assigned pool accepts the type or the assignment changes |
| The convergence, per running instance | The assigned pool is not connected, or its session ends while the judgement is open: the judgement meets no pool | The instance is kept running in its pool: the reload is refused before the old copy stops, with the reason that the pool is not connected (the `pool_not_running` text), or the text of the session that ended during the verification (`session_ended`), and the refusal does not repeat on boot. An operator's own reload of the instance in that stretch is not refused: the old copy stops and the start meets no pool | The reason is the instance's move refusal in the pool list; the refusal is one occurrence for the stretch, which ends when the instance starts again, so a later stretch records its own; no failure is counted and nothing backs off. The failed move logs a Warning that names the instance, the type, both pools and the result, and the walk repeats (15 s, doubling to 5 min) until the pool is published, when the next walk moves the instance without an operator's action |
| The convergence, per running instance | The assigned pool is running, but the verification could not be made (the describe overran its deadline) | The old copy stops, and the start verifies again with the outcomes of any start: a start that fails counts a failure, backs off and reads `Faulted` with the failure's text, not with the cause `Pool` | The instance starts at the recovery sweep once its back-off is due and the verification succeeds; the failed move logs a Warning that names the instance, the type, both pools and the result |
| While the type moves | A workflow run holds a block scope in the old pool | Nothing is cut: the scope is a scope grain of the old pool and serves the run until the run ends | The next run opens its scope in the assigned pool |
| While the type moves | An alert is being delivered to a subscriber of the type | The alert is delivered in the old pool, which still serves its scope | The subscriber closes that scope and opens a new one in the assigned pool at its next ensure or alert |
| While the type moves | A flow call is in progress | Nothing is cut: the call finishes in the old pool, as the scope is a scope grain of it | The next call opens its scope in the assigned pool |

The assignment answers `pool_unknown` as 404 and `type_not_offered`, `type_not_pooled`, `egress_proxy_not_configured`,
`pool_not_connected`, `not_pool_host`, `pool_in_grace`, `pool_not_answering`, `verification_refused`,
`assignment_changed`, `feature_managed` and `capability_switched_off` as 409, each with the code as `errorCode` and the
refusal's text as the detail. A forwarded assignment that the host did not run is answered 503 with the relay's code
(`not-host`, `host_fenced`, `build_mismatch`, `forward_not_taken`, `forward_refused` or `forward_request_too_large`) and
its text, which says that nothing ran. One that the host took and did not confirm (`forward_failed`,
`forward_response_too_large`, the deadline of the forward or an answer that cannot be read) is answered 504
`assignment_unconfirmed`: it may have been assigned, so the operator reads the pool list before trying again.
A type that is not found is answered 404, as the permissions of a type are. Files of the type that this host cannot read
are answered 409 with `errorCode` `plugin_files_unreadable` and the exception's text, which says what is wrong with the
build's files; a text that names a file names it by its path within the build, never a directory of the host; the
controller logs that answer at Error. A code the controller does not map is answered as a 500 by the handler.

The texts of the ten refusals of the assignment and of `assignment_unconfirmed`, eleven in all, have one home,
`PoolAssignmentRefusals`; the texts of the forward codes are the type forward's. Every one of the eleven but
`pool_in_grace` names the type, and every one but `type_not_offered` the pool. The text of `not_pool_host` is made by
`PoolHostRefusals`, which makes the texts of every other refusal of that code.

### A changed artifact on disk is flagged, never reloaded by itself

The assembly watcher notices when a loaded artifact changes on disk and flags a pending change; it never
reloads. An automatic reload is unsafe in the middle of copying a multi-file update, so a reload is always an
operator's action.

### A reload judges its target before it stops the running instance

A reload resolves its target build, then judges it by the members a start uses: the version floor at the target version,
the manifest's selection of the build and, for a build that runs in a pool, the egress proxy address, then the pool's
verification of the build against the manifest's declaration. Only a target that passes stops the running instance. A
refused target ends the reload at the target version with the refusal's reason; the running instance keeps its status,
is not marked faulted and keeps answering, and the refusal is recorded for the instance at the target version. Under
`Warn` a floor above the host does not refuse the reload, as it does not refuse a start; under `Enforce` the reason is
`sdk_too_old`, which a host upgrade cures, so the activation answers that the host needs an upgrade.

The address check asks the egress proxy for its advertised address first and reads nothing more when the host has one.
Without one, it reads the type's effective grant, and a grant that holds `http.outbound` refuses the reload with the
text of the start's refusal, `egress_proxy_not_configured`, which does not repeat on boot. A grant that cannot be read
is not a verdict: the check is logged as not made and the reload goes on to the verification, and the start's own
refusal stays the last word.

The verification asks the pool that the type is assigned to, to describe the build, and creates nothing in it. It
refuses a declaration that differs from the build and the builds the pool judges unloadable, and it records each refusal
once, on the type and in the `plugin.load.rejected` audit entry. A verification that cannot reach the pool (the pool is
not running, a deadline passes, the pool is busy) is not a verdict: the reload goes on, stops the running instance and
lets the start verify again. A target with no installed path keeps the registry's factory, and only its version floor is
judged beforehand; a factory a host registers itself is reloaded without the selection and the
verification. The metadata checks that need no pool, the manifest's capabilities against the code and the factory's type
id against the manifest, belong to `reeve-plugindev validate`.

## Instances at runtime

### A running plugin is dispatched to only if the committed row admits it

Instance and grant rows reach every replica as the `plugin_instance` and `plugin_grant` generations; the cluster bus
carries no enable, configuration or grant message. A component (an instance start or reload, an
alert-subscriber build) takes its row and the grant state of its type from the generation it began against, never from
the table, and the replica that writes a change does not start, restart, reload or re-arm inline in the request
([constraints](constraints.md#a-component-is-built-from-the-generation-it-begins-against)). A start registers only
inside an activation of `plugin_instance` and is refused when the instance's current state is no longer the object the
build read, or the type's grant state is no longer the one the generation held. Every accessor that hands a running
plugin to a request or to background work pins the current generation and answers "not running" when the row is absent,
disabled, or on a newer revision than the running copy
([constraints](constraints.md#a-running-plugin-is-dispatched-to-through-the-checked-accessors)).

An acknowledged disable, edit or grant change therefore holds on every replica before that replica has
converged, at the cost of one pinned read. A request that reaches an instance the row no longer admits is
answered as though the instance were not running, and the caller does not wait. A refused start is
cancelled, not retried: the newer generation's convergence or the 60-second recovery sweep starts it. Each
deferred walk covers every key of its type, because a newer generation cancels the running walk whichever key
it changed. A plugin type install keeps its inline pull and hot-load, because no generation carries files.
The visible cost: an instance can read "not running" between the response and the writer applying its own
generation. The request does not wait for the instance's lane, which would hold it for as long
as a stop or start takes, and no enable, configuration or grant bus hints run beside the generations, which
would give two paths to one state.

### An operator's configuration edit is a revision the convergence compares

An instance row carries `ConfigRevision`, advanced only by an operator's configuration edit, in the same commit
as the configuration and by an atomic increment, so two concurrent edits are two revisions. A replica's
`plugin_instance` convergence compares each running copy with the row it read itself: a disabled or absent row
stops the copy, and a row on a newer revision rebuilds it. A start that reads a disabled or absent row under
its own gate starts nothing, so every running copy comes from a read that said enabled. A plugin's own writes
to its configuration advance nothing and restart nothing. An edit that changes nothing still costs one
restart per replica, because the row does not remember what it held; an unchanged row never costs one.
The convergence does not hash the configuration or compare `UpdatedAtUtc`, because a plugin's own write moves both.

### Instance lifecycle runs on a per-instance lane, and requests supersede

Each instance has a lane, a background task that runs its start, restart, stop, reload, grant reload and forget one at a
time, in request order; different instances run in parallel. A restart or stop takes the running entry out of the map
when it is requested, marks pending operations superseded and cancels the token of a start under way, and a superseded
start never publishes. The instance gate is a short lock never held across an await, a plugin call or a database read,
and a caller that needs the outcome waits on the operation's completion with its own token
([constraints](constraints.md#no-lock-is-held-across-a-plugins-startasync-or-stopasync)). The row pass, the grant pass
and the recovery sweep request their operations under the pass lock, release it, and observe the completions afterwards,
so a pass reports what it requested and a slow `StartAsync` stalls neither the next pass nor another instance. A
plugin's `StartAsync` must observe its token, or it delays the next restart of its instance. A restart refused in this
replica's own plugin-roll turn leaves the instance stopped until the recovery sweep or the next generation. Starts are
never awaited under the instance gate or the pass locks: a slow start would stall every later edit of the instance and
every pass, and a newer edit could not cancel it. Boot waits a bounded time for each start
([constraints](constraints.md#boot-never-waits-unbounded-for-one-plugins-start)).

### The pool releases the JSON serializer's type caches when native plugin code ends

A native plugin's code runs in the pool, which retires a context through `PluginLoadContext.Retire` and so releases
the caches as described here. The backend loads no plugin assembly and releases nothing.

`System.Text.Json` keeps the metadata it builds for a type by reflection in a cache per `JsonSerializerOptions`
and the accessors it emits in a static cache. Both belong to the process, not to a load context. The
`JsonSerializerOptions.Default` and `JsonSerializerOptions.Web` singletons live as long as the process, and
options instances that compare equal share one cache. A plugin type in any of these caches keeps its
collectible load context loaded, whoever serialized it: the pool writing a value a plugin handed to a host service as
audit or issue metadata, or the plugin storing its own state or calling `System.Net.Http.Json`.

When the pool retires a context, it invokes the cache-clearing handler `System.Text.Json` registers for
metadata updates. The handler clears the metadata cache of every live options instance in the process and the
emitted-accessor cache, so the next garbage collection frees the unloaded context. The next serialization of each
type in the process rebuilds that type's metadata; that is what a retirement costs.

The pool does not build the contract of plugin types with a resolver of its own. A resolver covers only what
the pool serializes, and a plugin's own use of the shared singletons pins its context all the same. Metadata
from a source-generated `JsonSerializerContext` lives in the plugin's assembly and enters neither cache
([JSON source generation](../development/json-source-generation.md)).

Only `System.Text.Json` is released. A context that another process-wide cache holds stays loaded until the pool process
ends. On a runtime without the handler, plugin types stay cached until the framework prunes them
([constraints](constraints.md#a-pool-retires-a-load-context-it-never-only-unloads-it)).

### Instance health is the fleet's verdict

An instance's `healthStatus` and `healthMessage` are composed by one host reader from shared state only, so
every replica reports the same verdict at the same moment. It folds three inputs and takes the worst:

1. **The plugin's own reports**, as the replicas published them in their status sections (this replica's
   included): a Faulted report from any replica wins, then the report of the adapter session's owner, then,
   with no owner, the worst.
2. **Its workload rows**, folded by the workloads library's aggregation: `Failed` is Unhealthy with the
   redeploy route; `Degraded`, `VersionSkew`, `Unknown` or every workload suspended is Degraded;
   `PendingConfiguration` and `AdoptionPending` are NotConfigured.
3. **Its adapter session**: a session the manifest owes that is absent, and is not explained by a workload
   coming up or paused, is Unhealthy.

`healthReplicaId` names the replica whose report decided it, and `reportedAtUtc` says when that replica published the report (absent when the serving replica read it live). The serving replica's own live report travels separately in
`replicaHealthStatus` and `replicaHealthMessage`, for a caller confirming an action it took on that replica (the reload
dialog, the starting poll), which a fleet verdict held down by a workload or a reconnecting session would never satisfy.
A plugin cannot see its own workload or other replicas, so its own report alone would read Healthy while its workload is
gone. The verdict lags a plugin's own change by up to one status-report interval, and a just-enabled instance reads
Unknown until its first report. During the 180-second session outage grace a session plugin's devices stay Online and
their freshness label reads `stale`; automations, failover and commands do not read the label. The owner, not the worst
report across replicas, breaks ties, because a non-owner reconnecting on every rolling restart would otherwise turn the
fleet Degraded.

### Plugins keep no device state and lease before connecting

A plugin has one copy, at the host of its pool. A pool process is
replaced or moved, and its old process can outlive the grace of its session, so a plugin holds no device state in memory
and takes the connection-ownership lease before opening a long-lived connection
([constraints](constraints.md#plugins-hold-no-device-state-and-lease-before-connecting)). How plugin-derived state
names its plugin is constrained by
[plugin-derived state](constraints.md#plugin-derived-state-keeps-the-plugin-id-never-the-plugin). The
replica-level rules behind all of this are on the [cluster](cluster.md) page.

## What a plugin contributes, and how plugins talk

### A plugin contributes no frontend code

A plugin ships a configuration schema plus server-driven views, fetched as a component kind with a payload
and rendered generically, optionally behind a multi-step setup wizard. Core handlers key on capability or
kind, never on plugin identity, and author-supplied text is rendered quarantined and attributed to the plugin
author, never as product copy ([constraints](constraints.md#a-plugin-contributes-no-frontend-code)). A new
capability hangs off the live plugin instance, not a new factory member.

### A plugin serves HTTP only as marshaled requests

A plugin that serves HTTP implements `IHttpEndpointPlugin`, and the host mounts one route for it,
`api/plugins/{pluginTypeId}/{**rest}`, behind `integrations.manage` and the plugin's `http.endpoints` grant. The
plugin never sees the `HttpContext`, an endpoint or the host's request services: the host copies the method, the
path below the prefix, the query, an allow-list of headers without credentials and the body into a request record,
and writes the record the plugin returns, keeping only content and caching headers and adding a sandboxing content
security policy. No plugin type, delegate or metadata enters the host's routing, so routing keeps nothing from a
plugin's load context, and the instance is resolved through the checked accessor on every request.

### Peer calls between plugins are opaque strings

A plugin invokes another by plugin type id with a string payload and gets a string back. The host neither
defines nor inspects the payload; the producer opts in by exporting a handler, and the consumer needs the
invoke grant, with no target allowlist. Each instance runs in its own collectible load context, and a live
typed handle would need host-curated shared assemblies for type identity, would let the consumer reflect into
the producer's facade and use its grants, and would pin the producer's context so it never unloads.
Serialisation and meaning are a contract between the two plugins. Call depth is capped so a cycle terminates.
Resolution lists the peer-callable instances that run on this replica and those that run in a pool another replica
hosts, each instance id once, and a call to the second kind is a forward to the host of the pool: a forward that ran
nothing reaches the caller as "not available", and one that may have run as a failed call.

### A plugin block is an action; control flow belongs to the host

A plugin's workflow block has fixed ports and runs once from inputs to outputs with the facade its grant builds. It
declares no sub-canvas, declared or dynamic outputs, generic ports, ports resolved through another workflow,
suspension, or expression-typed port, and inside a run its sub-canvas executor and expression evaluator refuse. The
block registry applies the rule to every plugin block at boot and on every swap, and refuses the
offending block alone: the plugin, its other blocks and its types load as usual. Keeping a plugin block to
one call from inputs to outputs is what lets that call run in a pool process. Branches, loops,
Try/Catch, waits and sub-workflows are the host's and the workflow library's own blocks. The author-facing rules are
in [plugin authoring](../development/plugin-authoring.md#workflow-blocks-are-actions).

### Plugins report operator-actionable problems through an issue registry

A plugin raises an issue with a stable code and a severity, optionally with a fix hint and a guided repair
action, and clears it when the condition resolves. Raising is idempotent per instance and code, and clearing a
code that does not exist is a no-op, so a plugin never checks first. Dismissal is per row, so the next raise
opens a new one: fix the condition or expect it back. Health checks answer "is it up" and audit answers "who
did what"; neither is where an operator looks for "this bridge needs re-authorising". Issue metadata is
visible to any administrator, so it never carries a secret. Issues surface as `plugin.issue` alerts
([alerts](data.md#alerts-and-system-status)); open issue rows are never copied into the alert store, because a
row for a plugin that no longer raises it would stay open with nothing to clear it.

### A plugin call's path is redacted by default

The host records every call through the vended HTTP client without any text from its path: in the log line, the path becomes a per-process keyed
fingerprint (the pool process exports no span), unless the request names a path template
(`PluginHttpRequestOptions.PathTemplate`), which is recorded instead, reduced to path characters and without its query.
Credentials travel in paths (webhook tokens, bot tokens, bridge application keys), so no rule about which segments to
keep is safe, and an opt-in "sensitive" marker would leave every plugin already published leaking until rebuilt. The
fingerprint key is random per process, because an unkeyed hash of a short secret can be reversed by enumeration, so
fingerprints correlate only within one process. A template that repeats a long segment of the real path is taken for a
mistaken interpolation and replaced by the fingerprint; a short secret put in a template still leaks. Workflow HTTP blocks and scripts keep their paths in
the run log but not on the span, and the HTTP client factory's own request logging still writes workflow URLs to the
backend log at Information.

## The pool session on the backend

Every pool is a Reeve application of the type `plugin-pool` whose workload dials the backend with a token ([the
connection of a pool](#the-connection-of-a-pool), [the operator's guide](../operations/plugin-pools.md),
[applications](applications.md#plugin-pools)): Reeve deploys it through the workload provider from the Pools tab. A native plugin type runs
in a pool only when a row places it there ([pools and the assignment of a type](#pools-and-the-assignment-of-a-type));
`default` is an ordinary pool id, and its pool has a row like every other. The backend loads no plugin assembly. A pool has one session at a time, held by one replica of the
backend ([one session per pool, the slot and the grace](#one-session-per-pool-the-slot-and-the-grace)).

The replica a pool publishes is held by the pool replica directory, which answers `IPoolReplicas` (the lookup by pool
id or by replica id, the wait for a pool's next replica and `Abandon`) and `IPoolPublications` (the replicas published
now and an observer that is told of each publication, also of one made before it registered). The directory holds
replicas of any pool id, answers `null` for an id nothing published and lets a wait for it wait. A pool process ends
whenever its session ends, so what starts it again is the workload provider that runs the pool's workload ([where
Reeve runs a pool](../operations/plugin-pools.md#where-reeve-runs-a-pool)). What
a plugin of a pool shares with the backend is in [plugin
trust](security/plugin-trust.md#what-a-plugin-of-the-default-pool-shares-with-the-backend).

One class, `PoolSessionHost`, holds what happens to a session once the pool has been accepted: it builds the session
with a liveness timeout of the heartbeat times `PoolLiveness.Multiple` (3), registers the host endpoints, publishes the
replica under the pool id the request names, waits for the first of the session's end, an abandonment and the close
request of the pool's slot, unpublishes the replica, awaits the caller's "the copies are gone" step and signals `Lost`
after it, also when that step throws and also when a step right after the publish throws. It logs neither the
publication nor the end of a session: `ExternalPoolSessions` logs those from what it receives. `PoolMetrics` is one
singleton that counts the sessions that ended without the backend's request (`reeve_pool_restarts_total`).

Every deadline, timer and lease validity the backend keeps for a pool uses only monotonic time from the `TimeProvider`
of the backend's dependency-injection container, and the pool process uses the system's monotonic time, so moving the
application clock moves neither.

### The protocol of the session

The pool opens a WebSocket to the backend ([the route](#the-route-and-the-order-of-its-refusals)); the two sides then
speak length prefixed frames: a hello and its acknowledgement, then requests, responses, cancellations and heartbeats.
The protocol is private to the two sides: it is not a plugin contract and carries no version negotiation. The pool
process runs in a container of its own, so its memory is bounded by that container and a pooled plugin that leaks memory
ends the pool and not a backend replica. The program takes no argument and reads its settings from the environment ([the
pool's settings](../operations/plugin-pools.md#settings-of-the-pool)); the image build starts the published pool
executable once without settings and fails unless it exits with 2.

### Both sides are one build

The pool says its build in the hello, and the backend compares it ordinally with its own. A different build is
refused with `build_mismatch` (the refusals of the handshake are in [the table of the
route](#the-route-and-the-order-of-its-refusals)). `Reeve.PluginHost.dll` ships beside the backend, in the same
image and the same publish output, so the two are the same build.

The build is the informational version, a `+`, and the source identity of the protocol assembly, stamped into it as a
constant at compile time. The identity is a 16-character hash over the source files of the protocol project, then `.sdk`
and the version of the plugin SDK packages the host takes (for example `.sdk1.5.0`). The protocol project references
packages only, so the hash covers its own sources and no other project's; the plugin SDK, the plugin packaging, the
contracts and the adapter protocol enter the identity through the SDK version alone. No other package and no other
project of the host, the pool host process's own code included, is part of the identity. When the informational version
already has a `+` part, the identity follows it after a `.`. A change to a record that crosses the session in the
protocol project, or a change of the SDK version the host takes, gives a different build, so a pool and a backend built
from different protocol sources or against different SDK versions refuse each other. The hash covers source text with
line endings normalised, never a path, a time or a machine name, so the two ends of one build agree; builds made on
other machines or operating systems are not promised to agree. A peer that reports only the version number is refused.
The backend and the pool process load the protocol assembly of the same build.

A payload record that the session deserializes is checked against its type: every member of a record of the protocol
library is required, even when it is nullable (then it is present as `null`), and a member that is not nullable does not
accept `null`. A request that fails the check is answered with `malformed_request` and no handler runs. No constructor
parameter of such a record has a default value and none has a settable member outside its constructor, because either
makes an absent member mean something; a test over every wire record fails for one. A record that has many optional
values, such as `DeviceEventRequest`, takes all of them in its constructor and offers a `Create` method with defaults
for callers. The SDK and contract records that a wire record carries (device states, commands, descriptors) keep their
own constructors and defaults. The same rule holds when a value is written: a `null` in a non-nullable member of a
payload, for example a plugin factory that returns `null` for the description of a descriptor, is refused and not sent.
A call whose request cannot be written fails with `malformed_request`, and a handler whose answer cannot be written
answers `malformed_response`, not `handler_failed`. The message names the record type and the member, and never carries
a value.

Three more rules hold for every wire record, and a test enforces each. Every `byte[]` member travels as unpadded
base64url text through one converter that every serializer context of the protocol library registers, so the escaping of
a message never turns a `+` into six bytes and the size that fits a frame does not depend on the content. A string enum
on the wire (`DeviceType`, `CapabilityKind`, `UnmappedPropertyValueType` and `BasicTileVisibility`) accepts
exactly one of the names the contract writes for it, through the strict enum converter, so a name the enum declares for
the wire (`auto` for `BasicTileVisibility.Auto`) is the name and its member name is not: an enum the protocol library
declares carries the converter as an attribute (`FlowStepMode`), and each serializer context registers it for the other
enums it reaches. A
number, defined or not, a list of names, another casing or a padded name is a malformed payload, and a test finds every
string enum a context reaches. A record that holds a secret overrides `PrintMembers` so that the secret is absent from
its text: the egress settings (the proxy password), the OAuth refresh context and its set request (the client secret),
`OAuthClientTokenSet` (the access and the refresh token) and the answer that carries it. The test that checks that no
record prints its secret also lists the records that carry one without an override of their own (`ScopeGrant`, and
`CreateInstanceRequest` through its `Grant`, carry the egress settings, `PushDeviceListResponse` the device tokens), and
fails for a wire record with a member whose name says secret, password, token or credential that is not on its list.

The target names are constants of the protocol library, in 38 static classes named `*Targets`, which hold 90 `host.*`
targets the backend answers. A class holds the targets of one feature, and a feature has one class or two. A feature
whose targets all run one way has one class (`LifecycleTargets`, `InputTargets`, `SinkTargets`, `BaselineTargets`,
`DeviceTargets`, `SceneTargets`, `SettingsTargets`, `OAuthTargets`, `CacheTargets`, `PushTargets`, `WorkloadTargets`,
`ObservationTargets`, `MetricsTargets`, `EgressTargets`, `StorageTargets`, `FlowTargets`, `ScopeTargets`,
`AlertTargets` and the classes of the views, diagnostics, removal, discovery, onboarding, endpoint, adapter and drain
calls). A feature with calls in both directions either holds both in one class (`PeerTargets`,
`LeaseTargets`) or has a class for each direction, the `host.*` one named `*HostTargets` (`BlockTargets` and
`BlockHostTargets`, `TriggerTargets` and `TriggerHostTargets`, `CameraTargets` and `CameraHostTargets`). The pool's own
built-in calls are `PoolTargets`. The holder calls are named like the input calls they forward: `host.holder.command`
is the raw command (as `plugin.input.command`), `host.holder.typed-command` the typed one (as
`plugin.input.typed-command`) and `host.holder.resync` the resync.

### A lost session ends the process

Both sides send a heartbeat every `Plugins:Pools:HeartbeatSeconds` and end the session when no whole frame arrives for three
intervals, when the connection closes or when a write to it fails (a heartbeat, a request, a response or a cancel). The
pool process exits after its teardown, within the bound below, so it never keeps running detached from a backend, and it
ends through `Environment.Exit`, so a thread of a plugin that never ends does not keep it alive. A budget of 5 s
(`PoolDeadlines.SessionEndTeardown`) covers the close of the scopes and the stop and dispose of the instances, and ends
the wait for plugin code, never the code. The remaining disposals (the meter forwarder, the session and what `Program`
disposes) have no budget of their own and are covered only by the bound. The pool's Orleans silo starts to stop when the session ends, in parallel with that teardown, with a budget of `PoolDeadlines.SessionEndExit` less the teardown budget, the socket close and a margin of 2 s (`PoolSilo.StopBudget`, 6 s). One hard bound,
`PoolDeadlines.SessionEndExit` (15 s), covers every wait from the session's end to the last disposal: `PoolHostRunner`
arms the `PoolExitBound` that `Program` owns with the exit code it will return, and `Program` disposes the bound as its
last statement. When it fires before the process has ended, it writes one line to the standard error stream and ends
the process with that code. A `ProcessExit` handler of a plugin runs inside `Environment.Exit` and is not covered. What
starts the process again is the container's own restart.

When the backend sees the session end it removes the replica from the published set. A replica counts as published only
while its session has not ended: from the moment the session ends, no lookup finds it and no call is sent to it, even
before the session host has finished unpublishing it, so a caller that sees `session_ended` from a pending call also
sees the replica as not running; the session cancels its `Ended` token before it refuses any new call, so the token is
cancelled whenever a running session refuses a call with that code. The backend keeps the pool's slot for the grace
([one session per pool, the slot and the grace](#one-session-per-pool-the-slot-and-the-grace)) and signals the replica's
`Lost` token when the grace has ended or the slot was closed, so a lease is released for a lost replica only after that.
`IPoolReplicas.Abandon`, answered by the directory, ends a published replica the same way when the backend decides the
pool cannot be trusted: the replica's session is ended at once, so calls through the replica fail with `session_ended`
and the pool's requests are no longer served, and the grace and the `Lost` signal follow. It returns without waiting and
does nothing for a replica that is not published, which includes one whose session has ended.

The session never runs plugin code on the thread that reads frames. A handler's cancellation token is cancelled
through `CancellationTokenSource.CancelAsync`, so the callbacks a plugin registered on it run on the thread pool,
whether the cancel comes from a cancel frame, from the handler's deadline or from the end of the session. A callback
that blocks delays only itself: the session keeps reading and answering, and ending the session returns without
waiting for it. A callback that throws is logged at Error. The token sources of handlers are never disposed, so a
cancel that is still running cannot meet a disposed source. A session that ends with a protocol error logs the error's
code and its message, cut to the error message limit, once at Warning. Any other exception that escapes the frame
reader is logged at Error and ends the session the same way, as a protocol error. A response for a call that is no
longer pending, because the caller cancelled it or its deadline passed, is dropped and the session carries on.
A call that ends cancelled or timed out has its request either never written or followed by its cancel before any
frame the caller sends after it learned the end. The session decides both from one fact, that the call ended locally,
under the write lock, and queues the cancel before it completes the call. A cancel that cannot be written does not keep
the call from completing.

### What a pool does not recover from

- A process a plugin starts is not ended by the backend, which holds no handle on the pool's processes. It keeps running
  until it ends on its own or the pool's container is replaced.
- One plugin that crashes the pool restarts every instance of that pool. The workload provider's restart of the pool is the only
  brake: there is no rule that keeps the instance that caused the crashes from starting again.
- A plugin whose `StartAsync`, `StopAsync` or constructor never returns keeps its instance id refused
  (`previous_copy_running`, `instance_exists`) until the pool process is replaced. The backend treats those refusals
  like any failed start and tries again with its backoff, so the instance stays faulted until the pool restarts.

### The pool runs plugin instances

A handler never runs plugin code itself. `plugin.create` runs the factory and reads the contract names and the facts,
and `plugin.describe` scans the assembly for its factory, its workflow block registrations and its trigger registrations
and reads the getters of the factory, of every block factory and of every trigger factory, each on the thread pool, and
the handler awaits that work with its own cancellation token. A scope close and the session end start every owned
object's stop and dispose on the thread pool the same way, so a `StopAsync` or a `Dispose` that blocks its thread holds
that thread and its scope's close, while the closing handler still answers its cancellation and the session end goes on
after its budget. Every call into a created instance, a start, stop, dispose, resync, command, typed command,
redescribe, notification, test notification and the health getter, starts on the thread pool and the handler awaits it
with its own cancellation token. A handler therefore returns when its call is cancelled, whatever the plugin does: the
plugin's task goes on and its later failure is observed, never left unobserved. A plugin that blocks a thread in a call
holds that thread and nothing else, so it cannot take one of the session's 64 inbound slots for good. A `plugin.create`
that never returns keeps its instance id reserved, as [what a pool does not recover
from](#what-a-pool-does-not-recover-from) describes, and frees its inbound slot when it is cancelled. The same entry
point is available to the endpoint sets, which call it through `PoolInstanceHost.InvokePluginAsync` with an instance id;
it refuses an unknown id as `instance_unknown` and answers a failure of the plugin as `plugin_failed`, with
`plugin_not_supported` for a `NotSupportedException`, `plugin_forwarded_again` for a `PluginHolderUnavailableException`
and `plugin_argument_invalid` for an `ArgumentException`; a `PoolCallException` that the pool itself raises inside such
a call, which a plugin built only against the SDK cannot raise, keeps its code. What the slot tracks for start, stop and
dispose is the plugin's task, not the handler's, so an abandoned call keeps its slot ending until the plugin returns. A
dispose whose call was cancelled logs a later failure of the plugin's dispose at Warning with the instance id.

The pool answers `plugin.create`, `plugin.start`, `plugin.stop`, `plugin.dispose`, `plugin.health`, `plugin.menu`, the
driver targets and the notification sink targets, then registers every endpoint set the pool process lists on the same
session. It also answers the three targets of [type
scopes](#a-type-scope-is-the-pools-home-of-code-that-is-not-an-instance), which have an endpoint list of their own,
and `plugin.block.execute` through it. The host services of an instance are available from the moment its create
succeeded until its dispose has ended, except for the dispose of a copy whose start was cancelled or ran out of time,
which gets none ([the start path](#a-pooled-type-starts-through-the-pool)). Each instance loads into its own
collectible load context named `Plugin.<type>.<instance>`, so two instances of one type share no statics.

System.Text.Json caches the metadata of reflection-based serialization per `Type`. With `JsonSerializerOptions.Web`,
`JsonSerializerOptions.Default` or an options object equal to one of them, such as one built with
`JsonSerializerDefaults.Web`, a type that a plugin's assembly defines is cached in process-wide state. The pool
serializes a value that a plugin hands to a host service as an object (`PluginValues.ToElement`, with `Web` and the
runtime type of the value), so a plugin that passes a record or an anonymous object of its own, such as the metadata of
an audit entry or an issue, has its type cached even when its own code uses source generation everywhere. A value of a
framework type, such as a `JsonElement`, a `JsonNode`, a dictionary of framework types, a string or a number, caches no
type of the plugin's assembly. The pool releases the cache when it retires the context, as described below.

The pool keeps one slot per instance id, and every change of a slot happens under that slot's own short lock, never
across loading, a plugin call or a pool call. A slot is creating, live, ending or gone, and a slot that is gone is
removed. A create adds the slot atomically: an id whose slot is creating or live is refused `instance_exists`, and an
id whose slot is ending is refused `previous_copy_running`; a slot that is already gone counts as absent. The create
decides which of these a slot is from one read under the slot's lock, so a slot that ends between two looks is never
answered `instance_exists`. Each start, stop or dispose call of an instance registers with its slot before the first
line of plugin code runs, and only a live slot accepts one; any other call for a slot that is not live is refused
`instance_unknown`. A start whose slot left the live state while it ran answers `instance_unknown` and reads no
health; a dispose that begins after that check runs beside the read, and the start then answers its report, as a
`plugin.health` that races a dispose does. A dispose for an id that is still being created waits for the creation and
then disposes the instance.

The plugin's `DisposeAsync`, the dispose of its host services and the unload of its load context never run while a start
or stop call of that instance is still running, even one the backend gave up waiting for. `plugin.dispose` marks the
slot ending. When no start or stop call is running, the pool disposes inline and answers afterwards. When one is
running, the pool hands the rest to a background task and answers at once. The task waits for every call that was
running when the dispose was requested, then disposes. An instance is not started, started or stopped, and the state
only moves in that order: a start that returns moves it to started, and a `StopAsync` begun while it is started moves it
to stopped. A stop that began before a start returned does not count, so a start that succeeds after the backend gave up
on it, even after a stop ran, is stopped before it is disposed. Whichever way a dispose runs, it calls `StopAsync` first
for a started instance and never repeats a stop that began after the start returned. An inline dispose runs under one
clock, `PoolDeadlines.Teardown` (25 s), that starts when the `plugin.dispose` handler starts. The stop of a started
instance, the plugin's `DisposeAsync` and then the dispose of the host services (the facades and the WebRTC sessions)
run in that order, and the clock ends the wait for them,
never the work: plugin code cannot be cancelled. When the clock ends in one of these steps the handler answers
`deadline_exceeded` with "The teardown of the instance <id> did not end within 25 s at <step>; it continues in the
pool.", and the pool logs the same text once. The steps go on in the pool in their order, each when the one before it
has ended, so the host services close and the load context is retired only after the plugin's `DisposeAsync` returned,
and a failure of a step that was left behind is logged. The slot stays ending until the teardown has ended, so a create
for the same instance is refused `previous_copy_running` meanwhile. A dispose that arrives while the instance is still
being created waits for the creation under the clock; when the clock ends first it answers at the creation step, and the
pool disposes the instance when its creation ends, with the slot ending meanwhile. A stop that overruns the clock is
cancelled through its token and still waited for before the dispose runs. A dispose that waited for other calls to end
answers at once and tears down in the background on a clock of its own of `LateStopBudget` (30 s), which cancels a stop
that overruns it. A start that failed or was cancelled is not stopped, and a stop that fails is logged with its cause.
The slot is removed when the last call and the dispose have ended. When the session ends, the pool stops every live
slot, waits for the slots that are ending, and disposes all of them, including those still being created, and creates no
further instance. One clock of `ShutdownBudget` (5 s) covers the close of every scope and then the stop and dispose of
every instance, so a scope that uses the budget leaves none for the instances. The budget ends the wait and does not
cancel the work, so a stop or dispose still running after it goes on until the process exits. One health getter runs per
instance at a time; a refresh that arrives while it runs awaits the same read.

The pool retires a load context: it unloads it and then releases `System.Text.Json`'s type caches, by invoking the
cache-clearing handler the serializer registers for metadata updates. It does so after an instance's dispose, after a
create that fails, after a type is described and when a type context ends, as described for type scopes below. The
serializer caches a plugin type in process-wide state whenever the pool serializes a plugin's value for the wire or the
plugin serializes its own type by reflection, and a cached type keeps the unloaded context loaded until the next retire
of any context releases the caches. After a release the next serialization of each type in the pool rebuilds that
type's metadata.

The pool also answers four camera targets for a plugin that implements `ICameraWebRtcSource`:
`plugin.camera.webrtc.can-negotiate` (the instance id and the source id, answered with the plugin's `CanNegotiateAsync`
value), `plugin.camera.webrtc.open` (the instance id, the source id, a session id chosen by the backend, the id of the viewer's
binding and the viewer's replica id as the home hint, answered with whether the plugin opened a session and, when it did not, the end reason and the detail of its refusal),
`plugin.camera.webrtc.send` (the instance id, the session id and one signal) and `plugin.camera.webrtc.close` (the
instance id, the session id). A target of an instance that lacks the contract is refused `capability_missing`. The
signals in both directions cross as `SignalWire`, which holds every member of `CameraSignal`, `Via` included. The pool
never reads an SDP or a candidate, and neither the record nor its requests print more than the kind and the end reason.

Each instance has one table of the plugin's session objects by session id, and the table exists for every instance,
whatever facades its grant holds. An open whose session id the table already holds is refused `plugin_argument_invalid`.
The pool builds the signal sink, hands it to `OpenWebRtcSessionAsync` with default options and awaits the plugin. An
opening with a session is kept and answered as opened, unless the pool did not keep it (see below). An opening without
one is answered with its reason and detail, which the pool cuts to the error message limit, and its sink ends; so does
a sink whose open threw, and the call fails as any plugin failure does. The decision to keep the session runs in the
same plugin call that awaited the open, because the handler stops waiting when its call is cancelled while the plugin's
open goes on: a session that returns after its call was cancelled, after the instance's host services closed or after
the backend dropped the session is disposed at once and its sink ends, so a half-made session never keeps an encoder on
the device, and the open is not answered as opened: a cancelled call rethrows its cancellation, a closed table refuses
`instance_unknown` and a session the backend or a close dropped during the open refuses `session_unknown`. A send for a
session the table holds reaches the session's `SendAsync`; for any other session it is refused `session_unknown`. A
close removes the session, ends its sink and awaits the session's `DisposeAsync`; a close of a session the table does
not hold succeeds.

The sink may be called from any thread from the moment the plugin has it, including inside the open. A raise sends
`host.camera.signal`, the pool's call to the backend with the instance id, the session id and the signal, on the
instance binding's lane, so the signals of an instance reach the backend in the order the plugin raised them. A raise
completes normally whatever the call did: a signal the backend refuses, one raised after the sink ended and one raised
after the instance's host services closed are dropped, and only the caller's own cancelled token is thrown. A dropped
signal that failed is logged once at warning level with the session id and the failure code or the exception type,
never with the signal. When the backend answers that it holds no such session (`handle_unknown`), the sink ends and the
table closes that session as a close does, on the thread pool and observed, because nobody else will; the failure of
such a dispose is logged.

When the instance's host services close, which happens after the plugin was stopped and disposed, the table ends every
sink first and then disposes the sessions it still holds, each through the entry point for plugin calls. A session whose
dispose throws is logged and does not keep the next one open. The gated facade stubs are disposed before the table, so a
facade call from a session's dispose is refused, and the host calls close after it, so nothing a session raises while it
is disposed is sent.

### A type scope is the pool's home of code that is not an instance

A type scope is where the pool runs plugin code of a pooled type that is not an instance. The configuration, repair and
action flow steps of a pooled type run in the pool through type scopes ([flows of a pooled
type](#flows-of-a-pooled-type)), and so do its workflow blocks
([registration](#the-workflow-blocks-of-a-pooled-type-are-registered-from-the-manifest),
[execution](#a-workflow-block-executes-in-a-type-scope)): `PoolEndpointSets.Types`, the list of endpoint sets that may
call into scopes, holds `FlowTypeEndpoints`, `BlockTypeEndpoints`, `TriggerTypeEndpoints` and `AlertTypeEndpoints`. The
workflow trigger types of a pooled type are registered in the backend from the manifest's declaration
([registration][trigger-registration]), and the pool arms and stops a trigger under a scope
([a workflow trigger runs in a type scope][trigger-scope]), which the backend's trigger lane calls for the trigger a
pooled factory creates ([the backend arms a pooled trigger][trigger-backend]). The pool activates an alert subscriber of
a pooled type in a scope and calls it ([an alert subscriber runs in a type scope][alert-scope]).
The backend opens and closes a scope with three targets, each answered `PoolEmpty`: `plugin.scope.open` carries an
`OpenScopeRequest` of the binding id, the subject id and a `ScopeGrant`, `plugin.scope.close` carries a `ScopeRef` of
the binding id, and `plugin.type.release` carries a `TypeReleaseRequest` of the plugin type id. A scope is addressed by
its binding id, as an instance is, and its host services are built from the grant for the owner `PoolOwners.Type` of the
plugin type, with an identity that is not an instance's (`HostCallIdentity.ForInstance` is false). An endpoint set
registers its targets through `PoolTypeHost.Handle` and is given the session's instance host beside the type host, so
that a handler can find the running instance whose id a scope has as its subject. `Handle` takes an optional function
that maps an exception of the handler to the failure the caller gets; it never sees the refusals made before the handler
runs. A scope can own objects (`PoolTypeScope.OwnAsync`, for something that lives as long as the scope, such as a
subscriber): at close they are disposed in reverse order, each once, after the running calls ended or the wait elapsed
and before the host services are disposed, and one that fails is logged and stops no other. `OwnAsync` on a closed scope
awaits the object's dispose, logs a failure of it, and then throws `ObjectDisposedException`, once; the handler that
calls it is a counted call, so the scope's claim covers the dispose.

The flow targets are the eight names of `FlowTargets`. Six run under a type scope: `plugin.config.start`,
`plugin.config.submit` and `plugin.config.ended`, `plugin.repair.start` and `plugin.repair.submit`, and
`plugin.action.submit`, whose scope has the instance as its subject. Two run on the instance and name it in the request,
as every instance target does: `plugin.action.start` and `plugin.action.ended`, which `PoolEndpointSets.All` lists in
`ActionFlowEndpoints`. A step answers a `FlowResultWire` of the kind `Next`, `Finish`, `Retry`, `Error` or `Poll`, and a
start answers a `FlowStepAnswer`, whose step is null only from `plugin.config.start` for a factory whose `StartStep` is
null; the two ended targets answer `PoolEmpty`. The pool mirrors the SDK enums `ConfigFlowStepMode` and
`ConfigFlowEndReason` as the protocol enums `FlowStepMode` and `FlowEndReason`, written as names, and refuses an SDK
value without a mirror, naming the value.

The config targets run on the plugin type's factory, the object `PoolTypeContext.FactoryAsync` builds once for a type
context and every scope of that context shares, so a flow's in-memory work lives as long as the context and not as long
as a scope. A repair flow names its instance, which is the subject of its scope. When that instance is running in this
pool, neither stopped nor disposed, with the same plugin type id, `PoolInstanceHost.RepairFactoryOf` answers the factory
object that created it, and when that factory publishes at least one repair flow the repair flow is read from it, so a
flow that reads state its `Create` set sees it on every step. Otherwise the repair flow runs on the type's factory,
which shares no in-memory state with an instance. A repair submit whose context names another instance than the subject
of its scope is refused `instance_unknown`. The backend opens every flow scope with the installed assembly of the type,
whether or not an instance runs ([flows of a pooled type](#flows-of-a-pooled-type)), so the context is the one loaded
from that assembly. A factory that is not an `IConfigFlowFactory` answers every config target `capability_missing`; a
factory that is not an `IRepairFlowFactory` or publishes no repair flow answers the repair targets `capability_missing`;
a repair flow id the factory does not publish and an action id the instance does not have answer `flow_unknown`, a code
of its own. A step id the plugin does not know is the plugin's own answer, not a refusal of the pool. The action targets
answer `instance_unknown` for an instance that is not running, `capability_missing` for an instance without action flows
and `flow_unknown` for an action id it does not have; `plugin.action.ended` answers success for the last two. On
`plugin.action.submit` the code `instance_unknown` has three causes that the backend does not tell apart: the instance
is not running, the request names another instance than the subject of the scope, and the binding is missing or closed.
The second is refused before any plugin code runs, and the other messages of a call that reaches the pool through a type
binding name the binding subject, not an instance.

What a step's context holds in a pool: the flow id, the user, and the plugin type id of the scope (for a config flow),
the instance id and the issue id (for a repair flow) or the instance id and the action id (for an action flow), the
answers of the prior steps by step id, and for a config flow the OAuth result and the pending instance id. Its facades,
cache and grant are the scope's and never the running instance's own: the grant the backend built the scope with decides
which facades a step has. The host services of a scope end when the backend closes it after the step, and a call through
them then throws `ObjectDisposedException` naming the owner. An action step's audit sink, logger, issue registry, data
protector and own-device event sink are therefore the running instance's (`ActionStepHostServices`): their calls carry
the instance's owner and binding, which outlive the step, so a background run the step started keeps them as the SDK
promises, and the step's device events and issues reach the instance's sink and registry. A submit for an instance whose
host services are gone answers `instance_unknown`. Config and repair steps keep the scope's, so they end with it: a
config step has no instance behind it, and the SDK promises a repair step nothing past its submit. An action step's flow
object still belongs to the running instance, so what the plugin keeps in that object, it can reach with its own
references.
An answer value reaches the plugin as a `string` for a JSON string, as
null for JSON null and as a `JsonElement` of its own, which does not depend on the request buffer, for anything else. A
plugin accepts either shape for a text answer, as the [plugin authoring guide](../development/plugin-authoring.md)
allows. The keys of the answers, those of a prior step included, are compared without regard to case (the step ids are
not). A step's results cross as JSON: the values of a `Finish` configuration go through `PluginValues`, and a value it
cannot write fails the call with `value_not_carried`, naming the key and the CLR type and never the value; a step whose
OAuth 2.0 definition holds a relative endpoint fails the same way, naming the member. The client secret of an OAuth 2.0
definition, the tokens of an OAuth result and the answers of a step are carried and never printed: the records that hold
them print step ids and key names only. A plugin exception in a step is answered as every plugin call's failure is.

The binding of a scope has the kind Type, and its subject is the subject id of the open request: the id that its host
calls and its log entries name, as those of an instance name the instance id. [The backend's answers to host
calls](#the-backend-answers-the-pools-host-calls-and-stands-in-for-the-plugin) describe the kinds and the checks every
host call meets. The host services of a scope differ from an instance's in three members, which belong to an instance
only:

- Connection ownership. A scope's grant never names `connection.ownership`, so `TryGet<IPluginConnectionOwnership>()`
  answers `null`, and every `host.lease.*` and `host.holder.*` target refuses a Type binding `facade_not_granted`. The
  host services that the backend builds for the flows of a factory a host registers itself always hold an
  `IPluginConnectionOwnership`; type-level code in a type scope holds none.
- Device state feeds. `Subscribe` of `StateFeed` and of `TypedStateFeed` throws `NotSupportedException` ("A state feed
  belongs to a plugin instance.") without a call, and `Unsubscribe` does nothing. Every other member of
  `IDeviceReadAccess` works as for an instance.
- The OAuth refresh context. The pool forwards a refresh context only for an instance, and
  `host.oauth.refresh-context.set` and `.clear` refuse a Type binding `facade_not_granted`.

Every other facade the grant names works for a scope as it does for an instance: the backend answers it from the host
services the scope was bound with, so the grant, the device type scope and the audit hold for the scope's
services.

`IPluginAssemblyPaths` gives the assembly of a plugin type through the lookup an instance start uses: the pinned
installed version, else the newest. It answers `Resolved`, `Refused` or `Missing` and never guesses. `IPooledScopes`
takes the path from its caller and does not resolve it.

A call into a scope names it in the request meta `binding`, like every call from the pool. `PoolTypeHost.Handle`
resolves the scope from that meta before any plugin code runs and refuses the call `instance_unknown` when the meta
holds no binding id in `N` format, when no scope of that id is open, or when the scope is closing or closed; the code
is the one an unknown instance gets and only the message differs. A call that is admitted registers with its scope in
the same step that checks the scope is open, runs on the thread pool and is awaited with the handler's cancellation
token, as a call into an instance is, and it counts as running until the plugin's task has ended, not until the
handler returned. A late call of a closed scope names a binding id that no scope holds any more, so it reaches no scope
that was opened after it, as long as the backend does not reuse a binding id. A `PoolCallException` that the pool
itself raises inside such a call keeps its code, so a registration that cannot be created answers `factory_failed`;
a plugin built only against the SDK cannot raise one.

A scope belongs to a load context that every scope of the same plugin type and the same build shares: the type id is
compared ignoring case and the pool does not hash the assembly, it keys on the SHA-256 the backend sent together with
the grant's files digest, or with the full assembly path where the grant has no digest. The first open of such a build
loads the grant's assembly path into a new collectible load context (`PluginLoadContext`) when the grant has no files
digest. When it has one, the first open checks every file of the build against the file list it
was fetched with, by size and SHA-256, and loads the entry of the pool's own fetched copy instead ([the
fetch](#the-pools-directory-for-plugin-files-and-its-fetch)). A load failure is answered as it is for an instance,
`assembly_not_loadable`, and leaves no context behind. An assembly in which only some types cannot be loaded is not a
load failure: the pool goes on with the types that loaded and logs the number of those that did not once per load; only
an assembly none of whose types load is refused. A text the pool sends names a file by its file name and an assembly by
its simple name, never by a directory of the server: a file that cannot be loaded is answered `The assembly '<file
name>' cannot be loaded (<exception type>).` and the exception itself is logged in the pool. A registration that fails
reads `The registration <type> failed: <message>` for plugin types, blocks and triggers alike, and an alert subscriber
that cannot be constructed names the subscriber and the cause. Later opens of the build reuse the context, so the scopes
of one type share its statics and its registrations, and an instance never uses a type context. The context creates each
non-abstract class of the plugin's assembly that is assignable to a requested type once, with its parameterless
constructor, and returns the same objects to every later request. A type context holds one factory object for its type:
it is found with the scan an instance's create uses, and every scope of the context reads the same object. Both reads
are asynchronous. The construction of one key runs on the thread pool, outside every lock, once for all readers: a
reader that waits for it gives up at its own cancellation without cancelling the construction for the others, and a
reading of another key is not held up by a constructor that hangs. A construction that fails is not kept, so the next
read tries again: a constructor that throws is answered `factory_failed` with the full name of the class, a type the
assembly does not export `type_not_found`, as for an instance. Opening a binding id that is open is refused
`instance_exists`, and one whose close is still running `previous_copy_running`.

`plugin.scope.close` marks the scope closed, so that no call starts any more, and waits for the calls that were running
for at most `PoolDeadlines.ScopeCloseWait` (20 s, read through the pool's `TimeProvider`). It then disposes what the
scope owns and its host services, whose host calls close last: every later host call made through them throws
`ObjectDisposedException` without reaching the backend. The whole close runs under one clock, `PoolDeadlines.Teardown`
(25 s), that starts when the handler starts: the wait for the calls, the owned objects and the host services share it,
so the disposals after a full wait have the 5 s that are left. The close answers success when they end inside the clock.
When the clock ends in a dispose step, the close answers `deadline_exceeded` with "The teardown of the binding <id> did
not end within 25 s at <step>; it continues in the pool.", the pool logs the same text once, and the disposals go on in
the pool in their order, each when the one before it has ended; the scope stays in the table, so an open of the same
binding is refused `previous_copy_running`, until the last of them has ended. The backend unbinds the scope whatever the
close answers. The scope leaves the table when its disposals have ended, but it keeps its claim on its context until its
last call has ended: a call that outlives the wait goes on in a context that stays loaded. Closing a binding that is not
open answers success, and a second close of a scope that is closing awaits the first.

The backend opens a scope of a flow or of a workflow run through `ITypeScopes`, which opens a scope grain of the type's pool, and a scope of a trigger or of an alert subscriber the same way (`ScopeKind.Trigger` and `ScopeKind.AlertSubscriber`). `IPooledScopes`, the singleton over the pool's session, opens no scope in production and is left for the release of an uninstalled type's context. The backend code that opens a scope is
the flows of a pooled type ([flows of a pooled type](#flows-of-a-pooled-type)) and the run's block facade scope of a
workflow run (`WorkflowBlockFacadeScope`, one per run scope): the latter opens one scope per plugin type at the first
execution of a block of that type in the run, with the host services of that type's block facade, and every later
execution of the run reuses it; [the execution section](#a-workflow-block-executes-in-a-type-scope) describes the rest.
A caller builds the scope's host services for the scope's subject id, so the proxy user name, the limit lines, the log
category and the pool TLS subsystem name one id. The subject id is no plugin instance, so the blocked-egress rows and
the `egress.denied` alerts of a scope name the plugin type and no instance (the context's `IdIsPluginInstance` is
false). `OpenAsync` takes the plugin type id, the assembly path, the subject id and the host services. It waits for no
replica and fails at once when the pool has no live replica, as an instance's start does. It then asks
`PluginAssemblyHashes` for the assembly's SHA-256, which keeps one hash per full path while the file's length and last
write time are unchanged, so a file that changed gets another SHA-256 and another shared context. It then requests an
egress grant for the binding as an instance does (host services without an egress gate get no proxy settings; the user
name is the subject id, and the settings travel in the `ScopeGrant` of `plugin.scope.open`), builds the grant from the
host services, and binds a Type binding on that replica before the open call, so that a host call the plugin makes while
it opens finds its binding. The grant names the facades the host services hold except connection ownership, which a type
scope never receives, so every `host.lease.*` target refuses its binding `facade_not_granted`. When the grant cannot be
built, the egress grant is closed, nothing is bound and nothing is sent.

The scope asks `PoolFileOffers` for the offer of the type's build after the verification and before the egress grant
and the binding, so a build that cannot be listed opens nothing and the caller gets the `PluginFilesUnreadableException`
that names the file. The grant carries the offer's assembly path and files digest; the scope's own record of the
assembly it runs keeps the backend's path.

The open call is a normal call, not an urgent one, with no owner, as an instance's lifecycle calls, and the 30 s
`PoolDeadlines.Call`. An open the pool refused unbinds and sends no close. An open that ends without the pool's answer,
because its caller cancelled it or its deadline passed, unbinds at once and sends a close for the binding in the
background while the replica is published, so that the pool keeps no scope; the caller gets its exception without
waiting for the pool, and a failure of that close is logged. The pool admits no scope for an open whose call was
cancelled: the open handler checks its token under the host's lock immediately before it admits the scope, and the
session cancels the handler's token when the backend cancels the call or its deadline passes, before it reads the close
that follows, because a call that ends cancelled or timed out has its request either never written or followed by its
cancel before any frame the caller sends after it learned the end
([a lost session](#a-lost-session-ends-the-process)). The returned `PooledScope` holds the
binding id, the replica it was opened on, the SHA-256 it sent, and `Ended`, which is cancelled when the scope is
unbound. `IPooledScopes` does not return a scope whose pool is not the pool its type is assigned to at that moment, read again:
it closes the scope and opens another ([moving a type](#moving-a-type)). `ITypeScopes` reads the assignment once, when it opens the scope, and does not read it again.

`PooledScope.CallAsync` sends a normal call to the replica the scope was opened on, with the scope's binding in the meta
and, as its owner, `PoolOwners.Type` of the plugin type. A caller may pass a work (`PoolWork.Blocks` or
`PoolWork.Flow`): the call then carries it in `PoolCallOptions.Work` and takes `PoolOwners.TypeWork` as its owner,
`type:<id>/<work>`, which has the 16 places of an owner of its own, apart from the type's other calls; the work's calls
of all types together hold at most 32 of the pool's 48 places, as the section on the gate describes. A deadline of
`null` sends no deadline: the call ends with the caller's token, with the end of the scope or with the loss of the
replica, and only a caller whose own bound the backend does not know passes it. After the scope has ended, or when its
replica is not published, the call fails with the pool-not-running failure of a lost instance, without a call on the
wire. A scope is not restarted when its pool is lost: it ends, and the code that opened it opens another when it needs
one.

`DisposeAsync` runs once. It sends `plugin.scope.close` while the replica is published, and waits up to
`PoolDeadlines.Call` for the answer, which contains the pool's 25 s teardown clock; it then unbinds whatever the close
answered. Any failure of the close is logged at Warning and never thrown. `IPooledScopes.ReleaseTypeAsync`, which no production code calls, sends `plugin.type.release`
to the replica of every published pool and does nothing for a pool without one, because a pool that is not running holds
no context, and a pool answers the release of a type it does not hold with success; a failed release is logged and not
thrown. The pool takes the contexts of the type out of its table, so that the next open of the type loads its assembly
again; an open of another build retires a context without claims in the same way, so a release matters for an assembly
whose file did not change.

While the session runs, a context is retired with `PluginLoadContext.Retire` only when it holds no claim and either it
was superseded or its type was released. A claim is held by each scope from its open until its close has ended and its
calls have ended, and by each construction until the constructor returns. A scope takes its claim when it is admitted
and a construction through `IPoolTypeClaims.TryClaim`; both release it through the type host's one release member. A
context with claims is retired where its last claim ends, and a claim on a context that is no longer live, because a
newer build, a release or the session end retired it, is refused: a construction asked for in such a context starts no
constructor and answers `instance_unknown`, as a call on a closed scope does. Closing the last scope of a context never
retires it otherwise, so a scope opened later for the same build finds the statics and the registrations it left. An
open whose call is cancelled after it loaded a context and before it was admitted retires the context it loaded, so a
cancelled open leaves no context behind. An open of a build makes that build's context the current one of its type:
every other context of the type is marked superseded and retired at once when it holds no claim, so the current context
is the one opened last, not the one of the newest version. A superseded context that an open reaches again is current
again. A context serves one build: a pool finds a context by the entry's SHA-256 and the
grant's files digest, so after an update that leaves the entry's bytes unchanged and changes another file of the build,
the first open of the new digest loads the new build as a context of its own, and a scope opened for the old digest
again, which a run compiled before the update does after the pool was lost, loads the old build. A context stays
until another context of the type replaces it, a release takes it or the pool's session ends. A restart of the pool
process ends the session. The session also ends when the backend stops, when the pool's token is replaced and when the
pool is deleted. With several replicas the session of every one has to
end, because each replica holds its own contexts. `plugin.type.release` takes the contexts of the type out of the table, so that no later open reaches
them, and retires those that hold no claim. When the session ends the pool closes every scope, waits for them at most
`PoolInstanceHost.ShutdownBudget` (5 s) on the one clock that the stop of the instances then shares, so a close that
uses the budget cuts the wait for the instances, then retires every context whatever still runs, because the process
ends with its session, and opens no further scope, all before it stops the instances. No stop or dispose of a scope runs
on the thread that closes the scopes, so a stop that blocks its thread cannot keep the budget from starting or the
instances from being stopped. While scopes of two builds of one type are open, two contexts of the type are loaded, each
with its own statics, and each open flips the current context and the context left behind is retired when its last claim
ends, so a block or a trigger of the newer version loses its statics at each flip with a run of the older version, until
that run ends.

The type host has one lock, which guards the table of scopes, the table of contexts and each context's claim count and
flags. The load of an assembly, the check of a fetched copy before it and the `ContextCreated` callback of the test seam
run under it, because loading runs no plugin code, so a slow load or a slow check delays other opens, closes and
releases; the fetch of a build is awaited before the lock is taken and never under it; no plugin code, plugin call, wait
or pool call runs under it. A scope has a lock of its own for its running calls and its closed flag, and a context has
one for its table of constructions; neither is held while plugin code runs. A call that starts and a close that begins
are ordered by the scope's lock, the call either counted, so that the close waits for it, or refused. A context is
neither retired under a call nor a construction that still runs, nor missed by an open that arrives meanwhile, and a
release that arrives before an open leaves the open a new context, one that arrives after leaves the open's context
alone.

The backend reads the refusals of a slot as follows. `instance_exists` and `previous_copy_running` mean the previous
copy of the instance has not left the pool yet, so a replacement for the same id is not started before the old object
was stopped and disposed; the second one also means that a call of the old copy or its dispose still runs.
`instance_unknown` means the pool has no live instance under that id, which is what a call after a dispose or a lost
session meets.

`plugin.create` runs the plugin factory on the thread pool and its handler awaits it with the call's token. A
constructor that hangs holds one pool thread, and the backend's start fails at the 30 s lifecycle budget. The answer to
`plugin.create` names the contracts of the created plugin and carries six facts. A name is one of the
`InstanceContracts` constants: `input`, `input.typed-commands`, `input.redescribe`, `output`, `notification-sink`,
`peer-calls`, `views`, `navigation`, `actions`, `diagnostics`, `diagnostics-view`, `discovery`, `onboarding`,
`http-endpoint`, `source-removal`, `camera.webrtc`, `camera.media`, `camera.plane-ingest`, `adapter.telemetry`,
`adapter.data-frames`, `adapter.observation`, `adapter.observation-checkpoints` and `drain`. The pool lists a name when
the plugin object has the capability, by the rule for each of the first six (`input.typed-commands` needs
`SupportsTypedCommands`, `input.redescribe` needs `SupportsRedescribe`, `peer-calls` needs `ExposesPeerCalls`) and by
the implemented interface for the other seventeen. The facts are the `ProviderType` of the discovery provider and the
`OnboardingKind` and `DisplayName` of the onboarding provider, each null when the plugin has no such provider; the
`ObservedDataKinds` and `ObservedTelemetry` of an `IAdapterObservationConsumer`, null when the plugin has none, the
telemetry flags crossing as a number because the strict enum converter refuses a combined value; and the
`PluginVersion`, the informational version of the plugin object's assembly or its assembly version, set for every
instance. The names and the facts are read once, right after the factory returned, and a getter among them that throws
fails the create as `factory_failed`. The backend refuses a create answer that holds a name outside
`InstanceContracts.All` or the same name twice, that lists `discovery` without a provider type, `onboarding` without a
kind or a display name, or `adapter.observation` without its observed kinds or its observed telemetry, that holds an
observed kind that is null or longer than `PoolCallLimits.MaxErrorMessageLength`, or whose observed telemetry has a bit
`ObservedTelemetry` does not define, as `malformed_response` and disposes the created instance. The opt-in of a pooled
instance that observes adapter frames is built from these facts and from nothing else of the plugin: `ObservedDataKinds`
and `ObservedTelemetry` are read from the proxy without a call, and the plugin version the opt-in hash covers is the
reported `PluginVersion`, which the frame router reads through the `IPluginVersionFact` of the pooled plugin and not
from the backend's assembly.

`plugin.start` answers the plugin's health and its menu, each read once the start returned and each bounded by
`PoolDeadlines.Health` (2 s, read through the pool's `TimeProvider`). A health getter that throws, or does not return
within that time, makes the start answer an `Unhealthy` report whose description names the exception type and message
or the missed deadline, and the start succeeds. The read is not a lifecycle call of the slot: a getter that never
returns does not delay a dispose and does not keep a create of that id refused `previous_copy_running`; the pool runs
the one hung getter per instance until the process ends. An exception the getter throws itself, a `TimeoutException`
included, is reported as the getter's exception, not as a missed deadline.

The menu is the `Views`, `NavigationEntries` and `InstanceActionFlows` of the instance, read for the contracts `views`,
`navigation` and `actions` it has. A getter that throws leaves its list null and adds one failure to the menu naming the
member and the exception type, never a message; the other two lists are still answered. A read that misses the bound
answers null for the three lists and one `TimeoutException` failure per contract the instance has. The menu read is
not a lifecycle call of the slot either: a getter that never returns does not delay the start's answer or a dispose.
One menu read runs per instance at a time, and the start and every `plugin.menu` call await it, each with its own
bound or token, so a getter that never returns is entered once and holds one pool thread until the process ends.
`plugin.menu` answers the same menu for a running instance.

A host call that waits on its binding's lane holds one of the backend's inbound slots; a session accepts 64 inbound
calls at a time (`MaxConcurrentInbound`) and answers the 65th `busy`. A call that was cancelled, or whose deadline
passed while it waited, keeps its slot until it reaches the head of its lane. Each side therefore keeps at most 48 of
its own requests outstanding (`MaxOutstanding`) and, beside them, at most 8 urgent ones (`MaxUrgentOutstanding`) and at
most 4 reserved ones (`MaxReservedOutstanding`). Of the 48, at most 32 are for one kind of work
(`MaxOutstandingPerWork`). A session frees the inbound slot of a call when its handler has ended, before it writes the
response, so a caller that sends its next request as soon as it reads a response is never refused for a slot the
finished call still held. The sum, 60, stays below the other side's 64 slots, and the 4 that are spare are for the calls
whose slots the other side still holds when the caller has already freed its own: the caller frees the slot of a
cancelled call or of a call whose deadline passed at once, while the other side keeps the slot until that call's handler
has ended. When the other side holds more such calls than the spare slots cover, a call that the gate admitted can be
answered `busy`, and an urgent call has no retry. A gate refuses a limit whose sum with the urgent and the reserved
limit would reach the other side's 64. At most 16 of the 48 are for one owner, so that an owner with many slow calls
cannot take every slot from the others. There is one owner per unit of plugin code, and every owner string comes from
`PoolOwners` in the protocol library: `PoolOwners.Instance` makes `instance:` and the instance id in `N` format, and
`PoolOwners.Type` makes `type:` and the lower-cased plugin type id for the code of a plugin type that is not an
instance, the owner of every host call of a type scope and of the backend's calls through `PooledScope.CallAsync`, so
that all code of one type shares the 16 places, apart from the calls the backend sends with a `PoolOwners.TypeWork`
owner, and the two kinds of owner never collide, whatever a type id is spelled like.
The `TypeWork` owners are `type:<id>/blocks`, which every `plugin.block.execute` carries, and `type:<id>/flow`, which
every flow call sent through a type scope carries: the config and repair flow starts, every submit and the ended calls
through a scope. The action-flow start and its ended call go through the instance and carry the instance's owner. The
executions of a type's blocks and the flow calls through a scope each hold at most 16 places of their own and take none
of the 16 of the type's other calls, so a scope open, a close and every host call of a scope are not delayed by slow
blocks or slow flow steps.
`PoolOwners.Metrics` (`pool:metrics`) is the one owner that is not a unit of plugin code: the pool's reports of plugin
meters carry it, so they queue apart from every instance and every type and take places of none of theirs.
A call carries its work in `PoolCallOptions.Work` (`PoolWork.Blocks` for block executions, `PoolWork.Flow` for flow
calls; `PooledScope.CallAsync` takes the word and forms the owner and the work from it). The gate starts a normal call
with a work only while fewer than 32 calls of that work are outstanding, whichever owners they belong to, and counts by
the work without parsing an owner string. A call held back by its work waits in its owner's queue with its deadline, and
its owner does not hold back the owners behind it; when a call of that work ends, the owners waiting on it start in
turn, one call each, in the order in which they wait. Urgent and reserved calls ignore the work.

The arm and the stop of a trigger and the activation and the delivery of an alert subscriber carry the plain `type:<id>`
owner and share its 16 places with the type's host calls; each of them has a deadline, and a scope holds one arm or one
subscriber. The 48 places of the gate are shared by every owner of a replica, but the block executions of all types hold
at most 32 of them and the flow calls of all types at most 32, so long block executions of any number of types leave 16
places to the calls of instances, the scope calls and the trigger arms. The blocks of some types and the flows of others
can still fill the 48 together. The backend's `plugin.scope.open`, `plugin.scope.close` and `plugin.type.release` carry
no owner, so a type whose own calls fill its 16 places still opens and closes its scopes. The owner of an instance is
`PoolOwners.Instance`: every host service call of an instance, and the backend's command, resync, redescribe,
notification and peer calls to it, carry it as owner, as do the camera calls (media origin,
plane ingest, WebRTC open, send, can-negotiate and close), the adapter frame calls (`plugin.adapter.discovered`,
`plugin.adapter.state` and `plugin.adapter.data-frame`), the observation and checkpoint calls (`plugin.adapter.observe`,
`plugin.adapter.gap`, `plugin.adapter.checkpoint.create` and `plugin.adapter.checkpoint.restore`), the drain calls
(`plugin.drain.capture` and `plugin.drain.restore`), the menu read (`plugin.menu`), the view build, the diagnostics
collection and view, the source removal calls (`plugin.source.describe-removal` and `plugin.source.removed`), the
discovery scan, the onboarding context and commission, the HTTP endpoint request (`plugin.http.handle`) and the start
and ended calls of an action flow, while the backend's create, start, stop and dispose calls, its health read and its
describe call carry none and are urgent, and the loss notice `plugin.lease.lost` is reserved. The lease calls and the
holder calls of a pooled plugin have the instance as owner like its other host calls, so an instance that fills its 16
places with calls of any kind delays only its own calls. The owner is a key of the sending gate only: it never crosses
the session. A call beyond a limit waits in a queue of its owner, calls without an owner sharing one, and a queue holds
at most 1024 calls (`MaxQueuedPerOwner`): the call after that is refused at once with `busy`, so one owner's backlog
costs neither unbounded memory nor the calls of other owners. A freed slot goes to the owners that have a call waiting
and room to run in turn, one call each, the owner after the one served last first, so one owner's calls start in the
order they were made and a deep backlog of one owner never delays another owner's call. A call marked urgent skips its
owner's queue and counts neither toward the 48 nor toward the 16 of its owner; an urgent call beyond the 8 waits in one
queue in arrival order that is served before any other. A reserved call takes one of 4 places of its own: it counts
toward neither the 48, nor the 16 of its owner, nor the 8 urgent places, and beyond the 4 it waits in a queue of its own
in arrival order, so it is never behind an urgent or an ordinary call; a reserved call takes no owner place, whatever
owner it carries. Exactly three calls are reserved, the ones whose delay costs a lease or a shutdown:
`plugin.lease.lost` and `pool.shutdown` from the backend and `host.lease.check` from the pool. On the backend's side the
urgent lane holds the create, start, stop, dispose, health and describe calls, and the reserved lane the loss notice and
the backend's shutdown call, which is sent through the gate with the shutdown timeout as its deadline; nothing else
the backend sends is urgent or reserved. On the pool's side the host calls a plugin blocks a thread on are urgent.
Admitting a call and releasing a slot cost the same however many calls other owners have waiting, because they touch
only the queue of one owner and the list of owners that are ready. A call's deadline starts when the call is made and
covers the time in the queue: a call that is still queued when its deadline passes leaves the queue at once and fails as
a call that missed its deadline does, a call that starts after waiting is given the rest of its deadline, and a call
that is cancelled or abandoned leaves the queue at once; an owner with no call queued or outstanding is not tracked. The
backend gives every call a deadline: 30 s for lifecycle calls, dispose, commands, resync, redescribe, notifications,
peer calls, the open of a scope, the describe of a type before its first use, the start and ended
calls of a flow, the menu read, discovery scans and HTTP endpoint requests, the arm of a workflow trigger and the
activation and the delivery of an alert subscriber, 40 s for the stop of a trigger, 10 s for the camera media origin and
plane ingest reads, 30 s for the open and the sends of a WebRTC session, 10 s for its can-negotiate and close, 30 s for
an adapter telemetry or data frame, 30 s for the restore of drain state and 2 s for a health refresh and for the loss
notice. The calls made for a caller with a bound of its own (flow submits, views, diagnostics, source removal,
onboarding, the capture of drain state) carry that bound plus 10 s, at least 30 s, as the sections on the flows and on
the proxies say. The one exception is a block execution (`plugin.block.execute`): it carries no deadline of its own,
because the node's timeout in the workflow engine, which every leaf node has and which is at most a day, cancels the
call's token. At a call's deadline, or when its caller cancels it, the backend goes on and the pool stops waiting for
the plugin's member, but the member keeps running unless it honours its token. A member that ignores its token therefore
runs on in the pool and can run concurrently with the next call of the same contract, so the order and the
non-concurrency the backend gives a plugin, such as the frames of one adapter session one after the other, hold only for
a plugin that honours its token.

The deadlines that both sides must agree on live in `PoolDeadlines` of the protocol library, and each side reads them
from there: the 30 s call deadline, the 2 s health deadline, the 20 s scope close wait, the 25 s teardown clock, and the
lease check's 5 s interval and 5 s deadline with its 2 s margin. The backend's close of a type scope and its dispose of
an instance have the 30 s call deadline, which covers the 25 s teardown clock. A deadline only one side uses stays
beside the code that uses it: the time after a backend start during which a pool that has not connected is not reported
absent is `PooledPlugin.FirstDialWindow`,
the longest redial interval of a pool host (`ReconnectBackoff.DefaultMaxDelay`) plus twice `PoolHandshake.Timeout`, one
for the dial and one for the handshake. The payload limits live in `PoolPayloadLimits`: the body of an HTTP endpoint
request is at most 512 KiB (`MaxEndpointBodyBytes`).

The limits of plugin metrics live in `MetricsWireLimits` and bind both sides: a pool collects at most 256 meters and
1024 instruments; a meter, version or instrument name is at most 255 characters, a unit 63 and a description 1024; a
tag set holds at most 32 tags, a key at most 128 characters and a text value at most 256; an instrument advises at most
64 bucket boundaries; in one flush an instrument keeps at most 2000 tag sets and at most 8192 histogram values; an
integral value, sum or bucket boundary is at most 2^53 in magnitude (`MaxExactInteger`); a report is at most 768 KiB,
and the pool flushes every 5 s (`FlushInterval`). The pool leaves out what is over a limit, and the backend refuses a
report that is. The pool also leaves out what the backend would refuse whatever the plugin did: a value that is not
finite and a negative delta on a counter are dropped and counted when they are heard, a double counter sum that
overflows to infinity is dropped and counted when the round is flushed, once the pool has used all 2^31 - 1 instrument
identifiers it collects no new instrument, and once it has used all 2^31 - 1 meter identifiers it collects no new meter
but still the new instruments of the meters it holds.

A failed answer carries a code, a message and optionally error data. The sender cuts the code to 128 characters, the
message to 2048 and the data to at most 8 entries, with keys and values of at most 512 characters each; an entry
beyond the eighth is dropped, and of two keys that are equal after the cut the first is kept. A cut never splits a
surrogate pair. The receiver applies the same limits to what a peer sends, writes a line break in a code as `\r` or `\n`
before it cuts, so that no caller logs a code that forges a log line, and drops an entry whose value is null, so
the caller's `PoolCallException` never exceeds them whatever the peer wrote; its data is empty when there are none. A
request that does not fit into a frame of 1048576 bytes fails that call with `request_too_large` before anything is
written, and the session carries on; an answer that does not fit fails with `response_too_large`.

A text that a pool sends beyond a failed answer meets one of three policies, by what the backend does with it. A text
the backend logs, shows or stores is cut to `PoolCallLimits.MaxErrorMessageLength` (2048 characters) without a notice:
the menu entries (views and navigation), the instance facts (the discovery provider type, the onboarding kind and
display name, and the plugin version), the candidates of a discovery scan, the message of a health report, the retry and
error messages of a flow result and the entries of an action list. A text that names a part the backend registers is not
cut but refuses that part alone: every text of a described block, trigger type or alert subscriber that is missing or
longer than the bound, logged at Error. A text that is an identifier the backend keys on refuses the answer as
malformed: a flow step id longer than the bound fails the call, and so does an observed data kind that is null or longer
than the bound in the create answer. The factory section of a description (display name, description, configuration
schema, discovery matchers, requested permissions, device types and hosts, and the deployment manifest) and the counts
of blocks, ports and options have no bound of their own beyond the frame of 1 MiB.

The baseline host services call the backend through `host.audit`, `host.device-event`, `host.issue.raise`,
`host.issue.clear`, `host.protect` and `host.unprotect`; each of these calls carries a 30 s deadline and the owner of
its binding, the instance or, for a type scope, the plugin type. The `host.lease.*` calls carry the instance as owner,
with 30 s for acquire and release, and `host.lease.check` is a reserved call with 5 s; the `host.holder.*` calls carry
45 s and the instance as owner. The ordered calls (audit, device event, issues and the camera signals of a WebRTC
session) also carry a lane, which is the binding id (`PoolOwners.Lane`), so the backend handles the ordered calls of one
binding in the order they were sent, and the calls of a copy that outlived its restart do not queue behind those of its
replacement; `host.protect` and `host.unprotect` carry no lane. Calls from the backend to the pool carry no lane: the
manager's instance lane orders an instance's lifecycle calls, and the other calls to the pool are not ordered with
respect to each other. A pooled plugin's log lines are not host calls: the pool writes them to its own output through its logger factory, under
the category `Plugin.<plugin type id>.<instance id in N format>` (for a type scope the subject id stands for the instance
id), and drops a line below the lowest level the backend's logger for the binding had enabled when the instance was
created or the scope opened, and never follows a later change. That level is read from the backend's category of the
binding: `Plugin.<plugin type id>.<instance id>` for an instance, `WorkflowTrigger.<plugin type id>` for a trigger scope
and `WorkflowBlock.<plugin type id>` for a block scope; a flow scope has a logger that writes nothing, so its level is
`None` and the pool writes none of its lines. The pool's console filter lets every `Plugin.` category through down to
Trace, so the grant alone gates a line. The logger is not enabled for `LogLevel.None` or for a level `LogLevel` does not
define, and such a line is written nowhere. The pool's console queue drops a line when it is full instead of holding
the plugin back. The backend does not see these lines, so its secret masking does not apply to them (see [secret
masking](../operations/observability.md#secret-masking)). Data protection blocks
the calling thread, because the plugin contract is synchronous. When the session ends the pool waits at most 5 s for its
scopes and instances together to stop and dispose before it exits.

A plugin's own metrics travel the other way. The pool process holds one listener for the session, not one per instance:
it hears every instrument of every meter named `Reeve.Plugins.*` that the pool's plugins create, folds the measurements
of five seconds (counters and up-down counters summed per tag set, a gauge's last value, every histogram value) and
calls every observable instrument once in the same round, on its metrics loop. It then reports the round with
`host.metrics.report`, owner `pool:metrics`, a 30 s deadline and one call in flight at a time; a round that does not
fit into one report of 768 KiB is sent as several, one after the other; the samples of an observable instrument are
never split, and those that do not fit into the current report are dropped and counted. The report declares the
instruments the backend has not been told about, each with its meter, carries the measurements, and lists the
instruments whose meter was disposed. The pool does not track which meters the backend holds: every report that
declares an instrument declares its meter too, and the backend takes a declaration it already holds with the same
content as no change, so a meter the backend disposed with its last instrument is created again by the next report that
declares one of its instruments. A round that is split reports the completions first, so that the backend's mirror never
holds the disposed and the new instruments together beyond its limits. The stream belongs to the session, not to an
instance: an instance's disposal ends nothing of it, and a meter is completed when the plugin disposes it or when the
session ends. The backend keeps a mirror per pool replica, a set of `Meter` objects of the same names, versions, tags,
instruments, units and descriptions, so the exporters read them like any other meter; the mirror is disposed with the
session. It validates a whole report before it applies any of it: an identifier
that is not positive or is declared twice, a meter outside the namespace, a name, tag or instrument over a limit, a
point on an observable instrument or an observation on another, a negative counter value, a value that is not finite or,
for a whole-number instrument, not a whole number within 2^53, a bucket boundary that is not finite, boundaries that are
not strictly ascending or, for a whole-number instrument, a boundary that is not a whole number within 2^53, an
observation of more than 2000 samples, an instrument that names no meter, a measurement of an instrument that is unknown
or completed, and a mirror that would exceed 256 meters or 1024 instruments refuse the report as a whole with
`malformed_request`, and nothing of it is applied. Two cases are accepted and change nothing, because they come from a
report whose answer the pool did not receive and that it sends again: a declaration that repeats a held one with the
same content, and the completion of an instrument the backend no longer holds. A declaration under a held identifier
with other content is refused. The measurements of a report that fails are not sent again: the pool counts them as
dropped and states the count in its next report, and the backend logs a warning with it; the declarations of the failed
report are sent again. The pool sends no final report: it tears down after its session has ended, so the measurements of
the last seconds are lost, and a pool that restarts starts its counters from zero. A plugin that ships its own copy of
`System.Diagnostics.DiagnosticSource` creates instruments the pool does not hear.

### The backend answers the pool's host calls and stands in for the plugin

The backend answers the 90 `host.*` targets: the six baseline targets by calling the binding's own host services:
`host.audit` passes the metadata on as JSON, `host.device-event` calls the sink member its
kind names, `host.issue.raise` and `host.issue.clear` call the issue registry, and `host.protect` and `host.unprotect`
call the binding's data protector. The gated targets are listed in [a pooled plugin's host
services](#a-pooled-plugins-host-services), the four egress targets are described in [a pooled plugin's HTTP
egress](#a-pooled-plugins-http-egress), the storage targets in [handles and object
storage](#a-pooled-instances-handles-and-object-storage), and the six lease and holder targets in [the connection
lease](#a-pooled-plugin-holds-its-connection-lease-through-the-backend), and `host.metrics.report` records a pool's
plugin meters on the replica's mirrors (see the paragraph on plugin metrics above); `host.tls.roots` answers from the
backend's TLS options to any binding of the calling replica, with no grant, because the roots are public certificates.
Apart from `host.metrics.report`, `plugin.files.list` and `plugin.files.read`, which belong to the session and carry no
binding, a call resolves its binding among the bindings of the replica it arrived from. The backend gives every binding
a binding id, `plugin.create` carries it for an instance and `plugin.scope.open` for a scope, and the pool sends it as
the request meta `binding` (the id in `N` format) of every host call. `HostEndpoints.Handle`
checks, in this order and before any handler runs, that the meta holds a binding id of this replica, that the id the
request names (the instance id, or the subject id of a scope) is the subject of that binding, and that the kind of the
binding is one the target accepts. A call whose meta holds no binding, a value that is not a `Guid` in that format, the
id of a binding that is gone, such as a previous copy that is still running in the pool, or the id of a binding whose
subject is not the one the request names is refused `instance_unknown`; the message names no instance. A binding has a
kind, Instance or Type. An Instance binding belongs to a plugin instance, and its subject is the instance id; a Type
binding belongs to a type scope, and its subject is the subject id the scope was opened with; a new Instance binding
replaces the bound one of the same subject, which is ended and cleaned up, while a Type binding never replaces anything
and is ended when it is unbound or its replica is lost. Every target accepts both kinds except these: the `host.lease.*`
and `host.holder.*` targets, `host.oauth.refresh-context.set` and `.clear` and
`host.camera.signal` accept Instance bindings only, and `host.trigger.fire` and `host.block.secret.reveal` accept Type
bindings only. A target refuses a binding of the other kind `facade_not_granted`. A copy that outlives its replacement
therefore reaches none of the new copy's leases, handles or refresh context. The OAuth refresh context
registered through `host.oauth.refresh-context.set` belongs to the binding that registered it: the clear of another
binding, or the unbind of a replaced one, leaves it in place. In the pool, the host services of an instance are closed
once the plugin's dispose has returned or thrown: every host call made through them afterwards throws
`ObjectDisposedException` without reaching the backend. Abandoning the dispose call closes nothing: a dispose that never
returns leaves the host services open for as long as the plugin's dispose runs, until it returns or the pool process
ends, and the backend's binding check alone stops such a copy. A facade that throws fails only that call, so the session
carries on, and the failure travels as a code with string data. `HostFaultMapping` maps
`PluginPermissionDeniedException` to `permission_denied` (data `permission`), `PeerPluginNotAvailableException` to
`peer_not_available` (data `pluginTypeId` and, when its message has one, `detail`), `PeerPluginAmbiguousException` to
`peer_ambiguous` (data `pluginTypeId` and `matchCount`), `PeerInvokeException` to `peer_failed`, a
`CryptographicException` or a type derived from it, such as an unprotect of data protected under a lost key ring, to
`cryptography_failed` with its message and no data, an `ArgumentException` or a type derived from it to
`argument_invalid`, and `NotSupportedException` and `InvalidOperationException` themselves, never a derived type, to
`not_supported` and `invalid_operation`. The caller's errors of a facade are mapped by type: a device, scene, workflow
or helper that is not found (`DeviceNotFoundException`, `SceneNotFoundException`, `WorkflowNotFoundException`,
`HelperNotFoundDomainException`), a device or scene the owner may not use (`DeviceAccessDeniedException`,
`SceneAccessDeniedException`), a device that is offline (`DeviceOfflineCommandException`), a plugin that takes no
canonical commands (`TypedCommandsNotSupportedException`) and a helper that is not a counter
(`HelperNotACounterDomainException`) become `invalid_operation`; an `InvalidDeviceCommandException` and a
`HelperInvalidValueDomainException` become `argument_invalid`. A `PoolCallException` keeps its code and data. An `OperationCanceledException`
that a facade throws while the call itself is not cancelled means the host cancelled the work, for example on its own
timeout: it is answered `host_cancelled` with the exception's message and no data. Once the call itself is cancelled, by
the caller or by the deadline, nothing a facade throws is mapped or logged, because nobody waits for the answer. With
the call live, anything else is `host_failed` with the exception's type name and message and no stack trace, inner
exception or other text. Only `host_failed` is logged on the backend, at Error with the exception, the target and the
subject id and never the request, except a `DeviceCommandTimeoutException`, which is a device adapter that did not
answer and is logged at Warning; the mapped faults are expected outcomes and are not logged. A call refused
`instance_unknown` or `facade_not_granted` for the kind of a binding writes one Debug entry with the target and the
subject id. In the pool, `HostCalls` turns the code back into the SDK exception of the same type, with the message, and
the type id and match count for the peer exceptions: `host_cancelled` becomes an `OperationCanceledException`,
`cryptography_failed` a `CryptographicException`, `deadline_exceeded` a `TimeoutException`, `request_too_large` an
`ArgumentException` that names the target and the frame limit, and any other code, or a code whose data lacks a member
it needs, a `HostCallFailedException` that names the target and carries the code and the data. The detail of a
`PeerPluginNotAvailableException` travels in the error data and is cut to the data limit (512 characters), so a longer
detail does not come back whole. A call for a gated facade the binding's host services do not hold is refused
`facade_not_granted`. The baseline calls (audit, device event, issue, log) wait on the binding's lane; the data
protector blocks its calling thread and carries the owner but no lane. A canonical state whose JSON does not fit its
device type is refused `value_not_carried` with the device type in the message, and the sink is not called. The same
code refuses a value the pool converts before it sends, such as the metadata of an audit entry or of an issue, or a
canonical state, when it cannot be carried; the plugin gets an `ArgumentException` with the message, as a faulted task.
A member of a request that the session itself serializes and cannot write is refused `malformed_request`.

A pooled plugin appears to the backend as an ordinary `IPluginFactory` and `IReevePlugin`. The factory answers from the
declaration read from the plugin's manifest and makes no pool call to create a plugin.

The type descriptor, which the pool produces with `plugin.describe` and the manifest persists as its `declared`
section, has two sections. The factory section holds what the plugin factory declares: the display name,
description, category, configuration schema, discovery matchers, requested permissions, device types and hosts, and
whether the factory supports the config flow, that is whether it is an `IConfigFlowFactory` with a start step. The
backend lists a pooled type with that answer. The parts section holds the workflow blocks, the workflow triggers and the
alert subscribers of the assembly, ordered by block type id, trigger type id and class name, each in ordinal order,
whatever order the registrations list them in. A block entry is one per block factory with
every member of `IWorkflowBlockFactory`
except `Create()`: the ports, the configuration fields, the flags, the type parameters and the sub-canvases with their
ports. A port type travels as the text the block declared, and a port that holds secret values travels as `Sensitive`. A
trigger entry is one per trigger factory of every `ITriggerPluginRegistration` with every member of
`ITriggerPluginFactory` except `Create()`: the trigger type id, the display name, the description, the configuration
schema (the plugin configuration fields, a sensitive field travelling as `Sensitive`) and the fire payload schema (name,
type and description of each field). An alert subscriber entry is the full name of a concrete class of the assembly that
implements `ISystemAlertSubscriber`; the scan lists the classes and constructs none. `plugin.describe` lists the parts
of the whole assembly for any type id of it, so every type id of an assembly answers the same blocks, triggers and
subscribers. An assembly with workflow block registrations and no plugin registration, a block-only plugin, is described
with no factory section; an assembly whose plugin registrations export no factory for the requested type id is still
refused `type_not_found`, and the backend refuses to create an instance from a descriptor without a factory section. A
registration whose constructor, `GetWorkflowBlockFactories()` or `GetTriggerPluginFactories()` throws, and a block
factory or trigger factory whose getter throws, fail the describe with `factory_failed` naming the class. A describe
answers for the whole assembly, so one block or trigger that cannot be described fails that describe. The backend keeps
no copy of a descriptor and does not call `plugin.describe` when it registers a type or installs a plugin: it reads what
a plugin declares from the `declared` section of its manifest. It calls `plugin.describe` once for each pool process and
assembly, before the first use of a type, to check that section against the assembly ([the pool verifies a type before
its first use](#the-pool-verifies-a-type-before-its-first-use)). A manifest whose declaration has no factory section
never runs an instance (`no_factory_declared`).

Before it loads the assembly, `plugin.describe` checks that the host has every type the plugin uses of a host-shared
assembly. It reads the assembly's type references from its metadata, runs no plugin code and resolves each reference to
a shared assembly in the pool's default context, so a type the host removed is found, also when the plugin names it only
as a generic argument such as `List<IRemovedFacade>`. A plugin that uses such types is refused
`preflight_host_type_missing` with "The plugin uses <type> (<assembly>), ..., which this host does not provide; install
a release built for this host.", the types sorted and each named once. A nested type of a host type that exists is not
seen: the runtime resolves it at first use and its own text names it, so the describe of such a plugin succeeds. The
check reads the type references of the entry assembly only, so a member the host removed from a type that still exists,
and a host type that only a second assembly of the artifact names, are not seen either; the plugin fails at the first
call that touches them, with the runtime's text. The `reeve-plugindev validate` runs the same check before a build is
installed. The pool checks host types each time it describes an assembly. An assembly that cannot be read is answered
`assembly_not_loadable` with its file name.

### The manifest holds the declaration of a native plugin's code

A native plugin's `reeve-plugin.json` carries a top-level member `declared`, which a native plugin needs: the persisted
form of the type descriptor, the factory section and the parts section the pool describes, under
`declared.schemaVersion` (1; this build reads 1 and later). Its records are a published contract that grows only by
members a reader can do without; a member a reader requires raises `PluginDeclarationSchema.Minimum`. The backend builds
the factory, the discovery matchers and the parts of a native type from the section: at boot, at a hot registration and
when an instance starts, it loads no plugin assembly to do so. A native manifest without `declared`, or with a
`DeclaredProblem`, is still read, but the type is refused where the backend builds it (`declaration_missing` or
`invalid_declaration`, with a problem text that says to update the plugin) and where a release is admitted; its
instances fault with that text and its registration occurrence carries it.

`ParseManifest` and `InstalledPluginManifest.TryRead` read the member and never refuse the manifest because of it. The
manifest carries either `Declared` or, beside every other member read in full, `DeclaredProblem`: for the problem `PluginDeclarations.Read` reports (a
member that is absent, null or of the wrong type, a text longer than 2048 characters, more than 256 blocks, 64 triggers,
64 alert subscribers or 256 entries of any other list), and, for a declaration with a factory section, for the first
error `PluginFactoryRules.ValidateDeclared` finds. That check runs the checks of `Validate` on the described
values (the display name, the configuration field names, the discovery matchers, the requested permissions, device types
and hosts) and leaves the OAuth check to the config flow and the `config:` host-token check to `pack` and the install
gate. The deployment, the requested permissions, the consent judgement, the update gates, the pruner and the restore of
a replica's files read the manifest whatever `DeclaredProblem` says.

The points that admit code refuse on a missing declaration and on a problem. The install and update gate, which every
manual, marketplace and automatic update goes through, checks the declaration first, before consent, download and
signature. It refuses a native release without `declared` with `declaration_missing` and one with a problem with
`invalid_declaration`, with the problem text; it audits the refusal as `plugin.install.failed` (an automatic update as
`plugin.autoupdate.applied` with `success=false`) and writes nothing. After the signature and the update confirmation it
judges what the section declares and loads no assembly: a section with no factory and no part is refused as
`nothing_declared`; a block the workflow library refuses, as `block_declaration_refused`, naming the block ids and a
fixed reason category per block; a trigger type or alert subscriber the backend refuses, as `invalid_declaration`,
naming the check that failed; a `config:` host token that names no declared text field, as `invalid_manifest`. A pending
approval parked on a release without a declaration is refused the same way when it is approved. The GitHub and GitLab
sync and the OCI walk skip such a release as they skip any release they cannot use: it is logged and never recorded in
the repository's last sync error, an OCI tag is rejected, and a row synced earlier stays as it was. The auto-update pick
drops a native release without a usable `declared` before it picks, so a row synced before the upgrade is neither picked
nor refused again on every pass, and it is not a host hold. The re-pull and the restore from the artifact store do not
look at the declaration: a replica gets the files of an installed version back, and the catalogue refuses its code.

A manifest of more than `PluginManifestLimits.MaxManifestBytes` (1 MiB) of UTF-8 is refused with `manifest_too_large`
by the same points, before they parse it. The GitHub and GitLab downloads and the OCI client's read of the config blob
stop at the same cap. The two readers check no size, so a manifest that was admitted stays readable.

The backend cuts the following texts a pool answers to 2048 characters, the limit of an error message: the kind and
the reason of a redescribe result, the message of the health report from a start and from a health read, and the channel
name and error message of a test notification result, and the type, the identifier and the suggested plugin type of a
discovered candidate and the node id and fabric id of a commission result.

Starting the plugin reads the pool of its type once, waits for the local replica of that pool, asks `PoolFileOffers`
what the pool is told about the build ([what a pool is told about a
build](#what-a-pool-is-told-about-a-build-and-the-two-calls-that-serve-it)) after the type's verification, and a build
that cannot be listed fails the start with the text that names the file, with nothing bound or granted. It then opens
the instance's egress credentials, binds the instance to the replica before it calls `plugin.create` with the 30 s
lifecycle budget, so host calls made while the plugin is created are accepted, then calls `plugin.start` with the same
budget; a failure attempts `plugin.dispose` once while the instance is still bound, so the host calls of its dispose are served, and unbinds the instance afterwards. A start that is cancelled, which
includes one that hit its 30 s bound, unbinds first: the plugin manager disposes the host services as soon as it stops
waiting, so the binding refuses every host call that arrives after the start's token is cancelled, and the dispose of
that copy gets no host services. A start whose pool answer arrives after its token was cancelled ends cancelled the same
way, and a start that finished inside its bound keeps accepting host calls whatever happens to the token later. The
input, notification sink, output and peer call contracts the pool names are exposed as proxies that call the matching
`plugin.*` targets. A pool call that fails maps to `NotSupportedException` for `plugin_not_supported`,
`TimeoutException` for `deadline_exceeded`, and otherwise to `PooledPluginCallException` carrying the code. The plugin
keeps the id of the replica it started on and calls through `PoolCalls`, which looks the replica up for every call, the
lifecycle calls and the health refresh included: a call after the replica was lost or abandoned fails at once with
`session_ended` and the text "The pool '{id}' that runs this plugin is not connected.", which names the pool, without
reaching the old session, and a stop of such an instance completes without a call. `PoolFailures` holds the texts. A
start whose binding fails closes the egress credentials it opened.

A scope open waits for no replica: a pool is away until its container has been started again and has dialled,
which a wait of seconds rarely covers, so with no live replica the open ends at once with a `PooledPluginCallException`
of the code `pool_not_running` and the not-connected text that names the pool, and never with a cancellation, because a
holder reads a cancellation as "was cancelled". What each holder does with it: a workflow block fails with the retryable
`plugin-pool-lost` and keeps the text, so a later execution of the run opens again, and the workflow's retry rule
applies; a flow answers its loss answer (`Retry` for a submit) where it has one and otherwise fails with the pool's
not-connected text; a trigger arms again at the pool's publish, as after a lost session; an alert subscriber logs the
failure and drops the alert. The verification of a type describes it through `PoolCalls`, so a replica that is
unpublished or lost is not called and the verification ends as a session end.

`GetHealth()` never blocks and never throws. It returns the last report and, when no refresh is running, starts one with
a 2 s deadline that includes the time the refresh waits for a free place at the gate, so a read sees the answer of the
refresh before it: the health the backend shows lags the plugin by one read. The first report is the one `plugin.start`
answered. A refresh that misses its deadline stores `Unhealthy` ("The plugin's health getter did not answer within
2 s."), and one that fails in the plugin stores `Unhealthy` with the plugin's message. After the replica is lost or
abandoned the report is `Faulted`.

The menu follows the same rule. `PooledPlugin.Menu` returns the last menu without waiting and, when no refresh is
running and the instance has one of the three contracts, starts one `plugin.menu` call under `PoolDeadlines.Call`; a
read sees the answer of the refresh before it, so a change of `Views`, `NavigationEntries` or `InstanceActionFlows`
shows one read late. The first menu is the one `plugin.start` answered, and a restarted instance starts from its own
start answer. A member whose list holds a null element or an entry with a null identifier or label is a failure of that
member, as a getter that throws is: its list is null and the failure names the member and the exception type, never a
message. The backend cuts the identifiers and texts of the view, navigation and action entries to the error message
limit. A refresh that fails keeps the last menu. Each failure of a refreshed menu is logged at Warning with the
instance id, the member and the exception type, cut to `PoolCallLimits.MaxErrorMessageLength`. An instance with none of
the three contracts is never asked for its menu. The backend keeps the facts of the create answer, cut to the same
limit (the observed kinds kept whole, as they are refused over it), and a change of them is not seen until the instance
is created again.

### The pool verifies a type before its first use

The manifest's `declared` section is a claim about the assembly beside it, and the pool is the only place that can read
the assembly. `IPooledTypeVerification` checks the claim before the first use of a type on a pool process:
`PooledPlugin` before `plugin.create` and `PooledScopes` before `plugin.scope.open`, so nothing creates an instance or
opens a type scope from an assembly that was not described. Both pass the type, its version, the assembly path, the
SHA-256 of the file and the declaration the backend built the type from. The check asks `PoolFileOffers` what the pool
is told about the build, after its check of a lost replica and before it creates its budget, so listing a large build
spends none of it, and sends `plugin.describe` on the urgent lane with a budget of 30 s
(`PooledTypeVerification.DescribeBudget`), naming the assembly as the offer says: the entry within the build and its
digest. It compares the answer with the declaration through `PluginDeclarations.FirstDifference`, which leaves out the
schema version at the top and so lets a manifest of a later schema version match.

A match is kept for the replica's process, the type, the hash and the declaration, and is dropped when the process is
lost: a new pool process describes the assembly again, so a file that was replaced while the backend ran is found at its
first use on the new process. Callers that arrive while a describe runs share it, so sixteen block executions that are
the first use of one type make one call and receive one answer. A caller that gives up stops waiting and leaves the
describe to the others. A match or a refusal answers for the declaration it judged only: a file that two releases share
is described once for each distinct declaration, so the refusal of an update does not answer for the installed release
that runs the same file.

A difference refuses the type with `declaration_mismatch`, and the text names the first differing member path, for
example `parts.blocks[1].inputs[0].type`, and no value. A describe that fails with `assembly_not_loadable`,
`type_not_found`, `factory_failed`, `preflight_host_type_missing`, `plugin_failed`, `response_too_large` or
`malformed_response` judges the artifact and refuses the type with the pool's code and text, which names the host types
the plugin lacks for `preflight_host_type_missing`. The refusal is kept on this replica only, for the type, the pool,
the hash and the declaration, until the type is registered again, reinstalled or released, or the backend's process
restarts: every later use of that declaration in that pool fails with it without a pool call, and only a match for the
same file and declaration in the same pool clears it, never a match for another file, another declaration of the type or
another pool. A type that is refused in one pool is described again in another pool and can pass there, and the pass
leaves the refusal of the first pool as it was. The refusal has one stored text, the problem, which ends with the pool
that refused, and the registration occurrence reads `code: problem`. The failure built from a kept refusal, which the
instance faults with and a block's failure and the assignment's answer read, is `code: problem`; one sentence
follows it, added where the kept refusal's failure is built: "This verdict is kept
until the type is installed again or the backend restarts; a restart of the pool does not clear it." The first answer of
a describe whose refusal was not kept, because its replica was lost meanwhile, does not carry it. A restart of a pool's
process clears no refusal, and a move of the type to another pool is no
way out: it brings the instances back without the type's blocks, triggers and alert subscribers, which only a
registration or the backend's boot adds again. The way out is to install the type again, the same version included, or
to restart the backend. A block failure keeps the failure's text instead of the texts of an execution that ran out of
room or lost its pool. When it is first kept, it is recorded as the type's registration occurrence as `code: problem`,
logged as an error that names the pool, audited as `plugin.load.rejected` with the type, the pool and the code, and,
when the refusing pool is the pool the type is assigned to, the pooled parts registrar withdraws the type's workflow
blocks, trigger types and alert subscribers with the problem as the reason. A refusal in a pool the type is not assigned
to withdraws nothing: the type serves in its own pool. Where the pool is hosted by another backend, the verification runs at the host only (at the scope open, the start and the assignment): the host withdraws the parts and records the fault, and the other backends keep the parts registered and learn the refusal as the failure of the forwarded call. The withdrawal waits for the type's activation gate in the
background, so the refused call, which can be a block execution or the open of a scope, never waits for a hot install
that holds the gate, and it withdraws only while the owner that was refused, identified by its assembly path and
version, is still the current owner of the type: a reinstall that registered another owner meanwhile keeps its parts.
The registry keeps the type's factory, so the listing keeps showing the type with `isLoaded: true` and `loadError:
null`; it does not show the refusal. The refusal is shown by the faulted instances' health and by the replica's
registration occurrence. The occurrence is a record of what happened and stays until the backend's process restarts:
ending the refusal, by a match, a reinstall or a release, does not remove it, and a match in another pool does not touch
it. The instances of the type fault with the failure built from the refusal, as above, and the recovery retries them as
it retries any start.

A failure that does not judge the artifact keeps nothing: a `PluginFilesUnreadableException` (this host cannot list the
build, so no describe is sent and the use fails with the text that names the file), `plugin_files_unavailable` (the pool
could not fetch or check the files), `pool_not_running` (a replica that was already lost when the describe was to be
sent, or a pool that has not come up), `deadline_exceeded` (the pool '{id}' did not describe the type within 30 s),
`session_ended` (the pool ended while the build was listed or the describe was running; the text names the pool for
every pool), `busy` and `handler_failed`, a fault of the pool's handler, fail the use that asked, and the next use
describes again. A block whose first use meets a lost, absent or overrunning pool (`pool_not_running`, `session_ended`,
`deadline_exceeded`) fails with the retryable `plugin-pool-lost` and the verification's text; a block that meets
`plugin_files_unavailable` fails with a non-retryable block failure whose text starts with that code, and one that meets
a build this host cannot list fails with the exception that names the file. A hot install and the release of a type
forget the type's verdicts and its refusal. A text that an assembly builds from its runtime environment differs from the
packed declaration on some hosts and is refused at its first use with `declaration_mismatch`, so a plugin builds its
declared texts from constants ([the declaration](../development/plugin-authoring.md#the-declaration)).

### The pool process is the unit of isolation

The backend authenticates the pool process, not the instance or the scope. A host call carries a subject id (an instance
id or the subject id of a scope) and its binding id, and the backend checks both against the bindings of the replica the
call arrived from; it cannot tell which instance or scope in the process made the call. Plugin code can therefore name
any binding its pool holds on every `host.*` call, because the pool holds the subject ids and the binding ids of all of
them in one process. Within the grant of the binding it names, that includes reading its tokens and its configuration,
using its egress grant and, for an instance, taking its leases and setting its OAuth refresh context. The checks the
pool makes before such a call, such as the refusal to register a refresh context for another instance, protect against
mistakes and are not a boundary.

The pool holds the proxy credentials of each binding in memory, so other plugin code in the same pool can read them.
They cross the network between the pool and the proxy in clear (on the pod network for a pool on Kubernetes, which dials
the backend pod's address) and protect one binding and its allowlist, not the backend. That hop carries in clear,
besides the credentials, every destination host name and port and the whole request and answer of a plain-HTTP target,
and TLS on the pool's gateway URL (`REEVE_POOL_URL`) does not cover its port. A type runs in the pool it is assigned to ([pools and the
assignment of a type][pool-assignment]), and every type of one pool shares that process and its boundary; no
configuration separates two pooled types of one pool from each other. See [known limitations][pool-egress-limits] for
the consequences for egress.

[pool-egress-limits]: security/known-limitations.md#a-plugin-reaches-the-network-through-the-proxy-only-by-its-vended-client
[pool-assignment]: #pools-and-the-assignment-of-a-type
[trigger-registration]: #the-workflow-trigger-types-of-a-pooled-type-are-registered-from-the-manifest
[trigger-scope]: #a-workflow-trigger-runs-in-a-type-scope
[trigger-backend]: #the-backend-arms-a-pooled-trigger-in-a-type-scope
[alert-scope]: #an-alert-subscriber-runs-in-a-type-scope

### Pools and the assignment of a type

A pool is a pool process the backend talks to, and every pool has a row in `integration.plugin_pools`: its id (a DNS
label: 1 to 63 characters of lowercase letters, digits and hyphens, beginning and ending with a letter or digit;
`default` is an id like any other), its name, the hash of its token, its creation time, its required process count
(`required_processes`, 0 or 1, 1 by default, which the alert reads: [a pool no replica hosts, on a clustered
host](#a-pool-no-replica-hosts-on-a-clustered-host)) and its default flag (`is_default`). A partial unique index,
`ux_plugin_pools_single_default`, allows at most one row with the flag, so there is one default pool or none. Every
pool, `default` included, is a process that connects to the backend ([the connection of a
pool](#the-connection-of-a-pool)). The entity `PluginPool` is where the backend's rule on the shape of an id
lives; the pool process checks its own pool id at its own edge.

The assignment of a type to a pool is a row of `integration.plugin_pool_assignments`: the type id and the id of a pool,
which a foreign key keeps (a pool with an assignment cannot be deleted). A type is **placed** when it has a row and runs
only in that pool. A type with no row is **unplaced** and does not run: `IPoolAssignments.PoolOf` answers `null` for it,
and answers `null` for every type before the first generation exists. The pool's start path refuses an unplaced type
with `plugin_type_unplaced`, whose text the instance's health shows (`Faulted`), and the start failure records no
back-off, as for a missing pool. An install of a native type with no row writes the row in the save that records the
installation, into the pool the request names or else the default pool, and refuses with `install_pool_required` when
it names none and no pool is the default; an update of a placed type writes nothing, so a type keeps its pool whatever the
default becomes. With no pool row at all every install and update from a repository is refused with `no_plugin_pool`.
The reader of `PoolOf` is the `plugin_pool_assignment` generation, as the generation guard
reads the grants, so a replica answers from the assignments it has applied; when a generation places a type that the
previous generation had none for, the assignment convergence asks the instance manager to start that type's waiting
instances, with no restart. The assignment is captured for the cluster by its type id. A pool row is captured too, as the
change-log type `plugin_pool` keyed by the pool id as stored; its captured columns are the id and the token hash, so a
rename, a change of the required process count and a change of the default flag capture nothing, because no replica keeps
a pool's name, count or default flag in memory: the install reads the flag from the database. The `plugin_pool` generation
holds the token hash of every pool row by pool id, and it is rebuilt whole from the table, which has a few rows. The
gateway admits every session by the hash of its token in that table, so a rotation closes the session of any pool.

#### Creating, rotating and deleting a pool

The requests that create, rotate the token of, delete and list a pool, the controller that reaches them and the
refusals each answers are in
[what a pool request answers](#what-a-pool-request-answers).

#### Moving a type

The request that assigns a type is `IPluginPoolService.AssignAsync` (`PluginPoolService`), which `PluginPoolsController`
reaches with `PUT api/plugins/pools/{id}/types/{pluginTypeId}`, no body, answered 204; a type with no row is assigned the
same way. A repeated request is answered 204 again. It refuses before it writes: [a move
reports](#a-move-reports) lists each refusal in the order of the checks. The one verification it waits for is the type's
verification in the target pool, bounded by the verification's own deadline (a describe, 30 s). The row and the audit
entry `plugin.pool.assigned` (the type, the pool it left, null for an unplaced type, and the pool it entered) are
written in one save. On a clustered host a replica that holds no session of the target pool
forwards the request to the host of the pool (`pool.assign` of the type forward, bounded by 90 s), which runs the
checks that follow, the verification and the write under the acting user and never forwards again, because the
verification needs the pool's own session. `not_pool_host` is what the request answers only when no host is known or the
host lost the pool's session meanwhile. The host reads the grace of the type's current pool from its own
sessions; a move made while another backend holds that grace can run the instance in two processes for at most one
grace, which the grace ends. The assignment carries no
version check and no window check: the change-log type is additive. No pool is created or assigned on a cluster until
every replica runs the build that admits pools ([a clustered host and its pools](#a-clustered-host-and-its-pools)).

A move to a pool lists the type's build before the describe, so a build that this host cannot
list, or whose list is larger than 768 KiB, fails the request with `plugin_files_unreadable` and no row is written ([the
file list of a build](#the-file-list-of-a-build)). After the move the first scope the
pool opens for the type checks the whole fetched build under the type host's lock, which delays the opens of other types
for the time of one hash. The check covers every listed file and every file present in the build's directory ([plugin
files in a pool](#plugin-files-in-a-pool); [known
limitations](security/known-limitations.md#a-native-plugin-is-not-contained)).

Two requests that meet are arbitrated by the database, with no lock and no retry. The row's primary key catches two
first assignments of one type, and the row's pool id is its concurrency token, so a request that updates or removes a
row another request moved or removed is detected at the save. The request that lost answers `assignment_changed`, and
nothing it did is kept. A save that finds the pool deleted answers `pool_unknown`. The deletion of a pool that loses
to an assignment answers `pool_has_types` with every type the pool is assigned when it is read again, installed or not, and the
session of the pool is not closed. The operator repeats the deletion or moves the types first; the service does not retry.

The row stays with the type's last instance: a placement changes only by an assignment in the panel, by the placement an
install or an update carries, by the uninstall of the type, and by the deletion of the pool. The deletion refuses a pool that holds an installed type, a type with a registered factory and a type that
declares parts and no factory; it removes the rows of the other types in the save
that deletes the pool. The uninstall removes the row in the save that removes the type's grants and consent, as a tracked remove, because a bulk
delete would write no change-log entry. A move that overtook the uninstall wins: the uninstall answers the 409 of a lost
race and removes nothing, which needs an uninstall inside the verification of a move and is rare. An assignment whose
type is uninstalled between the request's check and its save leaves a row for a type that is not installed; it holds no
pool, because the deletion of the pool removes it. The assignment of a type that is not installed, and the uninstall,
answer not found.

A native type that declares workflow blocks, trigger types or alert subscribers and no factory has no instance and is
placed like any other: the assignment verifies its build in the pool, the list of unplaced types names it with no
instances, and its parts stop answering `plugin_type_unplaced` once the row is applied.

A change of the assignment moves what runs in the old pool. The deferred work of the `plugin_pool_assignment`
generation runs `PluginPoolAssignmentConvergence`, shaped as the grant's: safe mode applies nothing, it waits for the
boot, and a walk repeats (`DeferredWorkRetry`: 15 s, doubling to 5 min) until it is settled or a newer generation
supersedes it. A walk catches its exceptions and counts itself unsettled. It runs in two halves.

The first half runs under one pass lock. It asks the trigger host to sync, which stops every pooled trigger whose scope is in
another pool than its type's and arms it again in the assigned pool in the same pass (a trigger reports itself lost
when its type moved), and the walk then requests a reload of the instances. It ends no scope itself: a scope of a flow,
of a run, of a trigger or of an alert subscriber is a scope grain, and a move leaves the grain in the old pool until
whoever holds the scope closes it. A trigger's old scope is closed by the stop the sync makes; an alert subscriber
retires the scope of the old pool at its next ensure or alert, and opens a new one in the assigned pool. A block execution
and a flow call are not cut: their scope stays in the old pool until the run or the flow ends. The walk then requests a reload of every running instance whose plugin runs in another pool than its type's
(`IRunningPluginPools`).

The second half runs outside the lock and waits for the reloads the first half requested, bounded by the supersession of
its generation, and then asks which instances are still misplaced. A move whose reload ends with anything but success,
"not applicable", "gone", "not started", a cancellation or the host's stop logs a Warning that names the instance, the
type, both pools and the result; the three that mean the instance no longer needs the move log nothing, as the grant's
reload ignores them. A walk that leaves some logs one Warning naming the type, the instance and both pools and is
unsettled; a walk that moved an instance logs one Information line for it.

The request is a lane operation of its own, `ReloadForPool`, beside the grant's. It is not scheduled twice for one pool:
a request for a pool that a pending one names joins that one, and none is scheduled for an instance that is not running
and has nothing pending. A stop supersedes it. On the lane the operation reloads the instance only when its plugin still
runs in another pool than the one its type is assigned to, and answers "not applicable" otherwise. The reload is the
reload of an operator: the judgement verifies the type in the assigned pool before anything stops, a verdict of that
pool keeps the old copy running and records the refusal as every refusal of a verification is recorded, and a judgement
that meets no pool (the assigned pool is away) refuses a move's reload as well, so that the old copy keeps
running until the pool is published and the walk's next pass moves it; an operator's reload does not refuse on that
ground. Any other failure of the judgement that is not a refusal lets the reload go on. The old copy then stops, and the
start binds in the assigned pool. A start that meets no pool records no failure and backs off nothing: the instance
stays stopped and the pool's publication starts it, as the recovery sweep does if the publication went unobserved. The
reload loads the installed target of the type, as every reload does, so a version that was installed and not yet
reloaded becomes the running one with the move. A request for a move does not reset the instance's recovery back-off,
while an operator's request resets it at once; a move's reload resets it when the old copy stops, so a move refused
before the stop keeps it. A refusal of a move's reload, whether of the entry, of the type's selection, of the egress
proxy address, of the assigned pool's verdict or of a pool that is not connected, records an occurrence only when its
reason differs from the one the latest occurrence of the same instance and version already holds, so the walk, which
repeats the request at its retry interval for as long as the refusal stands, leaves one occurrence and its first time;
the stretch ends when the instance starts again, and a later stretch records its own. A reload that no move requested
records every refusal. The walk keeps, in memory, the reason of the last move of each instance it could not make,
together with the pool the move was for. A reload that refused its target (its entry, its type, its egress proxy
address, the pool's verdict or a pool that is not connected) keeps the refusal's reason. A reload that was refused
because its lease was lost or its budget was spent, that failed to stop the instance, that stopped it or that was
skipped in safe mode keeps "the move ended with" and a readable name of that result. A reload that did not apply, that
found the instance gone or not started, that was cancelled or that was refused while the instance was stopping keeps
nothing. Any other failure and an exception are kept as "the move failed", never with their text. The list of pools
answers the reason as the move refusal of an instance that runs in another pool than its type's, while the type is still
assigned to the pool the reason was kept for; the walk drops it when the instance is moved or no longer runs in another
pool than its type's.

A start can finish after the assignment moved and after the walk. After its publish, which holds neither the lane's gate
nor the generation's activation, the start asks its plugin whether the type is assigned elsewhere and requests the move
itself, without waiting for it, because the wait would be for the operation that asks. The start's check and the walk
cover both orders: whichever finds the instance published and misplaced requests the reload, and the other joins it.

Each instance moves on its own lane, so while a move runs the type has instances in two pools. An instance whose
assigned pool refuses the type (a verdict) stays in the old pool; the other outcomes are in the table of the move. The
`IOutputPluginLocator` of an instance lists the running outputs of its type that run in its own pool process, so an
instance that has not moved yet is not returned to one that has, and the reverse; the locator does not reach across
pools ([the host facade](../development/plugin-authoring.md#using-the-host-facade)).

### A pooled type starts through the pool

One rule decides where a type runs, for an instance start, a flow, a scope and a trigger arm: the registry's factory is
a `PooledPluginFactory` and the type runs in the pool, or it is not and the backend calls it in place. Boot and a hot
install register a `PooledPluginFactory` for every type whose manifest declares a plugin factory. No option, no
list and no path test decides it. A factory a host registers itself is called in
place; that is a production path, and it needs no assembly on disk. Only a `PooledPluginFactory` whose
assembly is gone is refused.

The backend resolves the installed assembly from the manifest persisted beside it, for the version the install record
pins and, when several installations hold that version, from the installation directory the record names, and checks its
compatibility as for any instance. It then asks for the type's factory at that path (`IPooledPluginTypes.FactoryAt`):
the factory the registry holds when it is a `PooledPluginFactory` at that path, otherwise a factory made from the
manifest that owns the assembly. The owner is the outermost directory with a `reeve-plugin.json`, searched from the
configured plugin root that holds the assembly down to the assembly's directory and leaving staging out, as the boot
scan finds it, because a packed build sits under its framework directory. That is how an instance whose install record
pins another version than the registered one starts. The manifest passes the checks a hot registration makes before it
builds the factory: the entry file is a managed assembly and, under `Plugins:RequireSignature`, its signature verifies.
A start keeps the verdict per entry file, its length and its last write time, and drops every verdict when the trusted
signing keys change, on the wake every replica receives (the cluster-bus signal a trust or a revoke sends, and a managed
key list's own reload), so an unchanged file is not verified again until the keys change and a changed one is; a revoke
or a trust is judged again by the next start. The cluster-bus wake is best effort: a replica that misses it keeps its
verdicts until the entry file changes or the replica restarts. A managed reload is local to each replica, so it does not
depend on the wake. A refusal that does not repeat at boot (an unreadable file, unavailable signing information, a key
that is not configured) is not kept and is judged again on every start. Without `Plugins:RequireSignature` a start runs
the managed-assembly check only, which reads the file's metadata and no code. An assembly with no owner is refused with
`manifest_missing` and the text "belongs to no installed plugin version": it sits under no configured root, under a root
with no manifest on its path, under staging, or beside a manifest that cannot be read, which tells the operator to
reinstall the plugin. A refusal of the manifest (`declaration_missing`, `invalid_declaration`, `entry_dll_missing`, a
refused framework, `no_factory_declared` for a manifest that declares parts only, `not_a_managed_assembly`,
`signature_rejected`, `signing_info_unavailable`) fails the start with its problem text and records the occurrence; it
is logged at Error when it is new and below Error when the recovery sweep repeats it. The backend never falls back to
the registry's factory for an installed assembly. A start with no native path runs the registry's factory in place when
it is not a `PooledPluginFactory` (a factory a host registered itself), refuses a `PooledPluginFactory`
whose assembly is gone with `assembly_missing`, and for a type with no factory at all answers with the problem text of
the latest registration occurrence of the type, or "is not loaded" when it has none. Creating the pooled plugin starts
the pool part. A start does not wait for the pool: with no live replica of the pool it fails at once with the code
`pool_not_running` (`PluginCallCodes.PoolNotRunning`) and the text "The plugin type '{type}' cannot start while the pool
'{pool}' is not connected (pool_not_running).", because a pool is away until its container has been started again and
has dialled, which a wait of seconds rarely covers, and a wait would hold the boot pass, the loss walk and the sweep
behind it. The start logs the pool it bound in ("started in pool {PoolId}"). A start that met no pool
(`pool_not_running`, from the missing replica or from a verification that found its replica already lost) records no
failure in the recovery's backoff: the instance is due at every sweep while the pool is away, each sweep costs one start
(which fails at once and records an occurrence for the first start of a stretch only, so each stretch leaves one
occurrence and not one per sweep), and the supervisor of the pool starts the instance on the first ensure after the pool is reachable. No publication starts an instance. A plugin that ends its pool in its own create, start or describe is not started again at every restart of the pool; the supervisor backs it off. "Runs in a pool" is the start path's own choice: an installed assembly,
or a registered `PooledPluginFactory`; a type that starts in place (a factory a host registered itself)
is left to the sweep. The publication requests each start from the instance's lane, so a start already pending is joined
and not doubled; a publication that arrives before the boot has finished waits for it and starts its instances when the
boot finishes (a publication whose replica is lost by then starts nothing and writes no line), and in safe mode nothing
is requested; it logs one Information line when it requested at least one start. A failure of the request is logged at
Error and ends nothing. The sweep stays the net under a publication nobody observed. A publication that arrives while a
start of the same instance is between its look for the pool's replica and its failure joins that start and counts
nothing, so an instance whose start was running at the moment its pool connected can read faulted with
`pool_not_running` until the next recovery sweep: `Plugins:InstanceSweepInterval`, 60 s by default and between 1 s and 1
h. The sweep first runs 30 s after the host starts, or after one interval when the interval is shorter, and starts
nothing before the boot has finished. The instance stays faulted with the pool-not-running text meanwhile, and its fault
names a pool that is present again, so it is in neither list of [the pool's
alert](#a-pool-that-is-not-connected-raises-one-alert): it is not counted under the pool and raises no
`plugin.load_fault` until the next start gives it a fault of another kind or starts it. A start whose own
`plugin.create` or `plugin.start` call was running when the pool ended (`session_ended`), and a start whose verification
describe was running when the pool ended (`session_ended` as well), counts against the instance like any other failure
and backs off, so a plugin that ends the pool in its own start or in its describe does not end it again at every sweep.
A describe that ran past its budget (`deadline_exceeded`, with a text that says the type could not be verified because
the pool '{id}' did not describe it within 30 s) is a failure of the instance too and backs off: the pool is still up,
and the describe holds a pool thread until the plugin's code returns, so the backoff bounds how often it is repeated.
`PooledCallFailures.MetNoPool` is the predicate for a start that met no pool; `PooledCallFailures.CarriesNoVersion`
covers `pool_not_running`, `session_ended` and the overrun, the failures that no version is held to. The first failed
start of a stretch of "met no pool" failures of an instance is logged at Information as "Plugin instance {InstanceId}
({PluginTypeId}) waits for the pool {PoolId}, which is not connected." (the words come from `PoolFailures`; the failure
carries the pool, `AwayPoolId`, which the places that end a start with `pool_not_running` set: the missing replica and
the verification whose replica was lost before the describe). One Information line per instance and stretch is written
whatever pass met the absent pool. The boot pass's line and the loss walk's Warning for a restart that did not succeed
are Debug for such a start, the convergence's Warning for a start that did not take its row is not written for it, and
the sweep's "re-attempting start" line, the repeated failure and the sweep's outcome line are Debug while the stretch
lasts. `reeve_plugin_errors_total` is recorded only for a start logged at Error, so a start that met no pool is never
counted. The stretch ends when a start of the instance succeeds or fails for another reason, or when the instance is
stopped or started explicitly; a plugin grant convergence, which resets the recovery backoffs, does not end it; the next
"met no pool" is logged again at its level. A pool that is away is told to the operator by [its
alert](#a-pool-that-is-not-connected-raises-one-alert). The report has its own state in `PluginRecoveryBackoff` and does
not disturb the one-time compatibility warning of the instance. The rest of the start is the identity check, the
sensitive fields and configuration, the host services, and the lifecycle-bounded start, in which `plugin.create` and
`plugin.start` run in the pool. The backend holds no load context for the instance.

A stop, restart, configuration change or reload stops and disposes the pooled plugin, which sends `plugin.dispose`,
before the replacement starts, so the pool never meets a second create for an id that still has a slot. A pooled
instance drains its state across a reload through [two calls](#a-pooled-instances-drain-state), made on the copy that
is about to stop and on the copy the reload started.

The backend reads the capabilities of a plugin object through `PluginCapabilities`, which asks the proxy and never casts
it. The proxy answers `IInputPlugin`, `INotificationSink`, `IOutputPlugin`, `IPeerCallHandler`, `IPluginViewProvider`,
`IPluginNavigationProvider`, `IPluginDiagnostics`, `IPluginDiagnosticsView`, `IDeviceSourceRemovalHandler`,
`IDiscoveryProvider`, `IDeviceOnboardingProvider`, `IHttpEndpointPlugin`, `ICameraWebRtcSource`, `ICameraMediaSource`,
`ICameraPlaneIngestSource`, `IAdapterTelemetryIngestor`, `IAdapterDataFrameIngestor`, `IAdapterObservationConsumer`,
`IAdapterObservationCheckpointSource` and `IPluginDrainable` from the contract names `plugin.create` reported, and
answers null for every other interface. The alert subscribers of a pooled type do not load in the backend: they are
registered as slots from the manifest's declaration and run in the pool ([the backend delivers an alert to a pooled
subscriber through its slot](#the-backend-delivers-an-alert-to-a-pooled-subscriber-through-its-slot)). Its trigger types
are registered from the manifest's declaration ([the workflow trigger types of a pooled
type](#the-workflow-trigger-types-of-a-pooled-type-are-registered-from-the-manifest)) and its triggers run in the
pool ([the backend arms a pooled trigger][trigger-backend]). Its configuration, options, repair and action flows run in
the pool ([flows of a pooled type](#flows-of-a-pooled-type)), and its workflow blocks do not load in the backend: the
pool describes them and the backend registers them from its declaration ([the workflow blocks of a pooled
type](#the-workflow-blocks-of-a-pooled-type-are-registered-from-the-manifest)).

A pooled plugin has the baseline host services (logger, audit sink, device events, issue registry, data protector, a
cache local to the pool process, the replica id and the granted permissions and device types) and the gated facades its
grant holds, described in [a pooled plugin's host services](#a-pooled-plugins-host-services). Of the capabilities of a
plugin the driver, the output, the notification, the peer call, the view, the navigation, the diagnostics, the source
removal, the discovery, the onboarding, the HTTP endpoint, the WebRTC source, the camera media origin, the camera plane
ingest, the adapter telemetry ingest, the adapter data frame ingest, the adapter observation, the observation
checkpoint and the drain capabilities are carried for a pooled type ([views, diagnostics and source
removal](#a-pooled-instances-views-diagnostics-and-source-removal), [discovery, onboarding and HTTP
endpoints](#a-pooled-instances-discovery-onboarding-and-http-endpoint), [WebRTC
sessions](#a-pooled-instances-webrtc-sessions), [camera media origin and plane
ingest](#a-pooled-instances-camera-media-origin-and-plane-ingest), [adapter telemetry and data
frames](#a-pooled-instances-adapter-telemetry-and-data-frames), [adapter observation and
checkpoints](#a-pooled-instances-adapter-observation-and-checkpoints), [drain
state](#a-pooled-instances-drain-state)). Its action list is the one its menu carries, and
its action flows run through the flows of a pooled type, not through a proxy.

The backend lists a pooled type, and answers its configuration schema and discovery matchers, from the manifest's
`declared` section and loads no assembly to do so. A listing shows the type from the manifest until its first use
verifies the assembly, so a type whose assembly does not match its section is listed until something uses it. The flows
of the type and every instance capability above run in the pool.

Each contract that crosses the process boundary is proved by a test that runs the fixture plugin in a real pool process
(`PooledInstanceContractsEndToEndTests` for the instance contracts, `PooledFlowsEndToEndTests` for the flows,
`PooledCameraEndToEndTests` for the camera contracts, `PooledAdapterEndToEndTests` for adapter frames, observation and
drain, `PooledSinkAndPeerEndToEndTests` for the notification sink and peer calls). These tests run over a default pool
that connects through the gateway, and the tests that lose the pool end its session from the test body:

| Contract | Target | Test |
| --- | --- | --- |
| Menu (views, navigation, actions) | `plugin.menu` | `The_menu_lists_views_navigation_and_actions_and_a_read_returns_the_copy_before_the_refresh` |
| Menu of a restarted instance | `plugin.start` | `The_menu_of_a_restarted_instance_is_the_new_copy_s` |
| Notification sink send and test | `plugin.sink.notify`, `plugin.sink.test` | `A_notification_reaches_the_plugin_in_the_pool_process` |
| Notification that fails in the plugin | `plugin.sink.notify` | `A_notification_that_fails_in_the_plugin_throws` |
| Peer call between two instances of a type, answered from the pool process | `host.peers.invoke`, `plugin.peer.call` | `A_pooled_plugin_calls_a_pooled_peer_of_its_type_and_the_peer_answers_from_the_pool_process` |
| View build | `plugin.view.build` | `A_view_is_built_in_the_pool_and_may_opt_out_and_a_plugin_failure_surfaces_as_the_plugin_s` |
| Diagnostics | `plugin.diagnostics.collect` | `Diagnostics_are_collected_in_the_pool_and_a_nested_secret_is_redacted_as_in_process` and `A_diagnostics_answer_over_the_frame_is_refused_and_a_value_json_cannot_write_names_its_key` |
| Diagnostics view | `plugin.diagnostics.view` | `The_diagnostics_view_is_built_in_the_pool_and_may_opt_out` |
| Source removal | `plugin.source.describe-removal`, `plugin.source.removed` | `A_source_removal_is_described_and_delivered_in_the_pool` |
| Discovery | `plugin.discovery.discover` | `A_discovery_returns_candidates_with_plain_metadata_and_the_provider_type_comes_from_the_facts` |
| Onboarding | `plugin.onboarding.context`, `plugin.onboarding.complete` | `An_onboarding_reads_its_context_and_commissions_with_the_result_and_the_context_that_went_out` and `A_commission_that_fails_in_the_plugin_throws_a_failure_without_the_passcode` |
| HTTP endpoint | `plugin.http.handle` | `An_http_request_goes_through_the_pool_and_its_answer_comes_back_whole_and_an_oversized_body_is_answered_413` |
| Camera media origin | `plugin.camera.media-origin` | `The_origin_and_the_plane_ingest_of_the_fixture_reach_their_resolvers` |
| Camera plane ingest | `plugin.camera.plane-ingest` | `The_origin_and_the_plane_ingest_of_the_fixture_reach_their_resolvers` |
| WebRTC open, send and close | `plugin.camera.webrtc.open`, `plugin.camera.webrtc.send`, `plugin.camera.webrtc.close` | `A_session_opened_through_the_opener_relays_signals_both_ways_in_order` and `Stopping_and_disposing_the_instance_disposes_its_sessions_in_the_pool_and_then_ends_them_for_the_viewer` |
| WebRTC can-negotiate | `plugin.camera.webrtc.can-negotiate` | `The_ingest_negotiator_gets_its_answer_from_a_pooled_plugin` |
| WebRTC signal | `host.camera.signal` | `A_signal_the_plugin_raises_inside_its_open_reaches_the_caller_s_sink` and `A_parked_viewer_sink_does_not_delay_a_device_event_of_the_instance` |
| Open sessions after a pool loss | none: the backend ends the sessions on the unbind | `Losing_the_pool_ends_every_open_session_with_an_end_signal_and_a_new_session_opens_after_the_pool_connects_again` |
| Adapter discovered frame | `plugin.adapter.discovered` | `A_snapshot_of_two_hundred_devices_reaches_the_plugin_in_order` |
| Adapter state frame | `plugin.adapter.state` | `A_snapshot_of_two_hundred_devices_reaches_the_plugin_in_order` |
| Adapter observation | `plugin.adapter.observe` | `A_data_frame_an_observation_and_a_gap_notice_reach_the_plugin` |
| Adapter observation gap | `plugin.adapter.gap` | `A_data_frame_an_observation_and_a_gap_notice_reach_the_plugin` |
| Observation checkpoint | `plugin.adapter.checkpoint.create`, `plugin.adapter.checkpoint.restore` | `A_checkpoint_made_by_one_copy_is_restored_into_the_next` |
| Drain state | `plugin.drain.capture`, `plugin.drain.restore` | `A_reload_carries_drain_state_across_the_real_process` |
| Adapter data frame | `plugin.adapter.data-frame` | `A_data_frame_an_observation_and_a_gap_notice_reach_the_plugin` |
| Adapter frames after a pool loss | `plugin.adapter.data-frame` | `After_the_pool_is_lost_frames_are_dropped_through_the_sink_s_log_and_flow_again_after_the_pool_connects_again` |
| The proxies of the view, diagnostics, source removal, discovery, onboarding, HTTP endpoint, camera, adapter and drain contracts after a pool loss (the callers' own handling is proved by the proxy tests) | `plugin.view.build`, `plugin.diagnostics.collect`, `plugin.diagnostics.view`, `plugin.source.describe-removal`, `plugin.source.removed`, `plugin.discovery.discover`, `plugin.onboarding.context`, `plugin.onboarding.complete`, `plugin.http.handle`, `plugin.camera.media-origin`, `plugin.camera.plane-ingest`, `plugin.camera.webrtc.can-negotiate`, `plugin.camera.webrtc.open`, `plugin.adapter.discovered`, `plugin.adapter.data-frame`, `plugin.adapter.observe`, `plugin.adapter.gap`, `plugin.adapter.checkpoint.create`, `plugin.adapter.checkpoint.restore`, `plugin.drain.capture`, `plugin.drain.restore` | `After_the_pool_is_lost_every_proxy_fails_session_ended_without_waiting_and_works_again_after_the_pool_connects_again` |
| Configuration start | `plugin.config.start` | `A_config_flow_runs_from_start_to_finish_in_the_pool` |
| Configuration submit | `plugin.config.submit` | `A_config_flow_runs_from_start_to_finish_in_the_pool` and `A_flow_continues_after_the_pool_is_lost_between_two_steps` |
| Configuration ended | `plugin.config.ended` | `An_end_hook_reaches_the_type_s_factory` |
| Repair start | `plugin.repair.start` | `A_repair_flow_runs_for_an_instance_that_is_not_running` |
| Repair submit | `plugin.repair.submit` | `A_repair_flow_runs_for_an_instance_that_is_not_running` |
| Action start | `plugin.action.start` | `An_action_flow_starts_through_the_instance_and_an_unknown_action_is_the_seam_s_answer` |
| Action submit | `plugin.action.submit` | `An_action_flow_writes_an_audit_entry_attributed_to_its_instance` |
| Action ended | `plugin.action.ended` | `A_repair_flow_of_a_running_instance_runs_on_the_factory_that_created_it_and_shares_no_memory_with_the_type_s` |

That test fails each of those calls with `session_ended` while the pool is down, and after the pool connects again calls
only the view build, the diagnostics collection and view, the description of a source removal, the discovery scan, the
onboarding context and commission and the HTTP request again, to see them answer. It does not call
`plugin.adapter.state`, the WebRTC send and close, `plugin.menu`, or the input, output, sink, peer and action targets,
and it calls the camera, adapter and drain targets only while the pool is down.

### A pooled instance's views, diagnostics and source removal

Each of these proxies is built once, when the copy has started, from the contract names of `plugin.create`, and the same
object is answered at every lookup of that copy. A contract the pool did not list has no proxy. `Views` and
`NavigationEntries` read the instance's menu, never make a call of their own, and cut their texts to the error message
limit, because the backend logs a navigation entry's view id; an instance whose menu lacks them lists none. The other
members call the pool with the instance's owner:

| Target | Request | Answer | Deadline |
| --- | --- | --- | --- |
| `plugin.view.build` | the instance id and the view id | the view content, or none | `Over` of the collect timeout |
| `plugin.diagnostics.collect` | the instance | the values, each as JSON | `Over` of the collect timeout |
| `plugin.diagnostics.view` | the instance | the view descriptor, or none | `Over` of the collect timeout |
| `plugin.source.describe-removal` | the instance id, the source id | the notice text, or none | `Over` of the describe bound |
| `plugin.source.removed` | the instance id, removed and remaining ids, the actor | nothing | `Over` of the delivery bound |

`Over` is `PooledDeadlines.Over`: the larger of `PoolDeadlines.Call` and the bound plus `PooledDeadlines.Slack`, so the
bound of the caller answers first. The collect timeout is `Plugins:Diagnostics:CollectTimeoutSeconds` (3 s by default),
the same value the view and diagnostics services wait for, read when the backend starts. The describe bound is
`SourceRemovalNotifier.DescribeBound` (2 s) and the delivery bound `SourceRemovalNotifier.DeliveryBound` (30 s). The
service's token cancels the call before its deadline. A target of a contract the instance lacks answers
`capability_missing`.

The diagnostics values cross through `PluginValues.ToElement`, so a value that JSON cannot write fails the call with
`value_not_carried`, naming the key and the type. The backend hands the diagnostics service nested objects as
`Dictionary<string, object?>` and arrays as `List<object?>`, so the service redacts a key such as `apiKey` in a nested
object or an array of objects. An answer that does not fit into a frame fails with
`response_too_large`, which the service turns into its too-large marker without a size.

The source removal proxy implements `IAsyncSourceRemovalDescriber`; the removal dialogs await it with a token cancelled
at the describe bound, and trim and cut its answer to 500 characters. Its synchronous
`DescribeSourceRemoval` answers null. After a pool loss every one of these proxies fails with the pool-not-running
failure without a call: a view is dropped (a 404), the diagnostics give the error marker of a throwing collector, a
removal has no notice text and its delivery is logged as failed and never retried.

### A pooled instance's discovery, onboarding and HTTP endpoint

These three proxies are built like the others in the section above, once per started copy and from the contract names of
`plugin.create`. `ProviderType`, `OnboardingKind` and `DisplayName` come from the facts of the create answer and make no
call. The other members call the pool with the instance's owner:

| Target | Request | Answer | Deadline |
| --- | --- | --- | --- |
| `plugin.discovery.discover` | the instance | the candidates | `PoolDeadlines.Call` (30 s) |
| `plugin.onboarding.context` | the instance | the onboarding context | `Over` of `ProviderContextTimeout` |
| `plugin.onboarding.complete` | the instance id, the onboarding result, the context | the commission result | `Over` of `ProviderCommissionTimeout` |
| `plugin.http.handle` | the instance id, the request | the response | `PoolDeadlines.Call` (30 s) |

`Over` is `PooledDeadlines.Over`, as above, and the two bounds are `Onboarding:Service:ProviderContextTimeout` (5 s by
default) and `Onboarding:Service:ProviderCommissionTimeout` (2 min by default), read through `PooledCallBudgets`, so an
operator's longer commission timeout reaches the pool call and the service's own bound still answers first. A discovery
scan and an HTTP request end at 30 s: the discovery service
audits the failure of that provider and scans the next, as for any provider that throws.

A candidate's metadata crosses through `PluginValues.ToElement` inside the plugin call, so a value that JSON cannot
write fails the scan with `value_not_carried`, naming the key and the type. The backend reads a string, a boolean, a
number or null back as such and anything nested as a `JsonElement`. The type, the identifier and the suggested plugin
type of a candidate are cut to 2048 characters.

The pool rebuilds the SDK records from wire mirrors, and the onboarding context goes out and comes back with the
commission unchanged: the backend keeps no copy of it. The mirrors of the Thread operational dataset and of the passcode
print only their lengths, and neither is logged or put into an error. `CommissionStatusWire` has a member for each
`CommissionStatus`.

The HTTP endpoint proxy sits behind the plugin's route: the grant check, both header allow-lists and the content security
policy stay in the backend and are not repeated in the pool. A configuration write that a pooled plugin makes through a
host call during an endpoint, action or any other call is not acknowledged before that call's answer, whether the call
runs on the host of the pool or is forwarded to it; other replicas see the write once they apply its generation: at once when the library's wake-up over Redis reaches them, otherwise at their next poll
([the rule](constraints.md#a-configuration-write-is-answered-once-every-serving-replica-has-applied-it)). A request body of more than 512 KiB in UTF-8 (`PoolPayloadLimits.MaxEndpointBodyBytes`) is
answered 413 without a call, with no header and no body. A body under that limit can still overflow the 1 MiB frame once
JSON escapes it (a control character takes six bytes), and the session refuses that request as `request_too_large`,
which the proxy answers 413 as well. A response that does not fit one frame fails with `response_too_large`, which the
route answers as it answers a handler that throws: 500. After a pool loss these members fail with the pool-not-running
failure without a call, as the other proxies do.

### A pooled instance's camera media origin and plane ingest

`PooledCameraMediaSource` and `PooledPlaneIngestSource` are built like the other proxies, once per started copy and only
when `plugin.create` listed `camera.media` or `camera.plane-ingest`. Each member makes one call with the instance's
owner, and both calls end after 10 s (`PooledCameraReads.Bound`), which the caller's own token still precedes:

| Target | Request | Answer | Deadline |
| --- | --- | --- | --- |
| `plugin.camera.media-origin` | the instance id and the source id | the origin, or none | 10 s |
| `plugin.camera.plane-ingest` | the instance id and the source id | the ingest, or none | 10 s |

The origin is read for every snapshot and stream request, and a waiting read holds
one of the instance's sixteen places, which its commands share, so a pooled read that the plugin does not answer fails
with a `TimeoutException` after 10 s. The callers keep their own handling: the origin resolver and the plane paths log
the failure at warning level and answer as for a camera that declares nothing, so a viewer's snapshot or stream request
is answered 503 and the media plane is not used for that negotiation. Nothing is cached. A null answer of the
plugin crosses as null.

A backend that does not host the instance's pool reads both through the pool forward, so at such a backend every snapshot
and stream request is a forward that holds one of the host's 64 inbound slots for as long as the plugin takes, up to 10 s.
The backend dials the origin itself, so a plugin must return the camera's own address, one that every backend can reach:
a base address that is loopback (`127.0.0.0/8`, `::1`, `localhost` and `*.localhost`, with or without a trailing dot), unspecified
(`0.0.0.0`, `::`), link-local (`169.254.0.0/16`, `fe80::/10`) or an IPv4-mapped form of those can be reached by the host of the pool only, and a remote object refuses it with the failure
`camera_origin_local` and a text that says so. The resolver answers as for a camera that declares nothing, and the baby
monitor's picture check answers as for a plugin that does not run here, and it does so for every failed read of the origin, because no origin came back to vouch for a picture. That check reads the origin a second time when the resolver answered none, so a camera with no origin costs two forwards per check. A backend that hosts the pool takes the address as
the plugin gave it. A plane ingest the plane pulls (`rtsp`, `rtsps`) is dialled by the plane, and a host-negotiated one is
pulled from the ingest address of the backend that negotiates it, which then opens the session through its remote source.

The origin crosses as `MediaOriginWire`, which holds every member of `CameraMediaOrigin`: the base URI as its original
string, the snapshot and stream paths, the headers and the two event path templates. The plane ingest crosses as
`PlaneIngestWire`: its kind (`PlaneIngestKindWire` has a member for each `CameraPlaneIngestKind`), and for a pull the
address, the user name and the password. The backend rebuilds the SDK records and refuses an origin whose base URI, or a
pull whose address, is not an absolute URI, with a malformed-response failure that names the member and carries no
value. The proxies and the mirrors never log, print or put into an error the base URI, the header values, the address
or the credentials: the mirrors print only the header names, which paths are set and the kind of the ingest. The refusal
`CameraMediaOrigin` raises for a path outside the origin names the path and never the base URI. The resolution of a path
against the base stays in the backend. After a pool loss both members fail with the pool-not-running
failure without a call.

### A pooled instance's WebRTC sessions

`PooledWebRtcSource` is built like the other proxies, once per started copy and only when `plugin.create` listed
`camera.webrtc`. `CanNegotiateAsync` is implemented explicitly, because the SDK's default answers true without asking:
it makes one call with the instance's owner and the 10 s bound of the camera reads. The pool's own sessions and their
table are described with [the pool's instances](#the-pool-runs-plugin-instances); this section is the backend's end of
them.

A session is a handle of a viewer binding, an entry in `PooledHandles` under the session id the backend chose, and it is
never closed for being idle. The viewer binding (`PooledBindingKind.Viewer`) is one the replica of the viewer issues for
the session in its own pool replica, with the plugin type and the instance as its subject and no host services, so the
session needs neither the binding of the instance nor the replica that issued it. A replica takes a seat, and so a
viewer binding, only after its observer is registered with the pool; before that the open fails with the
pool-not-running failure. The open names the viewer binding and the id of the viewer's replica, which the pool sends as
the home hint of every signal of the session, on a lane of the viewer binding of its own: the host call goes to that
replica's observer through `IHostRegistryGrain.Home`, whatever home the pool holds for the instance's own binding, and a
viewer that hangs holds no call of the instance to its home. A replica that is not registered is answered as an
unreachable one, and so is a viewer binding that is gone (`instance_unknown`): the pool then ends the session and
disposes the plugin's session. A pooled plugin of the pool's own session uses the instance's binding as the viewer
binding and names no home. The handle's resource is the session's signal sink (`PooledSignalSink`), which holds the
viewer's sink. `OpenWebRtcSessionAsync` opens the handle first, because the plugin may raise a signal before its open
returns, and only then sends `plugin.camera.webrtc.open` with the caller's token and a deadline of 30 s. A signal that
crosses meanwhile (`host.camera.signal`, accepted for an Instance binding and a Viewer binding only) is queued in the
sink, and the sink hands nothing to the viewer until the pool has answered that it opened the session. An answer that is
not opened, a failure and a cancellation close the handle, so a viewer is never told anything about a session it was
refused:

- The pool answers opened: the caller gets the session, and the sink starts handing over what it holds.
- The pool answers a refusal: the caller gets an opening without a session, with the refusal's reason and its detail cut
  to the error message limit.
- This replica holds 48 sessions of the instance (`MaxSessionsPerInstance`, counted by the viewer seats of the replica),
  or the viewer binding holds 64 handles: the caller gets an opening refused `OutOfResources` ("The camera plugin holds
  its limit of WebRTC sessions"), without a call.
- The viewer binding has ended, before the call or while it ran: the pool-not-running failure, and no signal for the
  viewer.
- The call times out, is cancelled or fails: the failure the call had. The proxy maps every failure and lets no
  `PoolCallException` leave it.

The pool may have kept the session just as the call failed. A sent open that failed with a timeout, a cancellation or
any code but `session_ended` is therefore followed by a `plugin.camera.webrtc.close` for the same session id, sent in
the background with the close bound of 10 s (`PooledWebRtcSession.CloseBound`) and observed; a close of a session the
pool does not hold succeeds. An open answered opened on a binding that has ended meanwhile is closed the same way. On
the grain transport a session that does not open, and a session that is disposed, give their viewer binding up, which
ends it; on the session transport the instance's binding serves and stays.

The sink queues at most 256 signals (`PooledSignalSink.MaxQueued`) and one pump per sink hands them to the viewer's sink
in order. A signal that finds the queue full is dropped, and the first drop of a session is logged at warning level
without the signal. The handler of `host.camera.signal` only queues the signal and answers, so a viewer whose sink is
slow holds no call of the binding's lane, and a throw of the viewer's sink is logged and the pump goes on. Disposing a
sink returns at once: a sink that was never activated drops what it holds, and an activated one still hands over what is
queued, until the close bound has passed, when its pump is cancelled through the token it hands the viewer's sink; a
viewer's sink that ignores the token keeps the pump alive, and the pump holds no place of the instance.

`SendAsync` makes one `plugin.camera.webrtc.send` call with a deadline of 30 s. The relay awaits each send, so the sends
of a session reach the pool in order, and reach the plugin in order only while it honours its token, as for any call
with a deadline. `DisposeAsync` runs once: it sends `plugin.camera.webrtc.close` with the close bound unless the binding
ended and then closes the handle, which disposes the sink, and gives the viewer binding up. It never throws, and a close
that failed is logged at debug level.

When the pool is lost, which is the end of the grace of its session (on the grain transport, the release of the bindings
of its pool replica after the replica lost its client for 2 minutes, which ends the viewer bindings of that pool replica
too), and on the grain transport also when the instance's proxy is replaced or dropped (a reload, a stop or a move of
the instance), the viewer binding of every session ends before its handles close: every sink queues one `End` signal
with the end reason `Unknown`, also on a full queue, and accepts nothing after it, and the handle's disposal still hands
over what was queued. The callback only queues, so the unbinding never waits for a viewer. From then on the `SendAsync`
and the `DisposeAsync` of a session send nothing and do not throw. An open on the session transport fails with the
pool-not-running failure without a call, and one on the grain transport takes a new viewer binding and makes its call,
which fails as any call to a pool the replica cannot reach. The media plane negotiates a host-negotiated ingest through
the same source and keeps the session for as long as the ingest runs: that session is a handle like a viewer's, so it
counts among the 48 for its whole life, its collector receives the `End` (which it ignores once it has the answer), and
the plane's later dispose sends nothing.

#### A WebRTC session at a backend that does not host the pool

A remote object whose entry lists `camera.webrtc` exposes a source of its own (`RemoteWebRtcSource`), and the pooled source
is never built for it. `CanNegotiateAsync` is a forward of the pool read. The open chooses the session id, holds the session
in the table of this backend's callbacks (`PoolCallbackSessions`) with the host process and the pool, and only then
forwards `plugin.camera.webrtc.open`, whose body names this backend's replica and process, the source id and the session
id. The host runs `PooledWebRtcSource` under that id with a sink that calls back, so its handle, its limit of 48 sessions
and its queue of 256 signals are the ones of a local viewer. The sink sends each signal as a `plugin.pool-callback`, one at
a time and in order; the single pump of the session awaits each answer, so a slow viewer slows the session and drops
signals past the queue, as it does at the host. The answer budget of a callback is 5 s (`CallbackAnswerBudget`).
[The rules of the callback and of each end of a session](cluster.md#a-webrtc-session-for-a-viewer-at-another-backend) are
in the cluster document. A viewer that sends a signal makes a forward of `plugin.camera.webrtc.send`, and a disposed session
forwards the close; a failure of either is mapped as a call of a remote object is. The viewer slot and the media plane stay
at the backend of the viewer.

### A pooled instance's adapter telemetry and data frames

`PooledTelemetryIngestor` and `PooledDataFrameIngestor` are built like the other proxies, once per started copy and only
when `plugin.create` listed `adapter.telemetry` or `adapter.data-frames`. They are what the frame router resolves for a
pooled instance, so the session sink of the adapter gateway reaches the pool through the two interfaces of the
plugin. A remote object of an instance in a pool another backend hosts carries the same two proxies, so the router
resolves them at a backend that does not host the pool as well, and each call of them is a [forward](cluster.md#a-call-for-a-pooled-instance-goes-to-the-host-of-its-pool)
to the host. The three targets are forwardable. Each member makes one call with the instance's owner and the deadline
`PoolDeadlines.Call`, which the caller's own token still precedes:

| Target | Request | Answer | Deadline |
| --- | --- | --- | --- |
| `plugin.adapter.discovered` | the instance id and the discovered-device message | nothing | 30 s |
| `plugin.adapter.state` | the instance id and the device-state message | nothing | 30 s |
| `plugin.adapter.data-frame` | the instance id, the data kind and the payload text | nothing | 30 s |

A typed message crosses as a JSON element, written by the proxy and read by the pool with the type information of the
adapter protocol (`AdapterProtocolJsonContext`) and not with the pool's own value mapping. The plugin therefore receives
the SDK's records, and a value of `Telemetry` or `Metadata` is a `JsonElement`, or null when the adapter
sent null. A message that does not bind to its record is refused `plugin_argument_invalid` without its content. A data
frame's kind and payload text cross as strings and reach the plugin unchanged. A target of a contract the instance lacks
answers `capability_missing`.

The session sink awaits each dispatch before the next, so the frames of one adapter session reach the plugin in the
order the adapter sent them, one after the other for a plugin that honours its token (a call that ignores it can still
run when the next frame arrives), without a lane of the pool, and no batching of a snapshot is added: each entry of a
snapshot is one call. A failure is thrown to the sink, which drops the frame and logs it through its existing limiter,
and the session stays open: the gateway's bound on a stalled dispatch closes a session only when one envelope's dispatch
outlasts it, as a snapshot whose frames each wait their 30 s can. A frame that does not fit one pool frame once JSON
has escaped it (a payload of quotation marks grows sixfold) is refused with `request_too_large`, which is such a
failure: the frame is dropped and logged. A forwarded frame fails in the same way when the forward does (`forward_not_taken`,
`forward_too_large`, `gone`, a timeout or the pool's own code): the sink drops the frame, logs one error per owner every
ten minutes and goes on with the next frame, and nothing is retried or buffered. A frame for an owner that has no local
copy and no remote object is dropped with a warning that names why: when no replica hosts the owner's pool, or the host is
not known now, the warning carries the refusal text (the pool and the missing host); when another replica hosts the pool,
the instance is not yet in this backend's table and the warning says the instance is not running. With the instance's
binding ended the proxies fail with the pool-not-running failure without a call. The proxies never log, print or put into an error a
message or a payload: the request records print the instance id, the data kind and the payload's length.

### A pooled instance's adapter observation and checkpoints

`PooledObservationConsumer` and `PooledCheckpointSource` are built like the other proxies, once per started copy and
only when `plugin.create` listed `adapter.observation` or `adapter.observation-checkpoints`. They are what the
observation reader, the checkpointer and the opt-in resolver reach for a pooled instance. `ObservedDataKinds` and
`ObservedTelemetry` answer from the facts of `plugin.create` without a call, from one
set built when the copy is exposed. Each other member makes one call with the instance as owner:

| Target | Request | Answer | Deadline |
| --- | --- | --- | --- |
| `plugin.adapter.observe` | the instance id and the observation: its workload instance, session, sequence, frame kind, payload text, message id and receive time | nothing | 30 s |
| `plugin.adapter.gap` | the instance id, the workload instance and the gap reason | nothing | 30 s |
| `plugin.adapter.checkpoint.create` | the instance id and the workload instance | the checkpoint text and whether it is complete, or none | `Over` of the handover drain timeout |
| `plugin.adapter.checkpoint.restore` | the instance id, the workload instance and the checkpoint text | nothing | `Over` of the handover drain timeout |

`Over` is `PooledDeadlines.Over`, as above, and the bound is
`Workloads:ObservationReplication:HandoverDrainTimeoutSeconds` (the handover grace plus 5 s by default): the checkpoint
calls carry that timeout plus 10 s and at least 30 s, which is 30 s by default. The reader reads a `TimeoutException`
inside its own bound of that timeout as an overrun of the plugin and the dispatch gate gives up a holder after it, so
the proxy must never report a timeout before the bound its caller waits. The reader cancels the caller's token at its
bound, and the backend then stops waiting: its call ends and the gate is released. A pooled plugin's restore that
ignores its token keeps running in the pool, the backend gets
no signal when it ends, and observations and a retried restore can reach the plugin while it runs, so a pooled plugin
must honour the token. The observation and the gap notice carry 30 s like an adapter frame, and an observer that ignores
its token keeps running after it, so the next delivery, a gap notice or a restore
can reach the plugin while it does. A failure of either is thrown to the reader, which records it as it records an
observer that throws: the frame is skipped, logged and reported as a gap with the reason `ObserverFailed`. A payload
that does not fit one pool frame once JSON has escaped it is such a failure, and is refused with `request_too_large`.

The observation crosses as a record that mirrors `AdapterObservation`, with the payload as a string that reaches the
plugin unchanged, and the gap reason crosses as a protocol enum that has a mirror for every `ObservationGapReason`. The
checkpoint text crosses as a string and is restored as the plugin created it. A target of a contract the instance lacks
answers `capability_missing`, and with the instance's binding ended the proxies fail with the pool-not-running failure
without a call. The proxies never log, print or put into an error an observation's payload or a checkpoint: the records
print the lengths, and an observation prints its other members, none of which is a secret.

An instance has a single copy when the installation is clustered and its type is placed in a pool
(`IPoolHostRule.SingleCopy`: true on every backend). The pool's supervisor runs the one copy for the whole cluster.
Observation replication lets several copies see one session, so for a single copy it resolves Off on every backend: the
opt-in is Off, the session builds no chain writer, checkpointer or dispatch gate, and the follow set does not want the
instance's workloads. The plugin gets no `plugin.adapter.observe`, `plugin.adapter.gap` or checkpoint call, though
`adapter.observation` is still listed and its facts still cross. The manager answers the question through the type's
assigned pool, for an instance it runs and for one a proxy hands out, and an in-process instance and an installation of
one backend are never a single copy. The answer follows the type's placement, so a type placed in a pool is a single
copy on a replica that did not load the type too.

Two answers that read where a session is held follow it, and both are decided at the backend, never in the pool.
`host.observation.freshness` and `host.observation.catch-up` for the owner's workload answer as for a local session,
`Local` and complete, whenever any backend holds the session; they say `Unavailable` while no backend is known to hold
it, and they cannot know the holes of a session another backend holds. `host.workloads.ownership` answers `Local` when
any backend holds the session and never `Remote`, by the type of the binding; `NoSession`, `Unknown` and `NoTarget` are
what the sender says.

### A pooled instance's drain state

`PooledDrainable` is built like the other proxies, once per started copy and only when `plugin.create` listed
`drain`. It is what the manager's reload reaches through `PluginCapabilities.Of<IPluginDrainable>`, and the manager is
not changed. Each member makes one call with the instance as owner:

| Target | Request | Answer | Deadline |
| --- | --- | --- | --- |
| `plugin.drain.capture` | the instance id | the state bytes, or none | `Over` of the manager's capture budget |
| `plugin.drain.restore` | the instance id and the state bytes | nothing | 30 s |

The capture runs on the copy that is about to stop, and its deadline is the manager's 5 s capture budget plus 10 s, at
least 30 s, which is 30 s. The manager's own token, cancelled at the budget, therefore ends the wait first and the
manager records the overrun. The restore runs on the copy the reload started, after its start answered,
which may be another assembly version, and carries the call deadline. At that deadline the backend goes on, and a
restore that ignores its token keeps running in the pool, as [the rule on
deadlines](#a-type-scope-is-the-pools-home-of-code-that-is-not-an-instance) says.

The state crosses as base64url text and must fit one pool frame once encoded, about three quarters of a mebibyte. A
state the frame refuses, on either call, fails that call, and the manager takes its existing path: the reload goes on
without the state, audits `plugin.drain.failed` with the reason and the exception's type, and records the occurrence
with the pool's message. Between the two calls the state lives in the backend only. A pool process that dies captures
nothing, so its instances restart without state and nothing records the loss. The request records print the instance
id and the length of the state, never its bytes.

### The workflow blocks of a pooled type are registered from the manifest

The backend builds no block registration of a native plugin from the assembly. Boot reads each native plugin's
`reeve-plugin.json`, whose `declared` section holds the blocks, trigger types and alert subscribers the plugin
contributes, and records one `PooledPartsOwner` (the type id, the full path of the assembly the catalogue chose, the
manifest's version, the permissions the manifest requests and the declaration) for every plugin that declares at least
one part. The block kind, the trigger kind and the alert subscriber kind are never named as waiting for a restart,
because a native type's parts take effect without one.

`PooledPartsRegistrar` registers the parts of a pooled owner from its declaration, without a call to the pool:

1. It resolves the owner's assembly with `IPluginAssemblyPaths.Resolve`, the lookup an instance start and a type scope
   use. The blocks are registered and executed from that path only when it answers `Resolved` with the path of the
   assembly the catalogue chose. `Refused`, `Missing` or another path refuses all parts of the owner, with an Error log
   that names the owner and the outcome: an open of another build retires the type's current context in the pool, so
   two callers with two paths would retire each other's context at every call. Only an install root edited by hand, or
   an install record the resolver could not read at start, reaches this. The boot scan, the resolver and the workload manifest source choose among the directories of a type through one function,
   `InstalledManifestSelection`, so they cannot disagree about the pinned version. With a pin, the directory named
   for the pinned version wins, and among several the directory of the installation the install record names comes
   first. With no pin, an install-root directory that has no install record is left out before the pick: boot
   deletes it and the resolver leaves it on disk. A recorded installation whose entry file is missing or is not a
   managed assembly is refused, and no other directory runs in its place. When the install record could not be read at
   start, the resolver applies no unrecorded filter.
2. It builds one block factory per declared block. The factory answers every member of `IWorkflowBlockFactory` from the
   declaration, a port type through the workflow library's parser; its `Source` is the declared
   one, else the owner id and the owner's version. The owner's version is the manifest's, so the ledger and the block
   outcome carry it too.
3. It checks each block with the workflow library's shape check (`BlockShape.FromPlugin`). A block whose port type is
   not registered, is
   an alias or a reserved name, or does not parse, a block whose input and output share a name (the engine keeps one
   type for a name), a block with a missing text, and a block with any text longer than
   `PoolCallLimits.MaxErrorMessageLength` is refused alone, with the cut text: the other blocks register and the
   outcome is live with the refused block named.
4. It hands the factories to the block swap a native hot install uses. The block registry applies its own rules to each
   block (no control flow, no reserved script id, no shadowing of another owner's block) and refuses a block alone, so
   the commit, the activation shortfall, the ledger entry (`WorkflowBlocks` at the installed version) and the recorded
   block outcome are the ones of a hot-installed native type. The swap applies no shape criterion: the backend holds
   no old code, so a changed shape takes effect at once. A native type that has no plugin factory
   answers `Ok` for its registration once its blocks are swapped.

`RegisterBootAsync` registers the owners of the boot catalogue in `Program`, right after the plugin registry is built
and before any hosted service starts, and the compilation sweep command does the same before it compiles, so the sweep
sees the blocks a running backend has. It does nothing in safe mode, makes no pool call and never fails a boot for a
plugin's sake: an owner's refusal is logged once at Error with its id, recorded as `blocks not swapped` with the reason
and final. Registration therefore does not depend on the pool process: when the pool is not up, the registry still
lists every type, the parts are registered and workflow execution is not held; an instance start or a block execution
that needs the pool fails with the pool-not-running text and the existing recovery retries it.

A hot install or update makes its own owner the current one of the type inside the commit of the block, trigger and
alert subscriber swaps, under the type's activation gate, so an install that fails before it commits leaves the previous
owner in place, and an uninstall drops the owner.

An update registers the new declaration through the swap above. A pooled owner's update goes through it whether or not
the new manifest still declares a block: one that declares none removes the old blocks live, without a pool call. The
backend sends no release for an update: the first open of the new build, another entry hash or another digest or
path, supersedes the old context, which retires when its last scope has closed, and until the parts swap the old
owner's scopes keep opening on the old build under [the rule of the type
scope](#a-type-scope-is-the-pools-home-of-code-that-is-not-an-instance). An uninstall retires the blocks through the
retirement of native blocks ([an uninstall retires a native plugin's
blocks](#an-uninstall-retires-a-native-plugins-blocks-once-no-live-run-uses-them)), which starts only for a type with
registered blocks, and releases the type's context in the pool for every pooled type, whether or not it has blocks:
`IPooledTypeRelease` forgets the type's owner, starts the release in every connected pool (`IPoolSupervisorGrain.ReleaseType`, which runs the pool's `plugin.type.release`) and does not wait for it, and a release that
fails is logged as a warning naming the type, so the context then stays loaded until the pool restarts. The pool
retires a released context when its last scope closes, so an execution still running ends on it.

A run that is still going when its plugin is uninstalled keeps the scope it already holds for the type: its blocks of
that plugin go on running on the code the scope claimed until the run ends and closes the scope. A block of the plugin
that needs a new scope, because the run held none for the type yet or lost its pool, fails once the uninstall has
removed the files: the open cannot hash the assembly and is refused with `assembly_not_loadable`, and the node fails
with that text. No new start of a workflow that holds one of the blocks is admitted while the retirement runs.

### A workflow block executes in a type scope

`plugin.block.execute` runs one execution of one block in a type scope and is answered by the block endpoints of
`PoolEndpointSets.Types`. It carries a `BlockExecuteRequest`: the block type id, the inputs as JSON, the node id, the
execution id, the user id, the outputs the node declares, an optional reveal handle, the port type of each input
written through one, and the backend's clock when it issued the call. It is answered with a
`BlockExecuteResponse` of the outputs as JSON. Both print the names of their members and never a value. The call runs
under the scope's binding and counts as one call of the scope, so a close waits for it. A cancelled call cancels the
block's token and ends as any cancelled call does.

The backend side of an execution is the proxy `PooledWorkflowBlockPlugin`, which `Create()` of a pooled block factory
returns. The sandbox the engine asks for before a node runs answers host services that carry the run's facade scope and
the block's owner (`PooledBlockHostServices`), and the proxy finds them in `context.HostServices`: executed with any
other host services it throws `InvalidOperationException`. Neither the sandbox nor `Create()` opens a scope or calls the
pool, because the engine runs both once per node execution, before its retry pipeline, and a failure there would never
be retried. Every attempt opens the run's scope for the plugin type, or reuses it, inside `ExecuteAsync`:

- The scope is opened once per run and type. The open is shared by the executions that arrive while it runs and runs
  under a token of the run's facade scope, so an execution that is cancelled while it waits leaves the open to the
  others, and an open that failed is not kept: the next execution opens again. An execution waits for the open under its
  own token, and for the replica as the open does: the open does not wait for a pool that is away, as [the paragraph
  that begins "A scope open waits for no replica"](#the-manifest-holds-the-declaration-of-a-native-plugins-code)
  describes. A scope that has ended, or whose
  replica is no longer published, is closed in the background and replaced at the next execution.
- The open is made from the assembly the backend chose for the plugin type. The proxy does not choose a path. A block
  carries the path it was registered with, so a run compiled before an update runs its blocks on the old assembly. If
  that run loses its pool after the update and reopens its scope, the open uses the old path, which is left as built:
  only a run that spans an update and a pool loss reaches it. The reopen finds the context of the old build if one is
  still loaded, and otherwise loads one from the old build's
  digest, so the scope runs on the build its run was compiled for, and the context of the new build stays until its last
  scope closes.
- The call is `plugin.block.execute` under the owner `type:<id>/blocks`, with the engine's token and no deadline, through the scope's grain ([below](#a-block-reaches-its-pool-from-the-replica-that-runs-the-workflow)).
- The end of the run scope starts the close of its pool scopes and does not wait for them, because the backend never
  blocks on a pool call and a close can take 30 s when a block ignores its cancelled token; the close is observed, and
  the host services of the facade are disposed right after the closes were started. A binding can therefore outlive its
  run by up to 30 s, and a host call a late block makes in that time meets disposed host services and is refused.

A block that declares dynamic ports refuses a node whose input has the name of one of its outputs, a declared one or a
dynamic one, with `plugin-block-port-name-shared` before anything is sent: the node's port types are keyed by name and
hold the output's type there, so the input could not cross with its own.

The proxy writes every input with the writer of its port type, `ClosedPortType.ToJson` of the node's `context.Types`; an
input with no entry there, such as a configuration key, is written with the backend's canonical wire serializer (web
defaults), and a null crosses as JSON null. A port type that cannot be written as JSON fails the attempt with the code
`plugin-block-input-not-carried` and names the port. It reads each declared output back with `ClosedPortType.FromJson`,
a JSON null as null and an output without a port type as its `JsonElement`; an output that does not read as its port
type fails with `block-output-type-mismatch` and names the output.

A node whose inputs hold an input the block declares sensitive gets a reveal handle: the proxy opens one
handle on the scope's binding for the length of the call, holding the context's `Secrets` and the inputs it sent. The
`host.block.secret.reveal` call finds the handle under the binding it arrived on, reveals the value the backend sent for
the input through the context's `Secrets.RevealAsync` and never reads a value from the pool; an input the backend did
not send answers null values. An unknown handle, a handle of another binding, a handle after the execution ended and a
call of an instance binding are refused. A library refusal keeps its workflow code in the fault data under
`workflowCode`.

The proxy tells cancellation and pool loss apart in a fixed order: when the engine's token is cancelled, an
`OperationCanceledException` of that token is thrown, even if the scope ended too and whichever exception the pool call
ended with, because the engine reads a node timeout from it; otherwise a scope that ended or a call that failed because
the pool was lost fails with `PooledBlockPoolLostException`, an `HttpRequestException` with the code `plugin-pool-lost`.
It is never an `OperationCanceledException`, which would end the whole run as cancelled. The node's retry and error
policy then apply, and a retry runs in a fresh scope after the pool connects again. The failures of a call map as
follows:

| The pool answers | The node fails with |
|---|---|
| `block_failed`, kind `coded` | an exception with the code the block's exception carried |
| `block_failed`, kind `http` | an `HttpRequestException` |
| `block_failed`, kind `task_cancelled` | a `TaskCanceledException` |
| `block_failed`, kind `other`, and `plugin_failed` (including an `OperationCanceledException` the block threw while its call was live) | a plain failure whose message starts with the block exception's type name, which the pool writes into the message of a `plugin_failed` and the backend passes on |
| `block_unknown` | a plain failure naming the block type |
| `block_output_not_carried` | the code `block-output-type-mismatch`, naming the output |
| `session_ended` or a scope that ended | the code `plugin-pool-lost` |
| `request_too_large` | the code `plugin-block-input-too-large`, naming the one-call limit of 1048576 bytes |
| `response_too_large` | the code `block-output-too-large`, naming the one-call limit of 1048576 bytes |

A message from the pool is cut with `PoolCallLimits.CutMessage`, and none of these messages holds a value.

An update that removes a port of a block does not fail a run that was compiled before it: the run still executes the
block, on the old assembly. A run compiled after the update does not compile when a node maps the removed port
(`wire-port-unknown`, naming the node and the port).

The pool reads the block factories of a context once: `BlockTypeEndpoints` keeps them in a
`ConditionalWeakTable` keyed by the context, read from every `IWorkflowBlockRegistration` of the assembly through the
context's registrations, so the same factory objects serve every later execution and nothing the pool keeps holds a
retired context loaded. A registration that throws while it lists its blocks fails the call `factory_failed`, naming the
registration class, and stores nothing, so the next call reads again. A block type id none of the factories has is
answered `block_unknown`. Every execution calls `Create()` of the factory and runs the block once: the attempts of one
node execution do not share a block object, because each attempt is one call.

Inputs are converted by the type of their port, because the backend wrote them as JSON through the port type's own
writer and the pool has no engine to read them back. The request's `InputTypes` names the type of every input the
backend wrote through a port type, a dynamic port's included, and the pool reads that type first and the block's
declared port second. The backend writes a device subtype (`LightDevice`) as `Device` there, because both cross as the
same id:

| Port type | CLR value the block gets |
|---|---|
| `String`, `Number`, `Int`, `Boolean` | `string`, `double`, `long`, `bool` |
| `DateTime` | `DateTimeOffset`, read from a text that names an offset (`Z` or `+hh:mm`); text without one is refused |
| `Json` | a cloned `JsonElement` (the engine allows `Json` only as an output type, so only a hand-built description reaches it) |
| `T?` | `null` or the value of `T` |
| `Collection<T>` | a `List<T'>` of the element's CLR type |
| `Map<String,V>` | a `Dictionary<string, V'>` |
| `Device`, `Room` | the SDK's `DeviceRef` or `RoomRef`, read from the id string in its canonical `D` form; any other text is refused |
| `Scene` | a `Guid`, read from the id string in its canonical `D` form |
| any other port type, and a key without a port, such as a configuration key | the shape `PoolJsonValues.ToClr` gives: a scalar, or a `JsonElement` for an object or an array |

A JSON null on a port whose type is not nullable, or a value that does not fit the declared type, fails the call
`plugin_argument_invalid` and names the port, never the value.

The pool builds the block's context by hand. `ExecutionId`, `UserId`, `NodeId` and `DeclaredOutputs` come from the
request. `Logger` is the scope's logger, so a line goes to the pool's log as any line of the scope's host services and
carries the category `Plugin.<plugin type id>.<subject id>`; the two scope properties of the
workflow engine (`WorkflowExecutionId` and `WorkflowNodeId`) are absent, and the engine records no block log
line with a run. `HostServices` answers the grant of the scope: `GrantedPermissions`, and `TryGet<T>()` is non-null
only for a facade the grant names. `Services` answers null for every service, `Types` is empty, and `Expressions` and
`SubCanvasExecutor` refuse with the messages the workflow engine gives a plugin block. `Secrets` is described below.

Outputs are written with `PluginValues.ToElement`: a date crosses as its ISO text with its offset and a null as JSON
null. A value that cannot be carried fails the call `block_output_not_carried` with the data `output` and
`exceptionType`, and the message names the output and the CLR type, never the value. An output the block did not declare
crosses as its JSON too. The backend reads each declared output back through the engine's port type.

A failure of the block is answered `block_failed` with the data `kind`, `exceptionType` (the short CLR name) and the
exception's message cut with `PoolCallLimits.CutMessage`:

| `kind` | Raised for | Further data |
|---|---|---|
| `coded` | an exception that implements `IWorkflowCodedException` with a readable, non-blank `Code` | `workflowCode` |
| `http` | an `HttpRequestException` that carries no code | |
| `task_cancelled` | a `TaskCanceledException` thrown while the call's own token is not cancelled | |
| `other` | everything else, including an `ArgumentException`, an exception whose code is blank or throws, and a suspend request, which a plugin block cannot make | |

`PoolTypeHost.Handle` passes no `OperationCanceledException` to the mapper, so the handler itself turns a
`TaskCanceledException` of the block into the `task_cancelled` failure while its token is not cancelled; a cancelled
token ends the call as a cancelled call.

A secret input is revealed in the backend only. The request carries a reveal handle when the node's inputs hold an input
the block declares sensitive, and the block's `Secrets.RevealAsync(input, value, token)` then calls
`host.block.secret.reveal` with a `BlockSecretRevealRequest` of the scope's subject id, the handle and the input name,
under the type's owner and with the default deadline of a host call, so the reveals of a type share the type's sixteen
host-call places with every other host call of its scopes. The answer is a `BlockSecretRevealResponse` of the plaintext
entries, or null Values for an input that holds no stored secret, and the block then gets its value unchanged, as it
does without a handle. One reveal of an execution runs at a time. The executions of one run for one type share one
binding, which holds at most 64 open handles (`PooledHandleLimits.MaxPerInstance`): the execution that would open the
65th handle at the same time fails with a non-retryable `PooledBlockException`. A refused reveal whose fault data holds
`workflowCode` reaches the block as a pool-side exception that implements `IWorkflowCodedException` with that code, so a
library refusal such as `secret-unresolved` keeps its code and ends the call as `block_failed` of kind `coded`; any
other fault reaches it as a `HostCallFailedException`.

A secret input is revealed by the replica that runs the workflow; [its section](#a-block-reaches-its-pool-from-the-replica-that-runs-the-workflow) describes it.

### A block reaches its pool from the replica that runs the workflow

The run's scope of a plugin type is an `ITypeScopeGrain` of the type's pool, keyed by the type and the binding. The
replica that runs the workflow opens it, through `ITypeScopes`, with the first block of the type the run executes. The
open carries the binding, the grant of the run's facade, the run's owner, execution and trigger chain, and the id of the
opening replica, so the scope's binding has that replica as its home. The home answers every host call of the
binding: the secret reveal of a block and the script host calls reach the replica that runs the workflow, wherever the
pool's silo is. `plugin.block.execute` is an envelope call on the same grain, so a run on any replica executes its blocks
in the pool without a second hop through another backend. Which replica runs a workflow is therefore no longer decided by
the pools its blocks are in: a run starts where its trigger or its operator started it.

The grain is the only copy of the scope's state. A scope that was never opened, came back empty after its silo restarted,
or was closed answers every call with `NotRunning`, which the proxy raises as the failure of a lost pool, and the node
goes through its error policy. The scope is closed with its run, and also when its home leaves: the pool reads the live
backend replicas from its registry, and a scope whose home is no longer among them is closed in the pool, because what
opened it died with its replica. A call to a scope that was closed that way answers `NotRunning`.
A scope is also closed when its home registers again under the same replica id as another process: the registration
carries the process's incarnation (the id of the backend process), the scope's open names the incarnation of the
replica that opened it, and a home whose registered incarnation is another one is lost at once, although its replica id
is still registered. The home stays keyed by replica id for routing. A scope is closed the same way when its home answers a host call of the binding with `instance_unknown` or as not
running: the home no longer holds the binding, so nothing that the scope does can reach its owner, and the pool closes
the scope instead of letting a trigger keep firing into it. A replica that keeps a scope for long, as a trigger or an
alert subscriber does, asks the grain whether it holds the binding (`ITypeScopeGrain.IsOpen`, a typed call and not an
envelope call) and counts a grain that does not hold it, or does not answer, as a scope that is not running; the asking
activates an empty grain, which the pool collects when it is idle.

A block call has no deadline of its own, as a local execute never had, but the grain call has a response timeout of 30 minutes:
a block that runs longer ends as unconfirmed, and the block may have run. The call and the response travel as one envelope
message of at most 1 MiB; an input that does not fit fails the node with `plugin-block-input-too-large` and an output
that does not fit with `block-output-too-large`.

The grain keeps the scope for the whole run: an open scope is never collected for idleness, so a debug run that is paused or
waits between two blocks of one type finds it open. A scope that is gone anyway, because the pool closed it or restarted,
answers `NotRunning`. The proxy ends the backend binding, fails the execution with the retryable `plugin-pool-lost`, and the
next attempt of the node opens a new scope.

A refusal of the type's verification is reached when the scope opens: the pool describes the type with the first scope of
a build, and the backend judges the description against the declaration it holds ([the withdrawal](#the-pool-verifies-a-type-before-its-first-use)
follows it).

**A secret input of a block.** The proxy opens a reveal handle on the binding. `host.block.secret.reveal` from the pool
is a host call of the binding, answered by its home, which reveals the value it sent through the run's `Secrets`. The
plaintext crosses only inside the host call of the pool cluster's mutually authenticated connection
([secrets](security/secrets-and-audit.md#secret-headers-of-workflow-nodes)).

### A script block of a pooled type reaches the host as the run's owner

The C# script block `CSharpScript` is provided by a native plugin of type `csharp-script`; the host ships none. The
registry gives that id only to a block of the plugin type `csharp-script` (compared exactly) that declares itself
privileged, and only while `Managed:Capabilities:CSharpScripting` is on. Every other plugin owner is refused the id, and
a host block that claims it stops the start.

A script reads the backend through `IScriptHostServices`, which a block finds with `context.HostServices.TryGet<IScriptHostServices>()`.
The pool offers it only when the scope's grant holds `workflows.script-host`, and builds one per execution
(`PoolScriptHostServices`) from the execute request:

- `OwnerUserId` and `ExecutionId` are the user id and the execution id of the request, and `CancellationToken` is the
  execution's token.
- `Time` is the backend's clock: `BlockExecuteRequest.HostTime`, the backend's `ISystemClock` when the backend issued
  the call, plus the time that passed in the pool since the execution began. The backend takes it before the call
  waits for a place, so a block that waited reads a clock behind by that wait.
- `Logger` is the scope's logger.
- `CreateHttpClient` builds a client of the plugin's pool egress (`IHttpEgress`), so it needs `http.outbound`, and only
  `Timeout` of the options applies. `GuardEgress` has no effect in a pool: the pool's egress proxy is the guard.

Every other member is one host target of `ScriptHostTargets` (`host.script.devices.control`, `.raw-properties`, `.get`,
`.list`, `.many`, `.history`, `host.script.scenes.activate`, `.list`, `.get`, `host.script.workflows.list`, `.get`,
`.trigger`, `host.script.helpers.get`, `.list`, `.set`, `.increment`, `host.script.notify`, `host.script.rooms.list` and
`host.script.home.get`). Each request names the scope's subject; the records of the contract library travel as JSON
through `PoolContractJson`, the requests and answers through the strict context `PoolScriptJson`, and no record prints a
value. `ScriptHostEndpoints` serves them on the backend:

- A target serves a type binding only, of any plugin type whose grant holds `workflows.script-host`, not only
  `csharp-script`. A plugin that shares a pool with such a plugin shares its process: the pool is the isolation unit, and
  the operator decides which plugins share one. It refuses a binding whose grant lacks `workflows.script-host` with
  `permission_denied`, and a binding that carries no run with `script_host_no_run_context`, which the pool raises as an
  `InvalidOperationException`.
- The run is pinned to the binding. The proxy of a block captures the run's owner, its execution id and the script
  trigger chain from its context before it opens the run's scope, and the scope open passes them to the binding; nothing
  is read from the pool, so the pool cannot name another user. The binding's home is the replica that runs the
  workflow, so a script host call is served there as the run's owner and in its execution, and a workflow the script
  triggers starts there. A
  scope of a trigger, an alert subscriber or a flow carries no run.
- The handler builds `ScriptHostServices` as the binding's owner and execution, so every operation authorizes as the
  owner.
- `host.script.workflows.trigger` restores the binding's trigger chain before it starts the workflow, so a cycle and a
  chain deeper than ten are refused. It has no deadline and runs under the owner
  `type:<id>/script-triggers`, and its token ends with the binding, so it ends with the scope. It answers exactly one of the outputs, a refused start
  (its reason, and for a refusal over a version's compilation the refused workflow, version and problems) or a parked
  run, and the pool throws `WorkflowStartRefusedException`, `WorkflowVersionRefusedException` or
  `WorkflowParkedException`. An output that cannot be written as JSON fails with
  `value_not_carried`.

A workflow a script starts may run a block of the same type, and that block needs a place of `type:<id>/blocks` while
the block that started it holds one. The backend counts the places it has taken under each work owner and each work on
each replica, and a block executing in a run that a script started is refused with `plugin-block-nested-places-taken`
when the sixteen places of its type or the 32 places of the `blocks` work that all types share are taken, instead of
queueing behind blocks that wait for it. The places are counted at the replica that runs the workflow. The limit of 48 calls per session is not counted and still queues. Any other
block queues as before.

### What proves the workflow blocks of a pooled type

A contract that crosses the process boundary is proven with the real pool process, the real registrar, the real sandbox
and the workflow engine of the suites under `Automations/`, in `PooledBlockEndToEndTests` (the unit test project, which
needs no Docker) and `PooledBlockResumeTests` (the integration project, which needs Docker and runs in CI). The tests of
`PooledBlockEndToEndTests` and `PooledBlockResumeTests` run over the default pool through the gateway, that is over the
session transport of `PooledScopes`, which a test adapter (`SessionTypeScopes`) puts behind the interface a run uses; they
prove what the block proxy, the registrar and the pool do with a block, not how the scope is carried. The grain path is proven
by the rows that name `GrainRunScopeBlockTests`, `ScopeGrainOpeningTests` and `PoolHostBlocksAcrossReplicasTests` below. The
tests that lose the pool end its session from the test body:

| Contract | Test |
|---|---|
| The registrar registers the blocks from the manifest's declaration, a run executes them in the pool, inputs are converted by their port types and outputs pass the engine's own gate | `A_workflow_run_executes_the_fixture_block_in_the_pool` |
| A plugin without a plugin factory is described and its blocks run | `A_block_only_type_runs_its_block` |
| A block gets the run's granted facades and null for an ungranted one | `A_block_calls_a_granted_facade_and_gets_null_for_an_ungranted_one` |
| A facade a block kept after its run ended is refused and a later run's scope is untouched | `A_facade_a_block_kept_after_its_run_fails_without_touching_a_later_run_s_scope` |
| Blocks of two runs share the statics of one type context, and an instance of the assembly does not | `Blocks_of_two_runs_share_a_static_and_an_instance_of_the_same_assembly_does_not` |
| A pool lost mid-execution fails the node at once and a retrying node runs again in a fresh scope after the pool connects again | `A_retrying_node_whose_pool_is_lost_fails_without_waiting_for_a_pool_to_connect` |
| A node without retry goes through its error policy with the code `plugin-pool-lost` | `Losing_the_pool_mid_execution_sends_a_node_without_retry_through_its_error_policy` |
| An output over one call fails the node with `block-output-too-large`, the pool serves on and no log line holds the value | `A_block_that_returns_five_megabytes_fails_the_node_and_leaves_the_pool_serving` |
| A secret input is revealed in the backend, and only when the block asks (through the real sandbox and pool, without a workflow run) | `A_secret_input_is_revealed_only_when_the_block_asks` |
| A block of a run on either replica executes in the pool through the scope grain, and a secret input is revealed by the replica that runs the workflow even when another replica is registered | `GrainRunScopeBlockTests` |
| A workflow run at either replica runs a block of a pooled type and gets a secret input revealed, and a run scope whose home replica stopped is closed and answers `NotRunning` | `PoolHostBlocksAcrossReplicasTests` (the integration project) |
| A scope whose home leaves the live replicas is closed in the pool, an open scope is not collected while idle, and a scope closed while its open runs is closed again when the open completes | `ScopeGrainOpeningTests` |
| A block call after the pool closed the scope fails as the retryable `plugin-pool-lost` and the next attempt opens a new scope | `GrainRunScopeBlockTests` |
| A script host call of a block is served by the replica that runs the workflow as the run's owner and execution | `GrainRunScopeBlockTests` |
| A new run uses the updated assembly while a running execution finishes on the old one | `An_updated_assembly_serves_new_runs_while_a_running_execution_finishes_on_the_old_code` |
| A run compiled before an update that removes a port still runs, and a run compiled after it does not compile when a node maps the port | `A_run_compiled_before_an_update_that_removes_a_port_still_runs_on_the_code_it_was_compiled_against`, `A_run_started_after_an_update_that_removes_a_port_does_not_compile_when_a_node_maps_it` |
| A parked run that is due at a process start resumes after the blocks are registered and is not abandoned | `A_parked_run_is_resumed_once_the_blocks_are_registered` |

The remaining contracts are proven on one side of the boundary, with the other side stood in for:

| Contract | Test |
|---|---|
| The pool answers a type's descriptor and the block parts of a description keep their shape on the wire, and an assembly with one type that does not load is described with the types that loaded | `PoolInstanceHostTests`, `PluginWireTests`, `PoolPartialTypeLoadTests` |
| The registrar's refusals (shape, shared port name, over-long text, installed-assembly outcome), its boot registration and its current owner | `PooledPartsRegistrarTests`, `PooledBlockTextBoundTests` |
| A hot install or update swaps the blocks without a restart, an assembly without registrations removes them, and a refused update removes the previous blocks | `PooledPartsHotInstallTests` |
| An uninstall releases the type's context in the pool and removes its trigger types first | `PooledTypeReleaseTests` |
| The trigger registry's owner rules | `TriggerPluginRegistryTests` |
| A pooled factory answers every trigger member from its description | `PooledTriggerFactoryTests` |
| The registrar registers, replaces, refuses and removes trigger types at boot and at a hot install, and refuses a text that is missing or too long | `PooledPartsRegistrarTests`, `PooledPartsHotInstallTests`, `PooledPartTextBoundTests` |
| Execution holds no more than sixteen places per type, opens one scope per run and type, and is not cut by a deadline | `PooledWorkflowBlockPluginTests` |
| The pool converts inputs by their port types and writes outputs as JSON | `PoolBlockValuesTests` |
| The failure kinds, the secret reveal and the block's context are the ones in this section | `BlockTypeEndpointsTests`, `BlockHostEndpointsTests` |
| Every script host target runs as the owner and execution of the run its binding carries, and refuses a binding without `workflows.script-host` or without a run | `ScriptHostEndpointsTests` |
| A trigger answers its outputs, a refused start, a refused version or a parked run, and runs on the run's trigger chain, so a cycle and a chain past ten are refused | `ScriptHostEndpointsTests` |
| The pool offers the script host only with the permission, keeps the backend's clock, and throws the same exceptions for each trigger answer | `PoolScriptHostServicesTests` |
| A block's execution pins its run to the scope, carries the backend's clock, and a block of a run a script started is refused when the type's places are taken | `PooledBlockScriptRunTests` |
| Only a privileged block of `csharp-script`, with scripting on, may register `CSharpScript` | `WorkflowBlockRegistryTests` |
| A trigger arms, fires and stops in a type scope as [a workflow trigger runs in a type scope][trigger-scope] describes | `TriggerTypeEndpointsTests`, `TriggerWireTests` |
| No workflow starts, resumes or recovers in safe mode | `ReeveWorkflowExecutionGateTests` |

### What proves the triggers and alert subscribers of a pooled type

The contracts of the triggers and alert subscribers of a pooled type that cross the process boundary are proven with the
real pool process, the real registrar, the real trigger registry, a trigger sync runner built over them and the real
alert bus, in `PooledTriggerEndToEndTests` and `PooledAlertSubscriberEndToEndTests` (the unit test project, which needs
no Docker). The runner starts a run through the dispatcher's own path, and the workflow engine it calls is a recording
stand-in. These tests reach the pool process over its session through the test adapter `SessionTypeScopes`, not over a
scope grain, so the rows below prove what the backend and the plugin do on their two sides of the scope; what a scope
grain adds (that it is open, that a silo that lost it answers not open, that a trigger or a subscriber is ensured again)
is proven by the rows of the next table that name an Orleans silo. The tests that lose the pool end its session from the
test body:

| Contract | Test |
|---|---|
| The registrar registers the trigger type from the manifest's declaration, the runner arms it, and a fire starts a run with the payload the plugin sent | `An_armed_fixture_trigger_fires_a_run` |
| The fires of one arm start their runs in the order the plugin made them | `Twenty_fires_start_runs_in_their_order` |
| A lost pool connects again and the trigger is armed again by the next sync, without an unarmed alert | `Losing_the_pool_re_arms_the_trigger_after_the_pool_connects_again_without_an_unarmed_alert` |
| After a loss the runs that start are the one for the fire the lost process made before it died and the one for the fire of the process that connects next | `A_kill_leaves_one_run_for_the_fire_of_each_process` |
| A fire the plugin makes while the backend stops its arm starts no run | `A_fire_made_while_the_arm_is_stopping_starts_no_run` |
| A start that outlasts the runner's bound times out there, the pool stops and disposes the trigger when the start returns, and a fire the trigger makes right after its start returned starts no run | `A_trigger_whose_start_hangs_times_out_in_the_runner_and_is_stopped_in_the_pool_when_it_returns` |
| An update re-arms the trigger on the new assembly in a new context, the old arms are stopped and disposed, and the old context is retired | `An_updated_assembly_s_trigger_is_re_armed_on_the_new_code_and_the_old_context_is_retired` |
| An uninstall stops the arms, and the released type loads again with fresh statics | `An_uninstall_stops_the_arms_and_releases_the_type` |
| An alert raised on the bus reaches the subscriber with every member, and the work it does after it returned reaches its granted facade | `A_raised_issue_reaches_the_fixture_subscriber_and_its_later_work_reaches_a_granted_facade` |
| An issue raised by a pooled instance is answered while a subscriber delivery is parked | `An_issue_raised_by_a_pooled_instance_answers_while_a_subscriber_delivery_is_parked` |
| After the pool was lost the next alert is delivered on the returned pool | `After_the_pool_is_lost_the_next_alert_is_delivered_on_the_returned_pool` |
| An alert raised while the pool is down waits for the pool to connect again and is delivered once, in order | `An_alert_raised_between_the_loss_and_the_return_is_delivered_after_the_pool_connects_again` |
| A pooled subscriber finds the running instance of its own type through `IOutputPluginLocator` and delivers through its `INotificationSink` | `A_pooled_subscriber_delivers_an_alert_through_the_located_instance_of_its_own_type` |
| A subscriber and a trigger of one assembly share one context and its statics | `A_static_a_subscriber_and_a_trigger_of_one_assembly_share_is_one_object` |
| An alert still queued for a subscriber when the update replaces its slot reaches no class after the swap | `An_alert_queued_for_a_subscriber_the_update_replaces_reaches_no_class_after_the_swap` |

The remaining contracts are proven on one side of the boundary, with the other side stood in for:

| Contract | Test |
|---|---|
| The trigger and subscriber parts of a description keep their shape on the wire, and no trigger or alert record prints a value | `PluginWireTests` for the shape; `TriggerWireTests`, `AlertWireTests` for the printing |
| The pool arms, fires, stops and disposes a trigger, with its lifetime token, its payload rules and its stop order | `TriggerTypeEndpointsTests`, `PoolTriggerArmTests` |
| The pool activates a subscriber and delivers to it | `AlertTypeEndpointsTests` |
| The pool's locator returns the running output instances of the caller's own type, as the plugin objects, to an instance and to a type scope without a grant | `PoolOutputPluginLocatorTests` |
| The backend's pooled trigger arms, stops, is lost and disposes, and a fire reaches the lane's context | `PooledTriggerPluginTests`, `TriggerHostEndpointsTests` |
| The registrar registers, replaces, withdraws and refuses the subscribers of a pooled owner inside the commit of the swap | `PooledPartsSubscriberTests` |
| The bus queues an alert per pooled subscriber, keeps its order, drops on a full queue and retires a slot's scope before its facade | `PooledAlertSubscriberTests`, `SystemAlertBusPooledSlotTests` |
| A publish under a parked pooled delivery reaches the other slots at once, and no text of an alert is logged | `SystemAlertBusPooledSlotTests`, `PooledAlertSubscriberTests` |
| A registration of a pooled owner at boot asks for a trigger sync at once | `PooledPartsRegistrarTests` |
| A lost arm is stopped, disposed and started again in one pass | `TriggerLostArmTests`, `TriggerLoopTests` |
| A pooled trigger is lost when its scope does not answer that it is open, when the answer cannot be had, and when its type moved to another pool, and is never lost once retired | `PooledTriggerEnsureTests` |
| A subscriber's ensure opens and activates its scope before any alert, leaves an open scope alone, activates again after a lost activation, skips a type that is placed nowhere, and an alert that meets a gone scope is delivered on a fresh one | `PooledAlertEnsureTests` |
| A scope grain answers open for its binding only while it holds it, an empty activation answers not open, a pool that cannot be asked is not open, and a scope whose home refused its binding is closed by its grain | `GrainTypeScopesTests` (the grain half: a refused binding closes its scope and later probes answer not held), `ObserverHostCallerTests` (the marking half: only an `instance_unknown` answer of the home marks the binding). No test drives the two together through a real home |
| A pooled type's trigger lies in the leader lane and is armed by the leader loop only | `TriggerLanesTests`, `TriggerLoopTests` |
| The probes of a pass run together and are bound, a probe that gives no answer restarts nothing, and a trigger whose grain answered that it does not hold the arm is restarted in the same pass | `TriggerLoopTests` |
| A home that registers again under the same replica id with another incarnation is lost at once, and a binding that was refused by its home or forgotten leaves no state | `HomeLossWatchTests`, `GrainTypeScopesTests`, `ObserverHostCallerTests` |
| A registration round that succeeded asks the trigger host for a sync, and one that failed does not | `PoolObserverRegistrarTests` |
| A type is released through the cluster in every connected pool when it is uninstalled and in the pools it left when it moved | `PoolTypeReleasesTests` |
| A slot starts ensuring only once its replacement is committed | `SystemAlertBusPooledSlotTests` |
| An alert raised while the silo is away is delivered after the pool connects again | `PoolHostAlertsAcrossReplicasTests`, `PooledAlertEnsureTests` |
| A pooled trigger is armed by the trigger host in a scope grain, fires, and is armed again by the next ensure after its silo was lost | `PoolHostTriggerLaneTests` (a real silo, two backend replicas and PostgreSQL) |
| An alert raised at either replica reaches the pooled subscriber of the type, and the subscriber is activated again after its silo was lost | `PoolHostAlertsAcrossReplicasTests` (a real silo, two backend replicas and PostgreSQL) |

### The workflow trigger types of a pooled type are registered from the manifest

The backend builds no trigger registration of a pooled owner from the assembly. A trigger of such a plugin never runs a
constructor or a getter in the backend, at boot or at a hot install. A plugin without a plugin factory is marked
instanceless.

`PooledPartsRegistrar` registers the trigger types of an owner from the same declaration that carries its blocks, in
the same places and under the same rules: boot, and a hot install or update. One declaration serves both, and the
owner's refusals are shared. A refusal of the owner (the installed-assembly outcome) registers no trigger type,
removes the trigger types the owner held and is final. A block shape that is refused withholds that block only: the
trigger types of the declaration are registered. A refusal
of the owner at a hot install or update whose activation fell short leaves the registered trigger types as they are,
as it leaves the alert subscribers' slots.

The write runs where the block swap runs, inside the same registry commit and under the type's activation gate, and
only while the owner is the current one of the type. At boot there is no concurrent writer; at a hot
install it is the install's commit, so an install that a newer one superseded, or whose activation fell short, registers
no trigger type. A pooled type with trigger types and neither blocks nor alert subscribers is swapped the same way. The
write registers one factory per described trigger type through the registry's owner rule, removes the trigger type ids
the owner held and the new description lacks, and then asks the trigger lanes to restart the arms of every trigger
type id it registered and to sync, so the arms move to the new assembly and a boot does not wait for the 30 s
backstop.

The trigger registry knows the owner of a trigger type id. A pooled owner's id that is registered without an owner (a
built-in type) or by another owner is refused alone, logged at Error naming the id and who
holds it, and the owner's other trigger types are registered. A plain registration of an id that an owner holds is
refused with an `InvalidOperationException` naming the id and the holder, and the owner keeps the id. A
trigger type id of a plugin must therefore be its own: two plugins that describe the same id refuse the second.

A text of a declared trigger (its own, and those of its configuration fields, their options and its fire payload
fields) that is missing, or longer than `PoolCallLimits.MaxErrorMessageLength`, refuses that trigger type alone with an
Error log of the cut text, and so does an id that the declaration carries twice. The alert subscriber names of the
declaration are checked the same way and refused alone. A null entry of a declared list (a block, a trigger type or an
alert subscriber, or an entry of a list inside one of them) refuses that part alone, as a missing text does.

An uninstall removes the owner's trigger types before it releases the type's context in the pool and asks the trigger
lanes to sync, which stops every arm whose type is no longer registered. An update and an uninstall act on the arms at
the next sync, not at once. Until the registrar has registered a pooled owner's trigger types, because the owner was
refused or the type is not installed, the ids are unknown to the registry: a save of an automation that uses one is
refused, and its stored configuration is shown as stored.

### A workflow trigger runs in a type scope

`plugin.trigger.arm` creates a trigger in a type scope and starts it, and `plugin.trigger.stop` stops it. Both are
answered by `TriggerTypeEndpoints` of `PoolEndpointSets.Types`, run under the scope's binding and count as one call of
the scope. The arm carries a `TriggerArmRequest` of the trigger type id, the owner's user id and the trigger's
configuration, which the backend has already decrypted: the request prints the trigger type id, the owner and the
configuration's key names, never a value. Both targets answer `PoolEmpty`. There is no dispose target: closing the scope
disposes the trigger.

The pool reads the trigger factories of a context once, as it reads block factories: `TriggerTypeEndpoints` keeps them
in a `ConditionalWeakTable` keyed by the context, read from every `ITriggerPluginRegistration` of the assembly. A
registration that throws while it lists its triggers fails the call `factory_failed`, naming the registration class,
and stores nothing, so the next call reads again. A trigger type id none of the factories has is answered
`trigger_unknown`. A failure of the plugin is answered as every plugin failure is (`plugin_failed`,
`plugin_not_supported` or `plugin_argument_invalid`, by the exception's type), its message cut with
`PoolCallLimits.CutMessage`.

A scope holds at most one arm. A second arm of a binding, also while the first one is still starting, is refused
`plugin_argument_invalid`; an arm that failed or was cancelled leaves the binding free to arm again, and a trigger that
was stopped does not (the next arm of that binding is refused until the scope is closed). The handler calls
`Create(config)` of the factory, builds the engine's `TriggerContext` with the owner's id and the fire callback below,
and awaits `StartAsync(context, lifetime)`. A trigger whose `Create` or `StartAsync` throws is disposed without a stop,
because it never started.

The `lifetime` token is the arm's own, not the call's. It is cancelled when the arm is stopped or disposed, and by the
arm call's token only while the arm call runs, so a trigger that keeps the token for its timers and loops finds it live
after the arm was answered. The pool cancels a
token the way the session cancels its own: its callbacks run on the thread pool and a failure of the cancellation is
logged.

When `StartAsync` returns and the call's token was not cancelled meanwhile, the arm is handed to the scope with
`OwnAsync`. When the call was cancelled meanwhile, the pool stops and disposes the trigger at once, as soon as the
plugin's `StartAsync` returned, and keeps no arm. An arm that finishes starting after its scope closed is disposed by
`OwnAsync` the same way, and the handler then does nothing more.

`plugin.trigger.stop` cancels the lifetime and calls the trigger's `StopAsync` once; a second stop awaits the first and
calls nothing, and a binding without an arm answers success. A scope close runs `StopAsync` before `DisposeAsync` on a
trigger that was not stopped and runs `DisposeAsync` alone on one that was. A failure of one step is logged through the
scope's logger and does not skip the next. A trigger whose `StopAsync` never returns holds its scope's close. The
lifetime is cancelled before `StopAsync` is called, its callbacks run on the thread pool, and the close
awaits them before it disposes the source, so a trigger waiting on its lifetime is woken at a close.

The fire callback is what the plugin calls through `TriggerContext.FireAsync`, from any thread and from the moment the
context exists, also while `StartAsync` is still running. It writes the payload and sends `host.trigger.fire` with a
`TriggerFireRequest` of the scope's subject id, the fire key and the payload, which prints the subject id and the
payload's key names and never a key or a value. The call is ordered on the binding's lane, so the fires of one arm reach
the backend in the order the plugin made them. A payload is written by the rules of `TriggerPayloadBounds` as far as the
pool can apply them: a `DateTime` or a `DateTimeOffset` value is
dropped and logged at Warning naming the key (a date does not survive a wait; the woken run carries no note of it),
every other value is written with `PluginValues.ToElement`, and one whose
serialization throws anything is dropped alone and logged at Warning naming the key, the CLR type and the exception
type, never the exception message. A date inside a nested object crosses as its ISO text. The backend applies
`TriggerPayloadBounds` to what arrives.

The callback completes normally whatever the host call did, except that the caller's own cancelled token is thrown on: a
fire the backend refused, a fire over the one-call limit and a fire after the scope closed are dropped, and where the
scope's logger still works a Warning with the reason is logged, never the payload.

### An alert subscriber runs in a type scope

`plugin.alert.activate` constructs the alert subscriber of a scope and `plugin.alert.deliver` hands it an alert. Both
are answered by `AlertTypeEndpoints` of `PoolEndpointSets.Types`, run under the scope's binding and count as one call
of the scope. `AlertActivateRequest` carries the full name of the subscriber class, which must be one of the concrete
classes of the scope's assembly that implement `ISystemAlertSubscriber` (the classes the declaration lists); an
unknown name is refused `subscriber_unknown`. A scope holds one subscriber: a second activation is refused
`plugin_argument_invalid`, also while the first is under construction, and a failed activation leaves the scope free to
activate again.

The class is constructed with `ActivatorUtilities.CreateInstance` over a provider that answers only
`IPluginHostServices`, `ILoggerFactory` and `ILogger<T>`, so the choice among public constructors,
`[ActivatorUtilitiesConstructor]` and defaulted parameters is the activator's. The
`IPluginHostServices` is the scope's: its audit sink, issue registry, cache and the rest write through the scope's
binding, and a facade is reached only where the grant names it. The logger factory and the typed logger do not create
loggers of their own: every line a subscriber writes through either goes through the scope's logger, so it carries the
category `Plugin.<plugin type id>.<derived subject id>` of the scope's logger, whatever category the class asks for. A factory refuses
`AddProvider`. A class the activator cannot construct (no public constructor whose
parameters the provider answers) is refused `factory_failed` with `The alert subscriber <class> cannot be constructed
(<exception type>: <message>).`, which carries the base exception's type and message, or its type and simple name for a
failed dependency (see below). A constructor whose base exception is a `FileNotFoundException`, a `FileLoadException` or
a `BadImageFormatException` is answered the same way, also when the plugin's own code threw it. Any other constructor
failure is a plugin failure, as any exception of plugin code is.

A text the pool sends never carries a server path, and the runtime's message for a dependency that cannot be loaded
carries one when the file is present but bad (`BadImageFormatException` and `FileLoadException` name the full path). The
pool therefore renders a `FileNotFoundException`, a `FileLoadException` and a `BadImageFormatException` as
`<exception type>: <simple name>` wherever it puts a failure into an answer, a refusal or a health report: the simple
name is the assembly's name for a display name and the file name without its directory for a path. The name is the
exception's `FileName`, or the file its message quotes (from the first to the last quote) where the runtime leaves
`FileName` empty, and a failure that names no file is rendered as the exception type alone. This holds for a plugin
failure (`plugin_failed`), a registration or a factory that fails, a block execution that fails and the subscriber
construction above. Any other exception keeps its own message.

The scope owns the subscriber (`PoolTypeScope.OwnAsync`): at close the pool disposes it, through `DisposeAsync` when it
is `IAsyncDisposable` and `Dispose` otherwise. `AlertDeliveryRequest` carries the
`RepairsIssueRaisedEvent` as it is and prints the issue id and the code only, never the message or the fix hint.
`plugin.alert.deliver` calls `OnAlertRaisedAsync` with the call's token, which the backend's cancellation cancels; a
scope without an activated subscriber answers `subscriber_unknown`, and a throw is answered as a plugin failure. What a
subscriber starts and leaves running, such as a queue it drains later, keeps using the scope's host services until the
scope closes.

### The backend delivers an alert to a pooled subscriber through its slot

The registrar builds one slot entry for each class the owner's declaration lists, named by its full name, and hands
them to the subscriber swap wherever it hands the owner's blocks to the block swap: boot, and a hot install or update.
The backend wraps no alert subscriber type of the assembly. The swap replaces the owner's slots, records the ledger
and the outcome, and an entry is matched to the slot of an earlier version
by that name, so an update swaps the slot in place and a dropped class loses its slot. A refusal of the owner withdraws
its slots and is final, and a refused block
shape leaves them registered. A name that is missing, longer than `PoolCallLimits.MaxErrorMessageLength` or listed
twice refuses that subscriber alone, logged at Error with the name cut. The grant of the slot names the class by the
last segment of its full name.

A slot of a pooled type holds a `PooledAlertSubscriber` built on the slot's facade. Building it calls no pool and
starts the slot's ensure loop. `OnAlertRaisedAsync` puts the alert into the subscriber's queue and returns, so a publish
never waits for a pool and the other slots are reached at once. An alert of a pooled subscriber is lost when the queue
holds 64 alerts (the new one is dropped and a Warning names the owner, the class and the issue code, never the message),
when its type is not assigned to a pool, when its pool does not connect within 30 s of the pump taking it, or when the slot is replaced
or withdrawn while alerts wait. A delivery that was in flight when the pool died, one that fails and one that times out
are not retried, except as the next paragraph says: an alert reaches the class at most once. Alerts of one slot are
delivered in the order they were published.

Every replica holds its own slots and delivers the alerts its own bus publishes, each into its own scope grain of the
type's pool. A plugin author sees that: with more than one backend replica each replica activates its own copy of a
subscriber and delivers only the alerts that replica raised, so a subscriber that keeps state sees a share of the alerts
of the installation, not all of them. A replica forwards nothing to another, so an alert reaches the subscriber of the replica that raised it
whichever replica holds the trigger host, and an alert that more than one replica publishes is delivered once for each
publishing replica.

The slot keeps its scope alive by one idempotent ensure, which runs when the slot is built and every 30 s
(`PooledAlertSubscriber.EnsureInterval`, measured with the subscriber's `TimeProvider`). The ensure holds the slot's scope
gate and does what the delivery does before it sends: with a scope that is running, in the pool the type is assigned to
and, for the ensure only, answers open when its grain is asked (`ITypeScopeGrain.IsOpen`), it does nothing. With no scope,
or with one that is not running, that sits in another pool than the type's or that the grain no longer holds because its
activation was lost, it closes the old scope in the background, opens a type scope of the owner with the slot's facade
and activates the class (`plugin.alert.activate`). A type that is not assigned to a pool is skipped. A failed ensure logs a
Warning with the owner, the class, the failure's code and the exception's type, once for each change of the code, and the
next ensure tries again.

The first alert starts the slot's pump, which takes one alert at a time and holds the same gate. It gets the slot's scope
as the ensure does, without asking the grain, and delivers (`plugin.alert.deliver`); each of the three calls is bound by
30 s and the pump's calls share one token. A delivery that the pool answers `instance_unknown` because the grain lost
its activation since the last ensure closes that scope and opens, activates and delivers once more on a new one. A delivery that meets a pool that is not
connected waits once for the pool to connect and for this replica to register its host observer with the pool again, at most
`PooledAlertSubscriber.DeliveryBound` (30 s, measured with the subscriber's `TimeProvider`), and then tries again; when the pool does not connect within the bound the alert is dropped
with a Warning. These two are the only deliveries that are repeated. A failed open, activation or delivery otherwise drops that alert and logs a
Warning with the owner, the class, the issue code, the failure's code and the exception's type, never the pool's message,
which is the subscriber's exception text and can quote the alert; the next alert tries again, with a new scope when the
activation failed or the pool was lost. An ended scope is closed in the background.

When the slot's built subscriber is retired, by a replace, a permission rebuild, a withdrawal or the bus's disposal, the
bus waits for the deliveries in progress on the slot, then awaits the subscriber's dispose for at most 30 s, and only
then disposes the facade, which the pool may still deliver to or close on. The dispose stops the ensure loop, cancels the
call in flight, so the alert already taken from the queue does not reach the class after the swap, drops what is queued
(one Information line with the count) and closes the scope, in which the pool disposes the subscriber.

### The backend arms a pooled trigger in a type scope

The factory of a pooled trigger type creates a `PooledTriggerPlugin` for each arm the trigger sync lane builds. `Create`
opens nothing; `StartAsync` is the arm. A trigger type of a pool is in the leader lane: the trigger host arms it, whichever
replica holds a session of the pool, and every other replica arms nothing ([the
lanes](automation.md#triggers-lie-in-two-lanes-feed-and-leader)). The lane's 5 s start bound, the abandon of a late
start, the grant checks and the arm alert (`automation.trigger_unarmed`, after 30 s and two passes) apply to it as to any
trigger. The 5 s bound covers more than the plugin's `StartAsync`: `StartAsync` of the backend's trigger first opens the
scope grain, which hashes the assembly in the backend and, for the first arm on a new pool process, verifies the type
there ([the pool verifies a type before its first use](#the-pool-verifies-a-type-before-its-first-use)) and loads the
assembly in the fresh process. That first arm can therefore outlast the bound, once for each new pool process; the lane
cancels it, closes its scope and arms the trigger again at the next pass. When the trigger type's pool is not connected
to this replica, `StartAsync` fails at once with `pool_not_running` and the text "The pool '{id}' that runs this plugin is
not connected." and never waits for it. The failure carries the pool, and the lane logs the first such failure of a
trigger's stretch as one Information line, "Trigger {TriggerId} ({TriggerTypeId}) waits for the pool {PoolId}, which is
not connected. It is armed when the pool is back.", and the repeats as Debug, with no Error and no exception object; its
set of waiting triggers is cleared where the trigger arms, where its start fails for another reason and where its start
exceeds the start bound. The arm failure and the alert `automation.trigger_unarmed` keep their 30 s and two-pass bound.
The every-replica service wakes the lane's sync when a pool connects to this replica, so a pool that is back arms its
triggers without waiting for the next pass and without an alert.

A pooled trigger whose `StartAsync` never returns does not stay unarmed. At the lane's 5 s
bound the backend's arm call is cancelled, the plugin is disposed and the next pass arms the trigger again, so the
trigger is retried at every pass and each try leaves its hung start in the pool until the pool restarts. The arm alert
names it after 30 s and two passes.

An armed trigger holds one scope grain of its plugin type, opened with the owner's assembly path and the trigger's id as
the scope's subject (the `__triggerId` of the configuration the lane passes), as the scope kind `Trigger`. The scope's
host services hold a logger only, writing to the pool's log with the category `Plugin.<plugin type id>.<trigger id>`: no
facade and no egress gate, and every other member answers with a message that names a workflow trigger. A client the
trigger builds itself reaches the network from the pool process, with its pool's network (the network its operator gives
it). The plugin records the arm (the binding and the lane's `TriggerContext`) before it sends anything, because a trigger
may fire before its arm call returns, and then sends `plugin.trigger.arm` with the decrypted configuration, the owner's
user id, the owner `PoolOwners.Type` and a deadline of 30 s. A failed or cancelled arm call removes the record and starts
the close of the scope, which stops and disposes whatever the pool kept, also an arm the pool answered after the lane gave
up ([a workflow trigger runs in a type scope][trigger-scope]); the plugin keeps that one close, and its dispose awaits
it, because the lane awaits an old arm's dispose before it starts the successor.

`StopAsync` marks the arm stopped first and then, unless the trigger is known lost, sends `plugin.trigger.stop` with the same owner and a deadline of the
lane's 30 s lifecycle budget plus 10 s. `DisposeAsync` removes the record and awaits the close of the scope. On a scope
that is not running (it ended, or its pool is not connected), both do their local part, send nothing and log
nothing. The lane runs the arm, the stop and the close under its pass lock, as it does for every trigger; [the backend
never blocks on a pool call](constraints.md#the-backend-never-blocks-on-a-pool-call) names it as the one serialized
pass a pool call runs in.

`TriggerHostEndpoints` answers `host.trigger.fire` through `HostEndpoints.Handle` for type bindings, with the subject id
of the request as the subject, and finds the arm by the binding object. A binding that is not an armed trigger is
refused `facade_not_granted` (the binding is not an armed trigger), and an instance binding is refused by the endpoint's
kind check. A fire key longer than `PoolCallLimits.MaxErrorMessageLength` is refused `malformed_request` before the arm
is looked up; the key is part of the deduplication key. A fire of an arm marked stopped is answered as a success, runs
nothing and writes no log line: a fire made while the arm is stopping is dropped. Otherwise the payload is read with
`PoolJsonValues.ToClr` (a number is a
`long` when it fits and a `double` otherwise, a null stays null) and the handler awaits the `TriggerContext.FireAsync`
the lane built, which applies the lane's checks (abandon, eligibility, the owner's view, deduplication and the run gate)
and the payload bounds. The handler takes no lock of the lane.

The lane keeps an armed pooled trigger by one idempotent ensure, its pass. At each pass the lane asks every armed trigger
that reports itself losable (`ILosableTrigger.IsLostAsync`) whether it is lost, and treats a lost trigger as an arm whose
identity changed: it stops it (locally), disposes it and starts it again in the same pass. A pooled trigger is lost when
its binding ended (the scope's `Ended` token was cancelled, which the trigger's own dispose does and a lost pool client does not)
and it was not retired by a failed start or a dispose; when the type's assignment names another pool than the one the
scope was opened in, which leaves the old scope to be closed by the stop; and when its scope grain answers that
it does not hold the binding (`PooledScope.ProbeAsync`, bound by 5 s). A grain that was deactivated empty by a lost silo
or a pool restart answers that it does not hold it. A pool that is not connected, or does not answer within the bound,
leaves the state of the scope unknown: the trigger is kept, and the first answer after the pool is back decides. The
backend keeps no copy of the pool's state, and asks the grain whenever it needs it. The lane asks every armed pooled
trigger at the start of the pass, all together and each bound by 5 s, so a pool that does not answer delays a pass by
that bound once, whatever number of triggers it holds, and restarts only the triggers whose grain answered that it does
not hold the arm.
A restart that fails because the pool is not back yet is recorded as any failed start, is tried again at the next pass
and raises its alert only after the existing bound.

A trigger host that moves to another replica leaves the old replica's scopes open until that replica stops them: a
graceful loss of the kind stops its armed triggers, closing their scopes, and a replica that is gone has its bindings'
home lost, which the pool reads in its registry and answers by closing every scope the replica homed. The new trigger host
opens scopes of its own. A fire made in the pool by a scope whose home no longer holds its binding is answered
`instance_unknown` and ends the scope in the pool.

### A pooled plugin's host services

`plugin.create` carries a `CreateInstanceRequest` of the instance id, the binding id, the instance's configuration and a
`ScopeGrant`. The grant holds what the instance is allowed, apart from who it is: the plugin type id, the assembly path
and its SHA-256, the files digest, the replica id, the granted permissions, the granted device types (a flag for all of
them, or the names), the lowest log level the backend's logger enables, the gated facades, the egress settings and the
cache limit (`Plugins:CacheMaxEntries`, at least 1; the pool refuses a grant below 1 with `plugin_argument_invalid`, and
builds the cache of each binding with it). One function of the backend (`ScopeGrants.From`) derives it from the host
services of the binding. The files digest is always set, and the assembly path is the path of the entry assembly within
the build; the pool loads the entry from its own fetched copy of the build ([the pool's directory for plugin
files](#the-pools-directory-for-plugin-files-and-its-fetch)). The pool loads an instance from the grant's assembly path
and does not use the SHA-256 for an instance; for a type scope it keys the shared load context on it together with the
files digest. The backend names the gated facades the host services of the binding hold in `ScopeGrant.Facades` when it
creates the instance or opens the scope. `TryGet<T>()` in the pool answers the stub registered for `T` when its facade
name is among them and `null` when it is not, so a facade the grant does not hold reads the same in the pool as in the
backend. The pool creates a stub at the first call, answers the same object afterwards and disposes it with the host
services. The interface `IOutputPluginLocator` needs no grant and is answered by the pool itself for an instance and for
a type scope: it reads the pool's instance table at each call and returns the plugin objects of the running instances of
the caller's own plugin type, an instance pinned to another version of the type included. Unlike the backend's locator
it asks neither whether the replica is eligible nor whether an instance is admitted to dispatch, so on a fenced replica
it still returns the instances that run in its pool. `IHostTlsTrust` (facade `tls.trust`) is carried whatever the grant,
for every binding whose host services hold it (those of an instance always do), and `IHttpEgress` when the grant holds
`http.outbound`, as [a pooled plugin's HTTP egress](#a-pooled-plugins-http-egress) describes; their four `host.*`
targets are not in the table below. `IObjectStorageAccess` is carried when the grant holds `storage`, as [handles and
object storage](#a-pooled-instances-handles-and-object-storage), and the device state feeds of `IDeviceReadAccess` are
carried, as [subscriptions held in the pool](#a-pooled-instances-device-state-feeds). `IPluginConnectionOwnership` is
carried for an instance without a grant and never for a type scope, as [a pooled plugin holds its connection lease
through the backend](#a-pooled-plugin-holds-its-connection-lease-through-the-backend) describes.

| Facade | Interface | `host.*` targets |
|---|---|---|
| `devices.read` | `IDeviceReadAccess` | `devices.visible`, `devices.details`, `devices.get`, `devices.metadata.get`, `devices.metadata.set`, `devices.metadata.delete`, `devices.metadata.all` (the [state feeds](#a-pooled-instances-device-state-feeds) make no host call) |
| `devices.control` | `IDeviceControlAccess` | `devices.command`, `devices.raw-properties` |
| `devices.events` | `IDeviceEventContribution` | `devices.contribute-event` |
| `scenes` | `ISceneControlAccess` | `scenes.list`, `scenes.activate` |
| `settings` | `ISettingsStoreAccess` | `settings.config.get`, `settings.config.save`, `settings.config.delete`, `settings.value.get`, `settings.value.save` |
| `oauth.tokens` | `IOAuthClientTokenAccess` | `oauth.tokens.get` |
| `cache` | `IPluginDistributedCache` | `cache.get`, `cache.get-delete`, `cache.set`, `cache.try-set`, `cache.remove` |
| `push.devices` | `IPushDeviceAccess` | `push.list`, `push.delete` |
| `workloads.commands` | `IWorkloadCommandSender` | `workloads.send`, `workloads.send-await`, `workloads.ownership` |
| `workloads.observation` | `IWorkloadObservationView` | `observation.freshness`, `observation.catch-up`, `observation.checkpoint` |
| `workloads.endpoints` | `IWorkloadEndpointResolver` | `workloads.endpoint` |
| `peers` | `IPeerPluginInvoke` | `peers.list`, `peers.invoke` |
| `storage` | `IObjectStorageAccess` | `storage.exists`, `storage.metadata`, `storage.delete`, `storage.limits`, `storage.put`, `storage.read.*`, `storage.write.*`, `storage.list.*`, `storage.close` ([handles and object storage](#a-pooled-instances-handles-and-object-storage)) |
| `connection.ownership` | `IPluginConnectionOwnership` | `lease.acquire`, `lease.check`, `lease.release`, `holder.command`, `holder.typed-command`, `holder.resync` |
| none | `IOutputPluginLocator` | none: the pool answers it from its own instances |

Every instance holds `workloads.endpoints`; the other facades follow the grant, and `connection.ownership` needs no
permission and belongs to an instance only: the grant of a [type
scope](#a-type-scope-is-the-pools-home-of-code-that-is-not-an-instance) never names it. The scene service and the
settings store reach the plugin through the facade's own lambda: the lambda runs in the pool and the service or store it
receives is a stub whose members are the targets above. The registration of an OAuth refresh context uses
`host.oauth.refresh-context.set` and `host.oauth.refresh-context.clear`, which no facade gates.

The backend answers each target by asking the host services of the binding for the facade and calling it, which for an
instance is the object `DefaultSubFacadeWiring` built for it, so the grant, the device type scope, the ownership checks
and the audit run in the backend. The pool performs no authorization or
ownership check. A target whose facade the host services do not hold is refused `facade_not_granted`. A call can name
only a subject that a binding of its own pool replica serves: the binding in the request meta is resolved among the
bindings of the replica the call came from, and a request that names another subject than the binding's is refused
`instance_unknown`. The backend cannot tell which instance or scope in the process made a call, so the pool process is
the boundary.

The baseline calls that carry the binding's lane are the audit, device event and issue calls. A gated call carries
the owner and no lane: the plugin awaits it and orders its own calls, and a long call, such as a peer call or an awaited
workload command, cannot hold up the binding's device events, or wait on its own lane for a plugin that
calls back. A call has a deadline of 30 s that covers the time it waits at the gate; the lease and holder calls have the
deadlines of [the connection lease](#a-pooled-plugin-holds-its-connection-lease-through-the-backend), `host.tls.roots`
has 5 s, and the opening of a read and the commit of an upload of the object storage have 2 minutes. A call that carries
a timeout of its own, `SendAdapterCommandAndAwaitAsync` and `CatchUpAsync`, has that timeout plus 10 s, so the host's
answer to the timeout arrives before the deadline does. A call a plugin blocks a thread on is urgent and carries the
owner and no lane: the data protector, `GetPeers()`, the registration and removal of an OAuth refresh context,
`Limits` of the object storage and the fetch of the operator's trusted CA roots
(`host.tls.roots`) by `IHostTlsTrust`.

An owner, an instance or the code of one plugin type, has at most 16 outstanding calls to the backend and at most 16
from it, inside the 48 each direction allows, so one owner with slow calls cannot take every place. The calls of the
backend that count toward the 16 of an instance are its commands, typed commands, resync, redescribe, notifications,
peer calls to the plugin, the camera calls (media origin, plane ingest, WebRTC open, send,
can-negotiate and close), the adapter frame calls (`plugin.adapter.discovered`, `plugin.adapter.state` and
`plugin.adapter.data-frame`), the observation and checkpoint calls (`plugin.adapter.observe`, `plugin.adapter.gap`,
`plugin.adapter.checkpoint.create` and `plugin.adapter.checkpoint.restore`), the drain calls (`plugin.drain.capture` and
`plugin.drain.restore`), the menu read (`plugin.menu`), the view build, the diagnostics collection and view, the source
removal calls, the discovery scan, the onboarding context and commission, the HTTP endpoint request and the start and
ended calls of an action flow; its create, start, stop, dispose and health calls are urgent, carry no owner and count
toward neither limit, and the loss notice `plugin.lease.lost` is reserved and
counts toward neither limit. From the pool, an instance is one owner with 16 places: its host service calls, the
baseline calls, every facade call, the chunk calls of the object storage, `host.lease.acquire` and `host.lease.release`,
and `host.holder.command`, `host.holder.typed-command` and `host.holder.resync`, all carry the instance as owner. Slow
calls of an instance queue only its own calls, so 16 long calls of any kind never take a place from another instance.
`host.lease.check` is reserved and counts toward none of the limits, so an instance that fills its own 16 places still
sends the check within its 5 s deadline. The calls a plugin blocks a thread on (the data protector, `GetPeers()`, the
registration and removal of an OAuth refresh context, `Limits` of the object
storage and the fetch of the trusted CA roots) are urgent and count toward none of the limits; they share the 8 urgent
places of the pool's direction with every binding of the pool process.

A failure of a facade call crosses as a code, a message and at most 8 named string values; a serialized exception never
crosses. The pool re-creates the exception the SDK documents for the code and gives the plugin nothing else, and
`HostCallFailedException` is internal to the pool process, so the plugin can only catch it as `Exception`, which is what
an exception from inside the host is to the plugin. `HostFaultMapping` produces the codes from the
exceptions of the facades, `HostCalls` consumes them.

| Code | Raised for | Exception in the plugin |
|---|---|---|
| `permission_denied` | `PluginPermissionDeniedException` (data `permission`) | `PluginPermissionDeniedException` with that code |
| `peer_not_available` | `PeerPluginNotAvailableException` (data `pluginTypeId`, `detail`) | `PeerPluginNotAvailableException` |
| `peer_ambiguous` | `PeerPluginAmbiguousException` (data `pluginTypeId`, `matchCount`) | `PeerPluginAmbiguousException` |
| `peer_failed` | `PeerInvokeException` | `PeerInvokeException` |
| `argument_invalid` | `ArgumentException` and derived types, `InvalidDeviceCommandException`, `HelperInvalidValueDomainException` | `ArgumentException` |
| `invalid_operation` | `InvalidOperationException` itself, a missing or forbidden device, scene, workflow or helper, an offline device, `TypedCommandsNotSupportedException`, `HelperNotACounterDomainException` | `InvalidOperationException` |
| `not_supported` | `NotSupportedException` itself | `NotSupportedException` |
| `cryptography_failed` | `CryptographicException` and derived types | `CryptographicException` |
| `host_cancelled` | an `OperationCanceledException` the facade threw while the call's own token was not cancelled | `OperationCanceledException` |
| `deadline_exceeded` | the call missed its deadline | `TimeoutException` |
| `limit_reached` | a limit of the backend was reached (data `resource`: `handles`, `uploads`, `leases` or `replica-uploads`, the last being the limit of the pool replica; `limit`: the number) | `InvalidOperationException` whose message names the resource and the limit; a storage operation wraps it in `IOException` |
| `request_too_large` | the request does not fit into a frame | `ArgumentException` that names the target and the limit |
| `value_not_carried` | a value the plugin passed that the protocol cannot carry, or a stored value that does not bind to the type the plugin asked for | `ArgumentException` with the message |
| `host_failed` (any other exception of a facade, with its type name and message), `busy`, `facade_not_granted`, `session_ended`, `instance_unknown`, `handler_failed`, `target_unknown`, `malformed_request`, `malformed_response`, `response_too_large` | the session or the host, not the facade's own exception; `malformed_response` also stands for an answer of the backend that the pool could not read | `HostCallFailedException`, on purpose: the list is one member beside the mapper, and a test fails for a code that is neither mapped to a public type nor on it |
| any code of `host.block.secret.reveal` whose data holds `workflowCode` | the library refused to reveal a secret of a block's input | an exception that implements `IWorkflowCodedException` with that code, which ends the block's call as `block_failed` of kind `coded` |
| any other code | | `HostCallFailedException` |

A code whose data lacks a member the exception needs also becomes a `HostCallFailedException`. A facade's own
cancellation reaches the plugin as an `OperationCanceledException`. A value or an answer larger than one frame (1 MiB)
fails the call: a request is refused before anything is sent, with an `ArgumentException` that names the target and the
limit, and an answer fails with `response_too_large`, whose message names the limit. A device list whose JSON exceeds
one frame (1 MiB) does not fit. A stored setting that does not bind to the plugin's type fails with an error that names
the type and never the value.

A plugin in a pool sees the facades as follows.

- The current value of an unmapped device property is a string, a boolean, a `long` or a `double`; `null` stays `null`
  and an array or an object stays a `JsonElement`.
- The lambda of `WithSceneServiceAsync` and of `WithSettingsStoreAsync` runs in the pool, and each call on the service
  or the store is its own call into a backend scope, so two calls in one lambda are not one transaction.
- `SaveValueAsync<TValue>` serializes by the declared type, and a stored value the plugin's
  type cannot bind fails the call.
- A time to live of the distributed cache travels in whole milliseconds, rounded up, and `null` stays `null`.
- `SendAdapterCommandAndAwaitAsync` refuses a timeout that is not positive and a timeout longer than `int.MaxValue`
  milliseconds (about 24.8 days). In `CatchUpAsync` a timeout of zero, a negative timeout and `Timeout.InfiniteTimeSpan`
  mean no wait, and a timeout longer than `int.MaxValue` milliseconds, about 24.8 days, is carried as that maximum.
- `GetPeers()`, the registration and removal of an OAuth refresh context,
  `Limits` of the object storage and the synchronous `Read` of a storage read stream block the calling thread, because
  their members are synchronous, as the data protector does. The blocked `Read` ends at the deadline of the call.
- A state handler runs under a deadline of 30 s, as described in
  [the device state feeds](#a-pooled-instances-device-state-feeds).

A peer call needs the capability of the target: the pool lists the `peer-calls` contract, from `ExposesPeerCalls` of the
plugin, once, in the answer to `plugin.create`, and a later change of it is not seen until the instance is created
again. `host.peers.invoke` carries the depth of the peer calls that led to the call, `plugin.peer.call` carries it back,
and the pool keeps it in an `AsyncLocal` as the backend does, so the limit of 8 holds across processes. The depth a pool
sends is taken as given within 0 to 8: `host.peers.invoke` refuses another depth, and a plugin type id that is empty,
blank or longer than 512 characters, with `malformed_request`. The limit stops an accidental loop. A deliberate loop is
bounded at each hop by the gate of the side that sends it: the pool's gate keeps at most 16 outstanding
`host.peers.invoke` calls for the calling instance as owner, each with a 30 s deadline, and the backend's gate keeps at
most 16 outstanding `plugin.peer.call` calls for the target instance as owner, each with the 30 s of
`PoolDeadlines.Call`. A target that runs in the backend's process has no backend deadline.
What the backend takes on trust from the depth and the deadline a pool sends is listed in [what the backend takes on
trust from a pool](security/plugin-trust.md#what-the-backend-takes-on-trust-from-a-pool). A handler in the pool that
throws `PeerInvokeException` reaches the caller as a `PeerInvokeException` with its message, cut to the error message
limit; any other failure of the handler is the backend's "failed to handle the call", and a handler that answers `null`
fails the call with "The peer handler answered nothing." A handler that throws `OperationCanceledException` while its
token is not cancelled fails the call.

A plugin registers its OAuth refresh context with `OAuthRefreshContextRegistry.Register`, from `StartAsync` or from a
task it started there. In the pool the registration is a blocking call to the backend, which sets the context in the
registry that the token refresh reads for the instance id, and `Remove` clears it. The backend also clears the context
when the instance is stopped or disposed, when its start fails and when its pool is lost, through the cleanup that runs
when an instance is unbound. A registration that arrives after the instance was unbound is cleared at once, so a
stopped instance leaves no context behind. Registering for another instance is refused in the pool and never reaches the
backend. The registry lives in the process of the pool's host. The replica that owns the token refresh reads the context
of an instance whose pool another replica hosts from that host by a forward, and any outcome but an answer that holds a
context skips the instance for that pass without counting a refresh failure.

### A pooled plugin's HTTP egress

A binding whose host services hold `IHttpEgress`, which is to say whose grant holds `http.outbound`, has the vended
client in the pool. `plugin.create` for an instance and `plugin.scope.open` for a type scope name `http.egress` among
the facades, and `tls.trust` when the host services hold `IHostTlsTrust`, and carry the binding's proxy settings: the
proxy's host and port, the user name (the binding's subject id: the instance id or the scope's subject id), the
password, the connect timeout and the cap of the client's response buffer. The backend opens the credentials before it
binds, so no host call and no plugin code runs before they exist, and every way a start or an open ends without a
running instance or scope (a failed create or start, a failed or cancelled open, a cancelled start, a lost replica)
refuses them. Disposing the instance, closing the scope, replacing a binding and losing the pool do the same through the
cleanup of the binding, which closes the grant when the binding is unbound. A restart of an instance draws a new
password, and so does every open of a scope.

The proxy address a binding is sent is the advertised host and the listen port of the proxy's one listener, which the
backend binds only when the section `Plugins:Pools:EgressProxy` is set
([configuration](../operations/configuration.md#the-pool-processes)); `PoolEgressAccess.Open` makes the settings. A
binding whose host services hold no egress gate is sent no proxy settings. A binding that holds a gate, on a host
without the section, is refused before any credentials are made: the start or the open fails with a
`PooledPluginCallException` of the code `egress_proxy_not_configured` and the text "The plugin type '{type}' uses
network egress and runs in the pool '{pool}', but no egress proxy address is configured (Plugins:Pools:EgressProxy).".
The code is not a lost pool: a start is a failed start with the recovery's back-off, a block fails without a retry, and
the section is read once at start, so nothing heals until the backend restarts with it. An assignment of a type whose
effective grant holds `http.outbound` is refused with the same code before anything is written, and the reload of such a
type refuses before its old copy stops ([a move reports](#a-move-reports)); `PoolEgressAccess` answers both, so that the
question has one home. A configuration, repair or action flow whose scope open is refused answers `Retry` with the
refusal's text, on the road a flow that met no pool takes: the flow is not ended, it is not logged as an unhandled
exception and the audit does not record it as crashed. The pool host does not check the address it is sent and resolves
a proxy host name itself.

The client in the pool is a handler chain over the SOCKS5 proxy: a redirect is followed only by the safe redirect
handler and every hop is a new request that passes the same admission, and a host and port not yet admitted is asked,
HTTP/3 is never negotiated, and the pool logs each call. The proxy, the checks it makes and what the backend and the
pool each vouch for are described in [egress of a pooled plugin](security/network-egress.md#egress-of-a-pooled-plugin).

The backend answers four targets for it, each resolved among the bindings of the calling replica:

| Target | Answers | Faults |
|---|---|---|
| `host.egress.admit` | whether the binding's grant admits a host and port; a no is recorded as blocked egress | `facade_not_granted` for a binding without `http.outbound`, `argument_invalid` for a host that is not a name or an address literal and for a port outside 1 to 65535, `instance_unknown` |
| `host.tls.roots` | the operator's listed CA roots as PEM, to any binding whatever its grant, because they are public certificates | `instance_unknown` |
| `host.tls.rejected` | files a certificate rejection for the binding | `facade_not_granted`, `argument_invalid` for text beyond its bounds or holding a control character, a host that is not a name or an address literal, a port outside 1 to 65535, a host and port the grant does not admit, and policy errors outside the SSL policy error flags, `instance_unknown` |
| `host.tls.accepted` | files an acceptance, which can clear a rejection | `facade_not_granted`, `argument_invalid` for a host that is not a name or an address literal, a port outside 1 to 65535, and a host and port the grant does not admit, `instance_unknown` |

The pool asks `host.egress.admit` only to choose the exception: a refused host throws
`PluginEgressNotAllowedException` before any connection exists. The proxy enforces the grant itself.

### A pooled instance's handles and object storage

A pooled instance that holds `storage` gets an `IObjectStorageAccess` whose `IObjectStorage` has every member of the
SDK's interface. The pool performs no authorization here either: each `host.storage.*` call resolves the binding's own
storage facade on the backend, so the namespace stays the one of the plugin type. A type scope whose grant holds
`storage` gets the same facade.

Something a pooled binding has open in the backend and uses over several calls is a handle: an entry in `PooledHandles`,
keyed by the binding of either kind, not by the subject id, so a replaced binding is a different key and a call that
names a handle of another binding is refused `handle_unknown`. Three kinds of handle of the storage exist: a read of an
object, an upload and a key listing, and a WebRTC session of a camera plugin, with a [limit of its
own](#a-pooled-instances-webrtc-sessions). A binding holds at most 64 handles in all, of which at most 4 are uploads, and the one that would exceed a limit is
refused `limit_reached`, naming the resource `handles` or `uploads`. At most 48 WebRTC sessions of an instance are open
at a replica, which the viewer seats of the instance count ([the sessions](#a-pooled-instances-webrtc-sessions)). An
upload is capped on its own because it holds the storage gate's lease from its open until its end, and the lease is a
database connection inside a transaction for every backend. A lease that is held delays the drain of a storage
migration, so an upload is bounded twice more: the bindings of one pool replica hold at most 16 uploads together
(`MaxUploadsPerReplica`), and the seventeenth is refused `limit_reached` for the resource `replica-uploads` until one
ends by commit, close, idle timeout, lifetime or unbinding; and an upload lives at most 15 minutes from its open
(`UploadLifetime`), however steadily it is fed. A second call on a handle that another call is using is refused
`handle_busy`. The backend logs at Information the closing of a handle for idleness and, with a different message, its
closing at the lifetime, naming the subject of the binding (an instance id, or the subject id of a scope), the handle
and the limit. A replica's place of an upload returns when its disposal has ended, which is after its storage hold is
released.

A read, an upload or a listing that has not been in use for 2 minutes is closed, and the next call on it is
`handle_unknown`. The 2 minutes count the time between the plugin's calls to the host for that handle, from the end of
one call to the start of the next, and a call that is running is not idle. The pool makes one call per chunk of at most
256 KiB read or written (a slow upload sends smaller chunks) and one per 500 keys listed, so a reader that takes longer
than 2 minutes to consume one chunk, or a listing consumer longer than 2 minutes per page, finds its handle closed. An
upload sends what it has once a read returns 30 s or more after its last chunk, so a slow steady source is not closed
for idleness; a source whose single read blocks for longer than about 90 s can still be closed, because the pool checks
the interval only when a read returns.

Every handle of a binding is closed at once when the binding is unbound: when the instance is disposed, when a newer
binding replaces it, when the scope of a Type binding is closed or its open fails, and when the pool is lost, which the
backend observes when the replica's `Lost` token is signalled, after the grace of the session has ended; the backend
starts the disposal of each and does not wait for it. Closing a handle that a call is using aborts an upload at once,
unless its commit has started, and disposes any other resource when the call ends. A resource handed to the registry
belongs to it from that call on, including when the registry refuses it. A handle whose open call timed out before its
answer reached the pool is not known to the plugin and stays until the idle close.

A stream crosses the boundary as calls, not as a new kind of frame. An object is read in chunks of at most 256 KiB, one
`host.storage.read.next` call per chunk, so the reader sets the pace: the backend hands out the next chunk only when the
pool asks for it, because it already holds the whole object in memory. A write is answered when the storage has taken
the bytes: a chunk of an upload goes into a pipe that pauses its writer at 1 MiB, and the answer comes when the pipe has
accepted it, so a storage that reads slowly delays the plugin. The bytes of a chunk travel as base64url text, which
keeps a full chunk inside the frame limit after the escaping of the message. `PutBytesAsync` of up to one chunk is the
one `put` call, with no handle; above one chunk it is an upload, and `PutStreamAsync` always opens an upload. A read of
up to one chunk is answered by the one `read.open` call, with no handle. A key listing comes in pages of 500 keys. A
call that is cancelled or fails closes its handle, except a call that was refused `handle_busy`, which leaves the handle
to the call using it, and one refused `handle_unknown`, for which there is none.

A read loads the whole object into the backend's memory before it answers the first chunk
([known limitations](security/known-limitations.md#operational-limitations)). Opening a read has a budget of
2 minutes, after which the plugin gets a `TimeoutException`. An object too large for one in-memory buffer, about 2 GiB,
cannot be read.

An upload that ends before its last bytes were handed to the storage stores nothing. `write.open` opens the handle and
then starts the storage's put over the reading end of the pipe, so a refused open takes nothing from the storage;
`write.commit` ends the pipe and waits for the put, with a budget of 2 minutes, and answers its result or its failure.
An upload that is closed, idle for 2 minutes, open for 15 minutes, left open when its binding is unbound, or failed in a
chunk is aborted: the put's token is cancelled and the put is awaited, so the storage sees an aborted stream and keeps
no part of the object. The same holds when the plugin's call fails or is cancelled and when the pool is lost. Once the
commit has handed the end of the stream to the storage, a commit that is cancelled or runs out of its budget is
ambiguous, because a rename or a transaction commit that has begun cannot be cancelled: the object may or may not be
stored. Every backend stores a put only when its source has ended: the filesystem and database backends read to the end
of the stream before they store, and the S3 backend holds back the last byte of a put that carries a size hint (the SDK
would otherwise send the complete request as soon as it has read the hinted number of bytes) until the source has
reported its end, so a source that fails or is aborted after its last byte replaces nothing. On the S3 backend a source
that does not match a non-zero size hint fails a put that is not sensitive and stores nothing, while the filesystem and
database backends, and a sensitive put on any backend, store the source at its real length. An object over the storage's
cap fails at the open when its size hint already exceeds the cap, and otherwise at a chunk or at the commit, as
`argument_invalid`.

A storage failure keeps its exception type where that type is public: a migration in progress
and an unavailable backend travel as their own codes, `storage_migration_in_progress` and `storage_unavailable`, and
come back as `ObjectStorageMigrationInProgressException` and `ObjectStorageUnavailableException`. An `ArgumentException`
of the storage, such as an invalid key or an object over the cap, comes back as `ArgumentException`. Any other failure
of the storage backend comes back as a host call failure, an exception of a type the plugin cannot name. A reached limit
is `limit_reached` and comes back as `IOException` from a storage operation. A read stream of a pooled binding is
forward-only: it reports its length and cannot seek, and every read of it, the first failing one included, fails only
with `IOException` (the failure as its inner exception) or with the caller's cancellation. Its storage calls carry the
binding's owner and no lane, so a transfer does not hold back the binding's ordered calls; `Limits` is the exception, a
blocking, urgent call.

### A pooled instance's device state feeds

`IDeviceReadAccess.StateFeed` and `TypedStateFeed` of a pooled instance with `devices.read` take handlers. The pool
keeps one `PoolStateFeeds` per instance, the stub the host services create at the first use of either feed and dispose
with the instance, and the handlers and the queue in front of each of them live in it. `Subscribe` and `Unsubscribe`
make no call to the backend: a subscription is memory of the instance's own run, so a plugin subscribes at its own
start, as it always did, and an instance that is started again subscribes again, once. An instance holds as many
handlers as it subscribes. Host services that are not an instance's (`HostCallIdentity.ForInstance` is false), those of
a type scope, build no `PoolStateFeeds`: `Subscribe` of either feed throws `NotSupportedException` ("A state feed
belongs to a plugin instance.") without a call, `Unsubscribe` does nothing, and every other member of
`IDeviceReadAccess` works as for an instance.

**Which states reach an instance.** Every serving backend replica already applies the supervisor's observation of each
pool (`PooledProxies`), and derives from it the list of the instances that run, a list rebuilt with each observation, not
a copy of the pool's state. `PooledFeedForwarder` subscribes on each backend replica to the replica's own plain and typed
feeds (the typed feed through its canonical subscription, which carries the version of the source's state). For each
state the replica ingests, it sends the state to every running pooled instance whose type the backend's own grant gives
`devices.read` and a device type scope that admits the device, or whose own device it is, by the rule the feed of an
in-process plugin has, with `IPluginInstanceGrain.Feed`. The scope is read from the grant the backend holds
(`PooledFeedScopes`, resolved once per cluster generation, so a revoked grant ends the sending with the next generation
and no new observation); a type with no grant row, no `devices.read` or no installation gets nothing, and a stored
device type list that names no known type admits nothing. The instance publishes nothing about what it subscribed to,
and the pool drops a state that no subscription of the instance wants, so a handler subscribed at any time, in the
constructor or long after the start, receives the next state ingested after it subscribed, and nothing gives it a state
ingested before. The replica that ingests a state sends it, straight to the grain of each instance, wherever that
instance runs, and no replica relays the states of another.

**Delivery.** `Feed` is a one-way grain call: it carries the channel, the snapshot as JSON, the id of the sending
replica's process and a sequence number, and the replica does not wait for the pool's reply, so a handler that falls
behind never makes a replica wait. The call returns once the client has sent it, which is not a promise that the pool
took it. A replica sends nothing to a pool it has no connected client for, and a state that cannot be sent (the call is
refused) is dropped with a debug log; the instance gets the next state. The pool drops a state when the instance is not
live there (the grain answers nothing for an instance that is stopped or being created, so a handler subscribed in the
constructor misses the states published until the instance is live), when nothing subscribed to the channel, or when the
snapshot cannot be read. A call that reaches the grain of a stopped instance activates the grain and loads its stored
drain state before the grain drops the delivery; that cannot be avoided without moving the drain state out of the
grain's activation, so the replica sends only to instances the last observation lists as running, and an activation
that holds nothing is collected as an idle grain. A state sent between the restart of an instance and the backend's next
observation of it is dropped or delivered according to whether the new run has subscribed yet. A snapshot whose JSON is
over 1 MiB, one call, is not sent, and the replica logs a warning at most once a minute. The cost is one call per
ingested state change and running pooled instance whose grant admits the device, whether or not the instance
subscribed; the JSON is written once per state.

**Order.** Orleans does not order one-way calls, so the pool does, per channel. For the plain feed it holds, for each
device source, the sender and the sequence of the newest snapshot it accepted, and drops a snapshot of the same sender
whose sequence is not higher: the snapshots of a device that one replica sends reach a handler in the order the replica
sent them, and one that was overtaken is dropped, as a state a newer one replaced. The sequence counts per replica
process, and a new process is a new sender, so a restarted replica is never dropped for a number below its
predecessor's. Two replicas that both ingest the plain states of one device have no order between them: their snapshots
are delivered in the order they arrive. The typed feed carries the version of the source's state, which the database
assigns, and the pool drops a typed snapshot whose version is not higher than the newest it accepted for that source,
whichever replica sent it, so two writes that land on two replicas leave the newer last. The pool holds one entry per
device source and channel, and no more.

**The queue.** Each handler has a queue of its own in front of it, a bounded queue with its own consumer, the one an
in-process plugin's handler has. Its consumer delivers one snapshot at a time and waits for the plugin's handler to
finish, or for the deadline below, before it delivers the next, so each source's states arrive in order and a slow
handler holds back only its own subscription. The queue appends until 256 snapshots are queued. Once it is full, a
snapshot of a source that already has one queued overwrites that source's newest queued snapshot, and a snapshot of a
source with none queued displaces the oldest queued snapshot that a newer one of the same source supersedes, or is
appended beyond 256 when there is none. No snapshot of a new source is lost. A handler that falls behind therefore sees
a backlog of up to 256 snapshots and then only the newest of each source. The queue is bounded by the larger of 256 and
the number of distinct sources, and the pool logs a warning when it replaces a snapshot at most once a minute per
subscription.

A handler has 30 s per snapshot. When the deadline passes the token the handler received is cancelled, that update is
dropped, the pool logs a warning and the next one is delivered. The pool runs the handler on a thread of its own pool
and stops waiting at the deadline, so a handler that ignores its token may still be running when the next snapshot is
delivered: after a deadline a handler can run concurrently with itself. Unsubscribing a handler cancels the token of the
snapshot it is running and drops what is queued for it.

Reading `StateFeed` or `TypedStateFeed` after the instance's host services were disposed throws
`ObjectDisposedException` when nothing touched a feed before, and `Subscribe` after it always does; unsubscribing a
handler that was subscribed, in the plugin's own stop or dispose, is always fine. Disposing the host services of an
instance, which its stop, its reload and the loss of its pool all do, drops every queue and cancels the running handlers.

### What proves the device state feeds of a pooled instance

The pool side is proven with a real pool instance host that loads the fixture plugin, but no silo; the route from a
backend replica through the grain is proven with a real silo and real clients, over a stand-in for the pool's instance
runtime that keeps the real `PoolStateFeeds`. Neither test loads a plugin behind a silo, so what a plugin does with a
delivery is proven in the first and how a delivery gets to the pool in the second.

| Contract | Test |
|---|---|
| A handler gets the snapshot with every member, state and typed, one snapshot at a time, each device's snapshots in order, and loses only intermediate states when it falls behind | `PoolStateFeedsTests` |
| A handler that outlasts 30 s on the clock has its token cancelled and the next snapshot is delivered; one that ignores its token does not hold it back | `PoolStateFeedsTests` |
| A snapshot a sender's newer one overtook is dropped, another device and another sender are not held back | `PoolStateFeedsTests` |
| Unsubscribing cancels the running handler, a disposed instance takes no subscription, and a delivery nobody subscribed to or that cannot be read is dropped | `PoolStateFeedsTests` |
| A delivery reaches the handler of a plugin the real pool host loaded, an instance started again subscribes again, and a delivery for an unknown, silent or disposed instance is dropped | `PoolFeedIntakeTests` |
| A typed snapshot whose version is not newer than the newest accepted for its source is dropped whichever sender sent it, and one source does not hold back another | `PoolStateFeedsTests` |
| States from two backend replicas reach one handler one at a time, coalesced per device and in order, while the handler is held, and the replicas do not wait for it | `PooledFeedClusterTests` |
| Two replicas that send a device's states in turn, each send awaited to arrive before the next, are delivered in that order, which proves the pool does not reorder, not that Orleans keeps the order of calls in flight; a state ingested on one replica is delivered once | `PooledFeedClusterTests` |
| A subscription made after the start receives the next state with no new observation | `PooledFeedClusterTests` |
| A restarted instance subscribes again and gets the next state, and a state sent while it is stopped is dropped | `PooledFeedClusterTests` |
| A replica sends a state to the running instances whose type the backend's grant admits for the device, never to the others, sends nothing to a pool that is not connected, and numbers what it sends | `PooledFeedForwarderTests` |
| The scope comes from the backend's grant: devices read with a type list, with none, with a list that names no type, revoked with the next generation, and no grant | `PooledFeedScopesTests` |
| The running instances to send to follow the latest observation of each pool and go with a pool the replica no longer knows | `PooledProxiesTests` |
| The replica's real composition registers the forwarder as a hosted service, and a state published on its real device state feed reaches the grain of a running pooled instance | `PooledFeedForwarderCompositionTests` |
| A feed reaches the grain of its instance and is refused as an ended session when the pool is not connected | `GrainPoolCallerTests` |

### A pooled plugin holds its connection lease through the backend

A pooled instance gets `IPluginConnectionOwnership` without a permission. A type scope
gets none: its grant does not name the facade, and the lease and holder targets refuse its Type binding
`facade_not_granted`. The backend replica that runs the pool, its guardian, holds the real lease for the instance: a
mutex on the key `plugin-conn:<type>:<instance>:<resource>` held in the slot of that backend replica, so nothing in the
cluster tells the lease of a pooled instance from any other held slot. The pool's copy of a lease and the backend's
mutex are tied
together by deadlines, never by the heartbeat of the session.

`host.lease.acquire` makes the backend acquire through the binding's own ownership facade. It answers a lease id and the
mutex's remaining validity in whole milliseconds, rounded down. A resource a peer holds, a lease that is already lost
and a lease with no validity left answer no lease and release what was acquired. The backend keeps the leases in a table
keyed by the instance's binding, not its id, at most 256 per instance (`LeaseWireLimits.MaxLeasesPerInstance`). The next
acquire fails with the code `limit_reached` for the resource `leases`, which the plugin sees as an
`InvalidOperationException` that names the limit, and a check that lists more than 256 ids is `malformed_request`. An
acquire that returns after its instance was unbound is refused `instance_unknown` and its lease is released.

The pool keeps a local copy of each lease with its own deadline: the moment it sent the question the backend answered,
plus the validity in that answer, so the copy never outlasts the backend's mutex. `IsStillOwnedAsync` is a check against
that deadline and makes no call, and a read past the deadline loses the lease. While the instance holds a lease that is
not lost, the pool sends `host.lease.check` every 5 s (`PoolDeadlines.LeaseCheckInterval`) with a 5 s deadline
(`PoolDeadlines.LeaseCheck`) and the ids of those leases. A lease the answer lists gets a new deadline counted from the
moment the check was sent, and a lease it leaves out is lost. A failed check changes nothing, except `instance_unknown`,
which loses every lease. A pool that hears nothing from its backend loses each lease at its deadline, at most 27 s after
the backend's last renewal (`ClusterMutex:TimeToLive` minus the cluster safety margin), and at once when the session
ends. A lease's `Lost` token is cancelled on the thread pool and never inline on a frame handler or the check loop, so a
callback that blocks or throws holds nothing; `IsStillOwnedAsync` answers false from the moment the loss is known. The
three lease calls carry the instance as owner like its other host calls, and the check is a reserved call. Disposing a
lease cancels `Lost`, sends `host.lease.release` and waits for the answer. A failed release is swallowed, because the
backend releases a lease no check lists. A lost lease leaves the pool's table at once; disposing it later still sends
the release. The pool refuses an acquire with `InvalidOperationException` until the instance is published, because only
a published instance can be told that a lease is lost: a factory or constructor cannot take a lease, `StartAsync` can,
and so can a feed handler that runs once the instance is live. The slot marks the instance published in the same step
that makes it live, so no handler runs in between.

Whenever the backend's mutex for a lease fires `Lost`, the backend tells the pool with `plugin.lease.lost`, a reserved
call with a 2 s deadline (`PooledLeaseLimits.LossDeliveryDeadline`) that counts toward neither the 48 nor the 16 of the
instance and waits behind no urgent call. Leases of one instance that are lost within 50 ms
(`PooledLeaseLimits.LossBatchWindow`) of the first loss that opens the window travel in one notice, which lists them
all; the 2 s count from the end of that 50 ms window, once the notice enters the gate. The backend does not dispose the
lease: the pool releases it once the plugin has closed the connection. An answer, or the failure `instance_unknown`, is
an acknowledgement. Anything else, no answer within 2 s included, abandons the replica: the backend logs at Warning "The
pool did not acknowledge that a connection lease of the plugin instance <id> is lost; its replica is abandoned." and
`Abandon` logs at Error `Pool default replica <id> is abandoned: it did not acknowledge a lost connection lease`. The
session is ended and every instance in the pool restarts when the pool connects again. While the host is stopping, a
notice that is not acknowledged abandons nothing: the instances of the pool are being stopped together, so a notice can
wait past its deadline behind their lifecycle calls, and the lease is left to lapse at its time to live. An unbound
instance's leases are named in one notice. A notice that reaches the pool before the acquire answer carrying that lease
id makes the pool release the lease and answer no lease. A notice and the end of the session reach the leases of an
instance that is still ending, because its plugin code may still run. Once every lease of an instance was lost for good,
by the end of the session, the disposal of its host services or a check refused `instance_unknown`, a later acquire
answer yields no lease, and a check answer never revives a lease whose deadline passed.

The backend releases a pooled lease only when the pool cannot be acting on it:

- the pool released it;
- the pool acknowledged that it is lost;
- no check has listed it for `ClusterMutex:TimeToLive` (30 s), so the pool's own deadline has passed; the backend logs
  at Warning that the lease "was released because no check from its pool listed it";
- the grace of the pool's session has ended; the replica's `Lost` token is signalled then, and the host refuses to start
  unless the grace is longer than the validity `ClusterMutex` gives a holder ([the
  constraint](constraints.md#a-pooled-lease-is-released-only-when-its-pool-cannot-act-on-it)).

When an instance is unbound, whether it was stopped, restarted, deleted or lost with its pool, its leases leave the
table at once and the caller does not wait. When the replica's `Lost` token is already cancelled the leases are
disposed. When it is not, the pool is told as above and the leases are disposed after its acknowledgement, or, without
one, after the replica was abandoned and its `Lost` token is cancelled. A disposal that fails is logged at Error and
does not stop the others. While the host is stopping, a lease is not released on the paths that wait for the replica to
be lost or unpublished: it is left to lapse at its time to live, as after a crash, because at a host stop `Lost` is
signalled before the pool process is gone.

`SendDeviceCommandToHolderAsync` (typed and raw) and `TriggerResyncOnHolderAsync` run in the pool in this order. The
arguments are checked by the SDK's rules. Inside a forwarded call the member throws
`PluginHolderUnavailableException` with `AlreadyForwarded` and makes no host call. When the instance itself owns the
resource, the member runs the plugin's own method inside the pool without a round trip, and the plugin's exception comes
back unchanged. Otherwise the pool sends `host.holder.command`, `host.holder.typed-command` or `host.holder.resync` with
a 45 s deadline (`PoolLeaseLimits.HolderCallDeadline`), no lane and the instance as owner, and the backend calls the
same member of the instance's own facade, and the call goes on through the steps of [plugin calls go to the
connection-lease holder](cluster.md#plugin-calls-go-to-the-connection-lease-holder). A deadline that passes in the pool
is an unconfirmed call. The holder's failures cross the session as codes: `holder_unavailable` with the reason in the
data key `reason`, `holder_unconfirmed`, and `holder_failed` with the data key `reasonCode`. The pool rebuilds the SDK
exception with the resource id the plugin passed; a `holder_unavailable` whose reason is not a member of
`PluginHolderUnavailableReason` comes back as a failed host call.

The forwarded mark travels in the request. When the holder side of the backend runs a forwarded call on a pooled
instance, `plugin.input.resync` (`ResyncRequest`), `plugin.input.command` and `plugin.input.typed-command` carry
`Forwarded = true`, and the pool runs the plugin's method inside `PoolForwardedCall`, which marks the plugin's async
flow for the length of the call. A call that is not forwarded runs without
the mark. A pooled plugin that forwards again fails with `plugin_forwarded_again`, and one that throws an
`ArgumentException` with `plugin_argument_invalid`; the holder side answers them with the reason codes `forwarded-again`
and `invalid-argument`.

### A lost pool session ends its bindings

When the session with the pool process ends, whether it was lost or the replica was abandoned, every call into the replica fails at once, and the replica's `Lost` token is signalled after the grace (30 s with the default heartbeat) of [one session per pool](#one-session-per-pool-the-slot-and-the-grace). `PoolSessionLossCleanup` observes every published pool replica, also one published before it started, and waits for the loss of each; it then removes the bindings of the lost replica. Each binding of either kind is removed once, its `Ended` token is cancelled before its cleanups run, and the cleanups registered for an unbound binding run once for it, outside any lock and in registration order, with a cleanup that throws logged and not stopping the others. The loss of one pool leaves the bindings of another pool alone. The `Lost` callback only schedules the cleanup, because the session host awaits the callbacks before it frees the pool's slot. A scope is not restarted: a Type binding ends with its replica, and the code that opened it opens another when it needs one. The lease and OAuth refresh context cleanups do nothing for a Type binding.

The instances of a pooled type do not depend on this session. They run in the pool's cluster under its supervisor, which any replica reaches ([who drives the supervisor](#who-drives-the-supervisor)), and a lost session restarts none of them. An instance whose pool is not reachable from a replica reads Unknown with "pool unreachable" on that replica and does not count as running there.

The cleanup says who ended the session. When the backend ended it (a rotation or a deletion of a pool, or the backend's stop), it logs at Information "The session of pool {PoolId} was closed ({Reason}); the bindings it held ended ({Instances} of them for instances).", with the reason the backend kept when it closed the session, which `IExternalPoolSessions` hands out once for the replica's id. A session that was lost keeps the Warning "The session of pool {PoolId} was lost; the bindings it held ended ({Instances} of them for instances)." The service stops before the bindings are released by the host's shutdown and ends nothing once the host is stopping. It starts before any binding is made: hosted services start in order. A replica that was published and lost before the service started is not observed.

While the pool a pooled instance is assigned to has no published replica, the health this replica composes for the
instance is `Faulted` with the cause `Pool` and the text "The pool '{id}' that runs this plugin is not connected.",
whatever the plugin's own report or a failed workload says, unless the instance has a standing fault that does not carry
that pool ([a pool that is not connected](#a-pool-that-is-not-connected-raises-one-alert)); the text is followed by "
Its last session ended at {time}." when the pool was published since the process started and by " It has not connected
since the backend started." otherwise (the time comes from `IPoolPresence`, which the replica directory implements: the
time of the last publish while a replica is published, the time the last session ended after it, the time the directory
was created for a pool never published). A pool that has not connected since the process started is not reported until
`PooledPlugin.FirstDialWindow` has passed since the host started (`HostStartMoment`, the time of
`IHostApplicationLifetime.ApplicationStarted` read through the injected `TimeProvider`; before it no such pool is
reported, so the window between the start of the API and the first publish reads what the plugin's own report says
(`Unknown` while it has none)), because a pool that was running when the backend restarted dials again within the
longest redial interval of its host and a handshake; the directory's creation time is no origin, since the singleton can
be built long before the gateway accepts a dial. A pool that was published and lost is reported at once. A fault the
replica reports for the instance is listed in the system status's plugins box as an unhealthy instance with that cause,
not as a fault. The cause is composed only from the live report of the replica that answers: the report a replica
publishes to its peers carries a status and a text and no cause, so on a clustered host a peer composes the instance
from that report as for any other plugin. The other causes are `Plugin`, `Workload` and `Session`.

### The pool process reports why it ended in its exit code

The backend logs the exit code with the pool id when the process ends.

| Code | Meaning |
|---|---|
| 0 | The session was closed or the pool was asked to shut down |
| 1 | The pool failed with an unexpected error |
| 2 | An argument was given, or a connect setting was wrong or missing, or the host has no address to advertise for the silo |
| 4 | The session was lost (the socket broke, no whole frame arrived for three intervals or the protocol was violated), or the backend asked for a heartbeat interval out of range |
| 5 | The backend answered 401 to a call of the pool cluster's store: the token was revoked, rotated, or its pool was deleted |

Code 3 does not occur: a refused or failed handshake is retried until a session is accepted.

## The connection of a pool

Every pool is a pool process in a container of its own, the workload of a Reeve application, that connects to the
backend with a token ([the operator's guide](../operations/plugin-pools.md)). The workload provider runs and restarts
it; the session code neither launches, supervises nor kills it.
This section says what the connection is, from the route to the order of a stop; how an absent pool is reported is in [a
pool that is not connected raises one alert](#a-pool-that-is-not-connected-raises-one-alert). The session is a hello, an
acknowledgement and frames over a WebSocket, and runs through `PoolSessionHost`.

### The route and the order of its refusals

A pool connects to `/ws/pools/{pool id}` (`PoolGatewayRoute.Prefix` and the id; `PoolGatewayEndpoint`). The route is
anonymous and exempt from the concurrency limiter. The endpoint decides before the upgrade, then the handshake
decides after it, in this order:

| Step | The backend answers | The backend logs | The pool reads |
|---|---|---|---|
| The backend runs in safe mode (`SafeModeFenceMiddleware`, before the endpoint and the limiter) | 503, `replica_not_serving` | nothing | HTTP 503 |
| Not a WebSocket request | 400 | nothing | HTTP 400 |
| A pool id of another shape than a pool id | 404 | nothing | HTTP 404 |
| The host began to stop | 503 | nothing | HTTP 503 |
| The pool gateway's handshake limiter has no permit for the source | 429 | Warning each time the source passes its limit, none for the refusals that follow: the pool and the source | HTTP 429 |
| No bearer in the `Authorization` header | 401, "Missing pool gateway credential." | Warning: the pool | HTTP 401 |
| A token that does not parse, or whose hash matches no pool, whatever the route's pool id | 401, "Invalid pool gateway credential." | Warning: the pool | HTTP 401 |
| The token of another pool, at the route of a pool with a row | 401, the same text | Warning: the pool and the pool the token belongs to | HTTP 401 |
| The upgrade is accepted and no hello arrives within `PoolHandshake.Timeout` (10 s), or the first frame is not a hello | the handshake ends with `handshake_timeout` and no acknowledgement, or the acknowledgement refuses with `hello_expected` | Warning: the pool and the code | a failed handshake, or the refusal's code |
| The pool closes the connection before its hello, or the acknowledgement cannot be written | the handshake ends with `handshake_closed` and no acknowledgement | Warning: the pool and the code | a closed connection |
| The hello names another build | the acknowledgement refuses with `build_mismatch` | Warning: the pool, the code, the pool's build (control, line and paragraph separator and format characters removed, cut to 128 characters) and the backend's build | the code and both builds |
| The host began to stop after the upgrade, or while the handshake waited for the hello or for the host slot | `backend_stopping`; the stop signal ends the wait at once and the refusal is written before the connection closes, after the release of a host slot the dial had asked for. A dial that was already admitted gets no refusal: the stop cuts its acknowledgement and the connection closes, and the pool reads `handshake_closed` | nothing | the code, or a closed connection |
| The hello names another pool than the route, or the pool was closed after the close stamp the gateway took, or a rotation or a deletion closed it while its host slot was being asked for | `pool_unexpected` | Warning: the pool and the code | the code |
| The replica id the hello names belongs to a replica published now or to a slot the backend holds, one in its grace or one still in its handshake | `replica_unexpected` | Warning: the pool and the code | the code |
| The pool's slot is taken, also during the grace below, and also while another dial of the pool is asking for its host slot | `pool_already_connected` | Warning: the pool and the code | the code |
| The pool's host slot ([below](#one-session-per-pool-the-slot-and-the-grace)) is held by another process or backend, including the backend that hosted the same process until the end of its grace, or by this backend's previous session of the pool, which a new process of the pool meets between the end of that session's grace and the release of its slot (the same process is refused `replica_unexpected` then) | `pool_hosted_elsewhere` | Warning: the pool and the code | the code; the pool dials again |
| The backend stopped serving while its host slot was being asked for (the gateway is not served before the replica serves or while it drains, so only a phase change during the question reaches this) | `backend_not_serving` | Warning: the pool and the code | the code |
| The question for the host slot returned no answer, an error, or nothing within 5 s (`PoolDeadlines.HostSlotAcquire`) | the backend releases the slot by its id first, under 3 s (`PoolDeadlines.HostSlotRelease`), and then refuses with `host_slot_unknown` | Warning: the pool and the code, and a Warning for the failed question or release | the code |
| None of the above | the acknowledgement admits, with the heartbeat of `Plugins:Pools:HeartbeatSeconds` (5 s by default) | Information: the pool and the replica id | the session starts |

The log of a refusal never carries a token and the gateway's answer never says which of the two token refusals it was.
The four refusals before the limiter (safe mode, a request that is not a WebSocket, a pool id that is not one and a host
that began to stop) log nothing: anyone can reach them without a bound, so a line each would let an anonymous caller
fill the log, the workload gateway logs none of its own, a stopping backend says so itself, and the pool's own log
carries the status of every failed dial. A request without a bearer is bounded by the limiter, and is what a proxy that
drops the `Authorization` header produces. The limiter is a second `WorkloadHandshakeRateLimiter` with a window table of
its own and the two limits of `Workloads:Gateway`; an accepted handshake refunds its permit. The gateway takes the
pool's close stamp before it reads the token's hash, and hands it to `AcceptAsync` with the hash it matched, which
refuses the hello when the stamp has moved since ([the token](#the-token)).

### The token

A token is `rpt_` and the Base64Url of 32 random bytes (`PoolTokens`). Only its lowercase hex SHA-256 is stored, in
`plugin_pools.token_hash`, and the gateway finds a pool by equality of that hash, as the workload token is found:
there is no unique index and no prefix column, because two pools cannot share the hash of 32 random bytes and the
table holds a handful of rows. The token travels in the `Authorization: Bearer` header of the upgrade and the hello
carries none. Beside the hash the row keeps a copy of the token protected with Data Protection
(`plugin_pools.protected_token`, purpose `Reeve.PluginPools.Token.v1`, `PoolTokenProtector`), from which the workload
credential port hands the token to the pool's workload as its provisioned credential `pool-token`, the variable
`REEVE_POOL_TOKEN`. No answer holds a token. A copy the key ring cannot read any longer refuses the credential with a
text that says to give the pool a new token in Settings > Plugins > Pools. A row without an application, from an
installation older than pools as applications, has no copy and cannot connect. No token and no hash of one is written
to a log, an exception, an audit entry, a trace or a metric tag, and the class that carries a generated token does not
print it.

Every pool has a row, the pool `default` included, and the gateway admits a session only by the hash of its token in
`plugin_pools`: it reads no token from the backend's configuration, and a token dialled at the route of another pool is
refused as a token that matches no pool. A pool's token is changed by a rotation only.

A rotation replaces the hash and a deletion removes the row; each commits and then closes the pool's session on the
replica that served the request (`IExternalPoolSessions.CloseAsync`). The commit comes first: the gateway takes the close stamp before it reads the
hash, and a close advances the stamp, so a dial that read the old hash either took its stamp before the close and is
refused at its hello, or took it after the commit and found the old hash gone. Closing first would let a dial take its
stamp after the close, read the old hash and go live under a revoked token. `CloseAsync` keeps its reason ("its token
was rotated", "the pool was deleted") for the live replica's id, sends the live replica `pool.shutdown` with that reason
under `ExternalPoolSessions.ShutdownBound` (5 s), the one sender a stop uses too, and then ends the session; the walk
that restarts the pool's instances takes the reason once ([a lost pool restarts its
instances](#a-lost-pool-restarts-its-instances)). The pool logs "The backend asked the pool {PoolId} to shut down:
{Reason}. The pool ends with exit code 0." (the reason cut to 200 printable characters) and exits with 0, and the
container's restart policy starts a fresh process, which dials with the token it holds, is refused with 401 and retries
until its container is given the new token or is stopped. A close that lands after the handshake was accepted and before
the replica is published finds no live replica and sends no request, so the pool then ends with exit code 4.

Every replica, the one that served the request included, also ends a session whose pool row is gone or whose hash is
no longer the one the session was admitted with. The `plugin_pool` reconciler runs
`IExternalPoolSessions.CloseRevokedAsync` as its deferred step with the hashes of the generation it built, and a pass
that a newer generation superseded does nothing. Each session keeps the hash its dial matched, and the pass compares
against that hash and not against a previous generation, so a pass that changed nothing for a pool closes nothing. A
session is compared whatever its pool is, so a rotation or a deletion closes the session of the pool `default` too, and a
slot in its grace is left alone, as `CloseAsync` leaves it. A session that is admitted and not yet live is closed too and its replica is never published.
The reasons are those of the request ("its token was rotated" for another hash, "the pool was deleted" for no row),
the close stamp advances for each pool closed, and the shutdown is sent under `ShutdownBound` after the slots were
picked, with no lock held.

The stamp does not cover a dial on a replica that did not serve the request: nothing advances its stamp when the
commit lands, so a dial that read the old hash before the commit could be admitted after the pass found no slot. The
gateway therefore reads the pool's row again, with the request's context, after the handshake was accepted and the
permit was refunded and before the replica is published. A row that is gone or a hash that differs from the one the
dial matched closes the session with the matching reason and never publishes it; the pool receives no shutdown and
ends with exit code 4, and the reason is in the backend's log. A commit before that read is seen by it, and a commit
after it is followed by a pass that finds the slot and its hash. A read that fails closes the session and frees the
slot, and is logged without the hash. The pool `default` is not read again.

### One session per pool, the slot and the grace

`ExternalPoolSessions` runs one session per pool, and two slots take part. The pool's slot in memory (called the slot
below) keeps two dials of one pool apart on this backend. The pool's host slot is the cluster library's held slot
`plugin-pool-host:{poolId}`, limit one, held under an id made of this backend's replica id (`IReplicaIdentity`, the `REPLICA_ID` the cluster library also
uses) and the pool process's replica id, which the process keeps across its dials. Another backend asking for the same
process therefore gets a different id and the answer full for as long as the first backend holds its slot, its grace
included; the pool's session stays on one backend of the fleet. A restart of this backend rejoins under a new epoch,
which ends its earlier slots, so the new admission gets a new grant. Every backend takes the host slot, a single
one included.

Its `admit` is asynchronous (`PoolHandshake.AcceptAsync` has an overload whose `admit` is awaited; the synchronous one
delegates to it). It reserves the slot under a lock with the four checks (the stop, the pool and the close stamp, the
replica id, a taken slot), leaves the lock, asks for the host slot, and takes the lock again to re-check the stop and
the close reason before it marks the dial admitted. A reserved dial is not admitted: while it asks, a second dial of the
pool is refused `pool_already_connected` and makes no call to the library, and a stop or a close ends the question and
is answered `backend_stopping` or `pool_unexpected`, as a dial that was never admitted. The answers:

| The library answers | The backend |
|---|---|
| a grant | admits; the slot's time to live is the grace plus `ClusterMutex:RenewInterval` plus `Cluster:SafetyMargin`, so it always outlasts the grace |
| the slot is full | refuses `pool_hosted_elsewhere`; nothing was granted, so nothing is released. The same process dialing another backend gets this answer until the first host's grace has ended and its slot is released, and is admitted on a dial after that. A new process of the pool that dials this backend after the previous session's grace ended and before the release of its host slot gets the same answer and dials again; a redial of the same process in that window is refused `replica_unexpected`, because the previous session still holds its replica id until the release |
| not serving | refuses `backend_not_serving`; nothing is released |
| unknown, an exception, or no answer within `PoolDeadlines.HostSlotAcquire` (5 s) | releases the slot by its id, bounded by `PoolDeadlines.HostSlotRelease` (3 s) with a Warning when that fails (the slot then ends at its time to live), and only then refuses `host_slot_unknown`; the release comes first because the process keeps its id and may be admitted by another backend the moment it is refused. The two bounds fit inside the pool's 10 s wait for the acknowledgement |

A dial is never admitted without a grant. A grant that arrives after the dial was cancelled, stopped or closed is
released by its token. One renewal loop per slot starts at the admission and renews the host slot every
`ClusterMutex:RenewInterval` while the session is live and while it is in its grace. A renewal answered `Renewed` does
nothing; one answered unknown or ended by an error keeps the session, logs one Warning for the outage and one Information
line when the renewals answer again; one answered `Ended` or not serving closes the session with the reason "this
backend no longer holds the pool's host slot" and stops the loop, and in the grace it stops the loop only. A lost slot is
not asked for again: a fence aborts the pool's connection, which ends the session, so a slot ended under a live session
means a renewal that failed for longer than the time to live. The connection lease of a pooled instance stays the exclusivity in that
window. While PostgreSQL does not answer, a session that is admitted stays and no pool is admitted.

Every path that reserved a slot ends in one place that frees it, at most once: it stops the renewal loop and waits for it,
releases the host slot (by the token a grant gave, or by the id when a question was cancelled or unanswered, and not at
all after a full or not-serving answer), and only then removes the slot and completes the session's end, so
`StopAsync` waits for the release. A handshake that ends without an accepted session frees the slot, also when the
callback that runs after the acknowledgement throws. `CloseAsync` ends the pool's session at the backend's
request, whether it is in its handshake, asking for its host slot or live, and answers whether there was one.

When a session ends the replica is unpublished at once, so no lookup finds it and no call reaches it, and its `Lost`
token is cancelled only after the grace: the pool's liveness timeout (the heartbeat, `Plugins:Pools:HeartbeatSeconds`
and 5 s by default, times `PoolLiveness.Multiple`, 3) plus `PoolDeadlines.SessionEndExit` (15 s), which is 30 s with the
default heartbeat. `PluginPoolsOptions.SessionGrace()` is the one place that computes it, and `ExternalPoolSessions`
reads it once, when it is built. The same heartbeat is the interval of every session the backend runs with a pool. The
slot and the host slot are held through the grace and freed after `Lost`. The grace is there because the backend cannot
kill the pool: it may see the session end up to one liveness timeout before the pool does, and the pool then exits
within its bound ([a lost session ends the process](#a-lost-session-ends-the-process)), so after the grace its copies of
the instances are gone, and only then are the leases and bindings of the replica released and its instances started
elsewhere. `Lost` always waits the grace: the pool acknowledges `pool.shutdown` before it stops
its plugins, so an acknowledgement says nothing about the copies. After a rotation or a deletion the instances and
leases of the pool are freed one grace later than they could be. A pool frozen for longer than the grace, such as a
paused container, can run its old copies for a moment after `Lost`; their calls to the backend fail because the session
is gone ([known limitations](security/known-limitations.md#a-pool-frozen-for-longer-than-the-grace-runs-old-copies)).

A session that ended without the backend's request and without the host's stop counts
`reeve_pool_restarts_total{pool_id}` and logs one Warning; a session the backend ended logs an Information line, and the
walk that restarts the instances of the pool says who ended the session ([a lost pool restarts its
instances](#a-lost-pool-restarts-its-instances)). The counter counts a session lost, and the
shipped rule `PluginPoolRestarting` fires for a pool that keeps losing its session.

### The order at a backend stop

Every pool follows this order: its session is closed from `ApplicationStopping`. On `ApplicationStopping`
`ExternalPoolSessions` admits no hello, sends `pool.shutdown` to every pool whose session is live (one call each,
bounded by `ExternalPoolSessions.ShutdownBound`, 5 s) and ends every session whether or not the pool answered, which
unpublishes the replica; it counts no restart and logs at Information. The pool stops its own copies when its session
ends. The instances are stopped after, by `PluginHostedService`, and a stop of an instance whose session has ended is an
ordinary stop. `ExternalPoolSessions.StopAsync` runs after the stop of the instances: hosted services stop in the
reverse of their registration, and `ExternalPoolSessions` is registered before `PluginHostedService`, so it stops after
`PoolSessionLossCleanup` and `PluginHostedService`. It cancels every grace and so every `Lost` before
it returns, and it returns after the release of every host slot, each bounded by 3 s. The library's hosted services have
stopped by then; a release that fails is a Warning and the slot ends at its time to live, which another backend meets as
`pool_hosted_elsewhere` until then.

The session ends before the instances stop. Kestrel waits for
open requests before any hosted service stops, and a WebSocket must end on `ApplicationStopping` ([a request that stays
open ends when the host stops](constraints.md#a-request-that-stays-open-ends-when-the-host-stops)), so the socket cannot
outlive the stop of the instances. A plugin of a pool therefore gets its stop from the pool's teardown (a
budget of 5 s shared by all its instances) instead of from the backend's stop of each instance, and its last state
writes after the session's end are lost, as at any lost session.

### What the pool host does at start

Started with no argument and with `REEVE_POOL_ID` set, `Reeve.PluginHost` dials its backend. It inherits no handle,
takes the working directory of its image and the environment of its container, and reads its settings once at start.
The names of the variables live in one class, `PoolConnectSettings`. Started with an argument, or with no argument and
without `REEVE_POOL_ID`, it says that no argument is taken and that `REEVE_POOL_ID`, `REEVE_POOL_URL`,
`REEVE_POOL_FILES_DIR`, `REEVE_POOL_SILO_PORT`, `REEVE_POOL_GATEWAY_PORT` and a token make it dial the backend as that
pool, and exits with 2, the code the image build's check relies on. Every log line starts with a UTC time. The pool application sets `REEVE_POOL_ID`,
`REEVE_POOL_URL`, `REEVE_POOL_TOKEN`, `REEVE_POOL_FILES_DIR`, `REEVE_POOL_SILO_PORT` and `REEVE_POOL_GATEWAY_PORT` on the pool's workload ([settings of the
pool](../operations/plugin-pools.md#settings-of-the-pool)); the file forms below are read by the program and set by no
workload Reeve deploys.

| Variable | Meaning |
|---|---|
| `REEVE_POOL_ID` | The id of the pool: a DNS label, 1 to 63 characters of lowercase letters, digits and hyphens, beginning and ending with a letter or digit; `default` is an id like any other |
| `REEVE_POOL_URL` | The absolute URL of the backend, with the scheme `ws`, `wss`, `http` or `https`; the last two are dialled as `ws` and `wss`, below the URL's own path |
| `REEVE_POOL_TOKEN` | The pool's token |
| `REEVE_POOL_TOKEN_FILE` | A file that holds the token; it is read once and one trailing newline is stripped |
| `REEVE_POOL_FILES_DIR` | An absolute path below which the pool keeps the plugin files it fetches (below) |
| `REEVE_POOL_SILO_PORT` | The TCP port of the pool's Orleans silo, between the replicas of the pool ([the pool's silo](#the-pools-silo)) |
| `REEVE_POOL_GATEWAY_PORT` | The TCP port of the silo's gateway, which the backend's clients of the pool dial |
| `REEVE_POOL_ADVERTISED_ADDRESS` | Optional, an IP address: what the silo advertises in place of the container's address |
| `REEVE_POOL_ADVERTISED_SILO_PORT`, `REEVE_POOL_ADVERTISED_GATEWAY_PORT` | Optional, with the advertised address only: the ports advertised, each defaulting to its listen port |
| `REEVE_POOL_READY_FILE` | Optional, an absolute path: the file the pool writes while it holds an accepted session and its silo is active |

Exactly one of the two token variables is set, and a token has only visible ASCII characters. A
`REEVE_POOL_FILES_DIR` that is not set, or is not an absolute path, is a setting that is wrong. A setting that is wrong
or missing ends the process with exit code 2 and a text on standard error that names the variable and never a value
of the token; the settings object does not print the token. A missing or empty token file is the same error: the pool
host does not wait for a secret that is not mounted yet, and the workload provider starts it again. The two
homes of the shape of a pool id, `PluginPool.HasShape` for the backend and `PoolConnectSettings` for the pool host,
which may not reference the domain, are kept equal by a test.

The pool host mints one replica id when it starts and keeps it. It opens a WebSocket to the URL followed by
`/ws/pools/{pool id}` with the header `Authorization: Bearer {token}`, wraps the socket with `WebSocketStream.Create`
(binary messages, the close timeout `PoolDeadlines.SocketClose`, 2 s) and runs the hello, acknowledgement and session
over that stream: the frame codec reads across message boundaries and beside a write, so it needs no adapter. The
backend wraps its side the same way. Until a session was accepted every failure is retried after a delay from
`ReconnectBackoff` (full jitter, base 500 ms, cap 30 s): the backend is not listening, an HTTP answer that is not the
upgrade (401, 404, 409, 429, 503), a refused handshake (`build_mismatch`, `pool_already_connected`) and a failed one.
The dial has the deadline `PoolHandshake.Timeout` (10 s): a dial that is not answered within it, at the connection or at
the upgrade, is a failed attempt too. Each attempt logs one Warning with the reason and the delay, never an Error and
never the token, and the pool's log is where the status of a failed dial is read. A reason names what failed: the HTTP
status of the upgrade, a host name of `REEVE_POOL_URL` that could not be resolved, or the refusal of the handshake. The
reason of a `build_mismatch` names this pool's build and the backend's, and the backend's Warning for the refused
session names both builds too. A build read from the other side, the pool's from the hello and the backend's from the
acknowledgement, is logged with its control, line and paragraph separator and format characters removed and cut to 128
characters, by one function both ends share. When the backend accepted the handshake the pool logs one Information line
with the pool id, the replica id and the backend's build, before the session runs. A stop signal while it dials, waits
or runs ends the process with 0 after one Information line that says so, which is not the line of a shutdown the backend
requested. After a session was accepted and ended, the process exits and does not dial again: the container's restart
policy starts a fresh process, which mints a fresh replica id.

| Exit code | Meaning |
|---|---|
| 0 | A stop signal, or a shutdown the backend requested: a rotation, a deletion or the backend's own stop (the pool logs one Information line for either, and for a requested shutdown it names the reason) |
| 1 | The pool failed with an unexpected error |
| 2 | A setting is wrong or missing, or the host has no address to advertise for the silo |
| 4 | A session that was accepted ended otherwise (the socket closed or broke, no whole frame arrived for three intervals, a protocol error, or a close of the session that sent no shutdown request), or the backend asked for a heartbeat interval out of range |
| 5 | The backend answered 401 to a call of the pool cluster's store: the token was revoked, rotated, or its pool was deleted ([the pool cluster's store](#the-pool-clusters-store-and-certificates)) |

Code 3 does not occur: a refused handshake is retried. Only the container's runtime reads the codes, so its restart
policy must restart the container on every code, 0 included. The teardown after a session is bounded by
`PoolDeadlines.SessionEndExit` (15 s), armed through `PoolExitBound` when the session ends and disposed as the last
statement of `Program`, so a plugin member that never returns does not keep the container from restarting; the
`ProcessExit` handler of a plugin is not covered ([a lost session
ends the process](#a-lost-session-ends-the-process);
[the known limitation](security/known-limitations.md#a-plugins-own-processexit-handler-is-not-covered-by-the-exit-bound)
says what an operator does about a process that stays).

### The pool cluster's store and certificates

A pool's Orleans silos keep their membership table and their grain state through the backend, never in a database of
their own: a pool holds no database credentials. The WebSocket session described above still carries everything else
a pool does, and plugin calls travel only over it. This section describes the store and the certificates.

**The endpoints.** All are `POST` under `/api/pool-cluster/` (`PoolClusterRoutes`), so the proxies that already forward
`/api/` carry them. The routes are anonymous to the session and authenticated by the pool token in the
`Authorization: Bearer` header, the token the pool presents at `/ws/pools/{pool id}`; `PoolTokenOwners` is the one
lookup both use. A missing, malformed, unknown or revoked token, and the token of a deleted pool, answer 401. The
attempts of a source address that do not authenticate are counted by `PoolHandshakeRateLimiter`, the limiter of the
pool handshake, and an attempt past its limit answers 429; an authenticated call gives its attempt back. A request that
cannot be parsed (a body that is not the expected JSON, a silo address that is not one, an ETag that is not a version
number, a grain id that is not one) answers 400.

| Group | Routes | Backed by |
|---|---|---|
| Membership | `membership/initialize`, `read-row`, `read-all`, `insert`, `update`, `i-am-alive`, `cleanup` | Orleans' `AdoNetClusteringTable` on the Orleans database |
| Grain state | `storage/read`, `write`, `clear` | Orleans' `AdoNetGrainStorage` on the Orleans database; the state is opaque bytes plus an ETag, and a stale ETag answers 409 |
| Certificate | `certificate` | The pool certificate authority |

`initialize` runs Orleans' own initialisation for the pool's table every time, which is idempotent and creates the
version row again when it is missing. `i-am-alive` carries the silo address and its time only, the two fields Orleans
fills in the entry it hands the table for it. There is no route that deletes a cluster: only the backend, when it deletes a pool,
removes the rows of its cluster.

**The scope is the token's and nothing else.** The pool id comes from the token. No request carries a cluster id, a
service id or a pool id, and a field a request adds is ignored. `PoolClusterStores` builds one membership table and one
grain storage per pool id, both with `pool:{pool id}` as `ClusterId` and `ServiceId`: Orleans' membership statements
filter by the cluster id and its storage statements by the service id, and the prefix means a pool id can never equal
the id of another Orleans service in the same database. A request cannot name another pool's rows or state, because the
only value that selects them is not in the request.

**The membership wire** is the records of `MembershipWire` serialized by the source-generated `PoolClusterJson`: a
`MembershipEntry`, a `TableVersion` and a `MembershipTableData` map to plain strings, numbers and UTC times and back
without loss.

**The pool side.** `HttpMembershipTable` (an `IMembershipTable`) and `HttpGrainStorage` (an `IGrainStorage`) in
`Reeve.PluginHost` call the endpoints through `PoolBackendClient`, which sends the token to the backend base URL the
pool already uses (`REEVE_POOL_URL` with the scheme `http` or `https`). `HttpMembershipTable.DeleteMembershipTableEntries`
throws `NotSupportedException`. A 401 from any call ends the process with exit code 5, through an exit seam the process
supplies. A 400 is an exception that says the request was malformed and that a retry cannot succeed. Every other
failure is an exception, which Orleans retries.

**The certificate authority.** The backend keeps one authority, an ECDSA P-256 CA valid for ten years. Its PKCS#12 is
stored protected by the purpose `Reeve.PluginPools.CertificateAuthority.v1` in `integration.integration_settings`
(`poolCluster` / `ca`) and is created at the first use, under a transaction-scoped advisory lock
(`reeve.pool-cluster.ca`), so replicas that start together create it once. `IPoolCertificateAuthority` issues leaves
that serve both ends of a connection (client and server authentication, never a CA): `IssueForPoolAsync` with the
subject `pool:{pool id}` and a SAN URI `reeve:pool-token:{fingerprint}`, and `IssueBackendClientAsync` with the subject
`backend`. The fingerprint is the first 16 hex characters of the SHA-256 of the pool's token (`PoolTokenFingerprint`),
which the backend derives from the hash it stores and a pool from its own token. A leaf is valid for a year and never
past the authority's end; an expired authority refuses to issue and says to delete the `poolCluster` / `ca` setting and
restart. There is no renewal: a pool process that runs longer than a year has to be restarted.

`certificate` returns the pool's own leaf, as PKCS#12 without a password with its private key, and the authority's public
certificate; every fetch issues a new leaf, and the leaves of one token are interchangeable. `PoolCertificateValidator`
decides what a TLS peer may be. On a silo it accepts `pool:{its own pool id}` carrying its own token's fingerprint, or
`backend`; on the backend's client of a pool it accepts `pool:{that pool id}` carrying the pool row's current
fingerprint. In both cases the certificate must chain to the authority, be inside its validity, and allow client and
server authentication without being a CA. A leaf issued for an earlier token is refused as `StaleToken`, so a rotated
token ends the use of the certificates fetched under the old one.

### The pool's silo

The pool process runs one Orleans silo next to its session (`PoolProcess` starts both). The silo hosts the grains of
[the envelope transport](#the-envelope-transport); the session carries every plugin call. The backend reaches the silo through [its pool clients](#the-backends-pool-clients). The silo's cluster is the pool's: `ClusterId` and `ServiceId` are
`PoolClusterIds.ClusterIdOf(pool id)`, the id the backend's store uses ([the
store](#the-pool-clusters-store-and-certificates)).

**Ports and address.** The silo port and the gateway port are the variables `REEVE_POOL_SILO_PORT` and
`REEVE_POOL_GATEWAY_PORT`, required like the other connect settings: a missing, non-numeric or out-of-range value, or
the same port twice, ends the process with exit code 2 and a text that names the variable. The silo listens on every
interface. It advertises the container's address, the first IPv4 address of the host that is neither loopback nor
link-local (169.254.0.0/16), with the listen ports. `REEVE_POOL_ADVERTISED_ADDRESS` replaces the address by an IP
address written in full, which must read back unchanged (a host name, `1`, `10.1` and a wildcard are refused), and with
it `REEVE_POOL_ADVERTISED_SILO_PORT` and `REEVE_POOL_ADVERTISED_GATEWAY_PORT` replace the ports, each defaulting to its
listen port; the two port variables without the address are refused. The choice is `PoolAdvertisement.Choose`, a pure
function of the settings and the host's addresses. A host with no usable address and no override is a configuration
fact: the process says so once on its standard error, with the variable to set, and ends with exit code 2 instead of
retrying. Whether the replicas of a pool and the backend can reach what the silo advertises is the operator's job: Reeve
checks nothing in advance, and a silo that cannot be reached shows as a failed connect of the backend's client.

**Certificates.** At every start of the silo the pool fetches its certificate (`PoolCertificateFetch`) and both ports
require TLS with a client certificate. The silo disposes the certificate when it stops. The gateway port accepts
`PoolCertificateValidator.ForSilo`: `pool:{its own id}` with the current token fingerprint, or `backend`. The silo port,
which carries the traffic between the replicas of the pool, accepts only `pool:{its own id}` with the current
fingerprint and never `backend`; the silo's own connections to its peers validate the remote the same way. The two ports
are configured apart through `SiloConnectionOptions` (gateway inbound, silo inbound, silo outbound). A refused
certificate logs one Warning that names the port, the reason and the subject.

**Storage.** Membership is `HttpMembershipTable` and the default grain storage is `HttpGrainStorage`, both through one
`PoolBackendClient` whose `HttpClient` times out after 15 s: a call the backend does not answer in that time is a
failure Orleans retries, and it stays well under the 100 s default, which would hold a silo's start and its membership
updates for more than a minute and a half. There are no reminders. The pool's build string is the one entry of the silo
metadata, under `PoolSiloMetadata.BuildKey`, and of the silo's name, which Orleans writes into the silo's membership row:
`PoolSiloName.Of(build)` is `reeve-pool/`, the build and `/` with five random hex digits, so that no two silo
names are equal. A build longer than 100 characters is refused: the silo does not start and says to build the image with a
shorter version. The metadata is visible only to silos, so the name is what a backend client reads. The silo's host installs no console lifetime, so it prints no prompt and
registers no signal handler: the process owns its signals.

**Start, failure and readiness.** `PoolSiloSupervisor` starts the silo and, when it cannot start or ends on its own,
logs one Warning with the reason and starts it again after a `ReconnectBackoff` delay. A backend that is down at start
therefore never ends the process, and the session keeps dialling on its own. A silo that the cluster declares dead does
not take the process with it: the silo's `IFatalErrorHandler` (`PoolSiloFatalErrorHandler`) replaces Orleans' own, which
would call `Environment.FailFast`. It logs one Warning that names the context and the reason and completes the silo's
end signal, and the supervisor then disposes that silo and starts a new one. The ready file is written while the session
is accepted and the silo is active, and removed as soon as either ends. Orleans logs at Warning and above; the pool's
own lines stay at Information.

**A revoked token.** The 401 of any call of the silo, a graceful stop's last membership update included, goes to
`PoolRevocation`. On the first one it logs one Error (the backend refused the token and the pool ends with exit code 5),
arms `PoolExitBound` with exit code 5, requests the cancellation of the process's run without running its callbacks on
the calling thread, and remembers the code. Once the session and the silo have stopped, `PoolProcess` reads the
remembered code again, so a 401 during the silo's own stop counts, and ends with 5 whatever the session's result. It
logs the final exit code once, after everything has stopped; the line of a stop signal states no code. `PoolExitBound`
ends the process after `PoolDeadlines.SessionEndExit` if the teardown hangs. No Orleans call exits the process itself: a
revoked token goes through the bound, and a fatal error of the silo goes through its handler.

### The backend's pool clients

Every backend replica that serves holds one Orleans `IClusterClient` per pool, each in a small host of its own
(`OrleansPoolClient`, built by `OrleansPoolClientFactory`). `IPoolClients.For(pool id)` is the lookup that later code
uses to get a grain reference. It answers a closed `PoolClientResult`: `Connected(client)`, `NotConnected(reason)`,
`BuildMismatch(expected, actual)` or `Unknown` (no pool of that id is live on this replica).

**Which clients exist.** The set follows the `plugin_pool` state, which every replica reads
([pools and the assignment of a type](#pools-and-the-assignment-of-a-type)). The deferred step of
`PluginPoolStateReconciler` only wakes `PoolClientSupervisor` (`IPoolClientIntake.Offer`), because deferred steps run
unordered; on every pass the supervisor reads the state itself from `IClusterGenerations.Current`. It decides what is
wanted in `PoolClientDemand`: a client per pool, with the fingerprint of the pool row's current token hash, only while
the replica's phase is `Serving` and safe mode is off. A replica that is starting, fenced, draining or in safe mode
wants none, and an install without pools holds none. The supervisor applies the demand again at every change of phase,
at every wake-up and every 30 seconds, which retries a client that could not be created. `PoolClientPlan` turns the
wanted and the held pools into steps: `Remove` for a pool that is gone, and `Create` for a pool with no usable client,
a client of another fingerprint, or a client whose certificate ends within 30 days and before the authority does. A client whose start ended stays as it is, with its fault, until a rotation, a change of phase or a restart. A certificate that already ends with the authority is not renewed, and the replica logs one Warning per client that the authority ends and how to issue a new one.
`PoolClients` runs them one at a time, and `Create` over a held client builds the new one first and disposes the old one
after. A rotated token changes the fingerprint, so a replica never keeps refusing the silos of a rotated token. A
renewal that fails keeps the working client. A deleted pool's client is disposed.

**The connection.** The client's `ClusterId` and `ServiceId` are `PoolClusterIds.ClusterIdOf(pool id)`. Its gateway
list comes from `PoolGatewayListProvider`, which reads the membership rows through the same `PoolClusterStores` table
the endpoints serve, scoped by `PoolScope`, so the rows are those of `DeploymentId = 'pool:{pool id}'` and never of
the bare pool id. Active rows with a gateway port are the gateways. The client presents the backend certificate
(`IssueBackendClientAsync`, valid for a year and renewed by the plan) and validates the silo with
`PoolCertificateValidator.ForBackendClient` for the pool and the row's fingerprint. It retries a failed connect with a
delay of 5 seconds that doubles up to 60 seconds, and refreshes the gateways every 10 seconds: the client never gives
up on a pool. An Orleans client opens a gateway connection only to send a message, and the backend sends nothing to a
pool that does not read as connected, so the client also asks a gateway for the cluster's grain manifest every 10
seconds (`TypeManagementOptions.TypeMapRefreshInterval`, a minute in Orleans' default). That request dials again once
the connection is lost: a silo that replaces the pool's only silo, on the same address and ports as well, is connected
within about 10 seconds of becoming active. The client's gateways carry no silo generation, so the new silo is the same
gateway to it; the reconnection is what tells the backend. It makes the reconciler send the desired set at once, and
the supervisor grain, activated on the new silo by that call, resumes from its stored state with the next epoch and
starts its instances again. The Orleans categories of the client host log at Error; Reeve's own `PoolClientView` writes
one Warning per change of the fault kind, with the reason, and one Information line when the pool connects again.

**The build.** Each active row's silo name carries the pool's build. `PoolRows.Judge` compares it with
`PoolBuild.Current`, the build the pool handshake compares. One active silo of another build refuses the pool: `For`
answers `BuildMismatch`, and the provider lists no gateway until every active silo runs the replica's build.

**One state machine.** `PoolClientState.Of(rows, link, refusal)` derives the state from what the rows say, what the
link is and the last verdict of the certificate validator. A client whose start ended for good is `NotCreated`; then a
mismatch wins; a gateway link makes the client `Connected` whatever the other rows say; otherwise the state is
`Connecting` (nothing read yet), `NoGateway`, `Refused(reason)` (a silo's certificate was refused, as a rotated-out
token or an expired certificate), `Unreachable(gateways)` or `Unreadable(reason)`. `PoolClientLink` sets the link: it is
connected when the gateway-count handler reports a connected gateway and the client has finished starting. Orleans reports
the first gateway before the client has read the cluster's grain manifest, and until then the client resolves no grain
interface to a grain type, so a call made in that window would fail at once; the client therefore reads as connected only
after its start. `NotCreated` also stands for a client the factory could not build. `PoolClientView` keeps when the
current kind of fault began.

**The alert.** Each replica reports its faults in the status member `PoolClientFaults`: the pool, the kind, when it
began, the gateways, the reason or the two builds. `ReplicaStatusAlertReconciler` raises `plugin.pool_not_connected`
for a pool whose required process count is 1 once a fault is two minutes old. The fingerprint stays `poolId`, and the
text has one sentence per gateway and replica (`PoolClientFaultText`): a gateway reachable from one replica and not
from another names the second replica only. The alert clears when every replica reports the member and none lists the
pool. Reachability is the operator's job: the replica connects, reports on failure and checks nothing in advance.

### The envelope transport

A capability call and a host call have a second transport next to the session: the **envelope**, a call on an Orleans
grain whose payload is the JSON the session carries. The session carries every call.

**One registry.** The handlers of the pool are kept in a `PoolHandlerRegistry` (`Reeve.PluginHost.Protocol`): a target
maps to a `PoolRequestHandler`, a second handler for a target is refused, and a registry that is sealed takes no more.
`IPoolHandlers` is what an endpoint set registers against, and both a `PoolSession` and a registry are one. The
endpoint sets of the instance host and the type host (`PoolHandlerComposition`) and the backend's `IPoolHostEndpoints`
register unchanged against either. `EnvelopeDispatcher` runs one call against a registry and answers a closed
`EnvelopeOutcome`: `Ok(payload)` or `Failed(code, message, data)`. A target nobody registered, a payload that is not JSON,
a deadline that is not positive, a handler fault, any other exception (answered as `handler_failed` without its detail)
and an answer over `PoolPayloadLimits.MaxEnvelopeBytes` (1 MiB) each have their own code, and a handler still running at
its deadline is cancelled and answers `deadline_exceeded`, also when it finishes just after. A caller that cancels gets a
cancellation and no result. A request over 1 MiB is refused as `request_too_large` before it is read, and a dispatcher
built with a limit (the backend's observer uses the session's `MaxConcurrentInbound`) answers `busy` to a call beyond it.

**Backend to pool.** `GrainPoolCaller` is an `IPoolCaller` for one pool. A call names its binding in
`PoolCallOptions.Binding`; `PoolCallRoute` turns the binding into the grain it names: an instance binding into
`IPluginInstanceGrain` keyed by the instance id, a type binding into `ITypeScopeGrain` keyed by
`ScopeKeys.Of(type id, subject id)`. A call without a binding, with an unknown or abandoned one, or with one that has
ended is refused without reaching a grain (`instance_unknown`, `session_ended`). The pool client comes from
`IPoolClients.For`; a pool that is not connected, of another build or unknown is `session_ended` with the reason. On the
pool, `PluginInstanceGrain` and `TypeScopeGrain` (both `[Reentrant]`) dispatch into one registry each: the instance
grain serves the instance targets (input, sink, health, menu and the endpoint sets of an instance) and the scope grain the
type targets (blocks, flows, triggers, alert subscribers). The lifecycle targets (`plugin.describe`, `plugin.create`,
`plugin.start`, `plugin.stop`, `plugin.dispose`, `plugin.drain.capture`, `plugin.drain.restore`) and the scope-management targets (`plugin.scope.open`, `plugin.scope.close`,
`plugin.type.release`) are registered in a third registry that no `Call` reaches; it is reserved for the grains' lifecycle methods (the release is `IPoolSupervisorGrain.ReleaseType`). A target of the other kind, or a lifecycle target, answers `target_unknown`. Each grain kind answers `busy` beyond the session's inbound limit. The instance grain
rewrites the request before the handler runs: a request that names another `instanceId` than the grain's key, in any
spelling of the property name, or is not a JSON object, is refused as `malformed_request`, and the grain's own id is
written into the request, so the handler never sees another one. The scope grain hands its subject and type to the
type host, which finds the scope by its binding and refuses a scope of another subject or type. A scope grain that was
never opened, was closed or is asked for another binding answers `NotRunning`. The lifecycle methods of the instance
grain are [the pool supervisor's](#the-pool-supervisor-and-the-instance-lifecycle); the scope grain's `Open` and `Close` record and forget the binding's home, and
`Open` with another binding and a deactivation forget the old one.

**Pool to backend.** `ObserverHostCaller` is the pool's `IPoolCaller`, wrapped in a `GatedPoolCaller` (which wraps any
`IPoolCaller`: the per-owner fairness, the urgent and reserved classes, the work limits and the outstanding cap are
the session's). It writes the request as JSON (a request over 1 MiB is `request_too_large`) and sends a `HostCall` to the
observer that the pool's `IHostRegistryGrain` returns for the binding's home (`BindingHomes`). A call without a binding
goes to `Any()`; a call whose binding has no known home answers `Unreachable`. A watch in the pool (`HomeLossWatch`) reads the registry's live replicas every 30 seconds and marks each home that is not among them as lost: a call of a binding whose home the registry no longer lists answers `Unreachable`, and a call without a deadline that is in flight to a lost home, such as `host.script.workflows.trigger`, is cut and answers `Unconfirmed`. A binding that a home answers a spec or a scope open for marks that home as live again at once, and the next tick of the watch settles the others. The watch does nothing while the registry answers unknown or cannot be read. Calls that share a
`PoolCallOptions.Lane` are sent one after the other: a call starts when the send before it on the lane has finished, so
the observer sees them in the order they were made, as the session's lanes did. A send that overruns its deadline keeps
its lane until the observer has finished the call, although its caller has the answer: the silo and the pool clients
set `WaitForCancellationAcknowledgement`, so Orleans completes a cancelled call only when the other side has answered it. A call that waits in its lane past its
deadline fails with `deadline_exceeded` without being sent, and a caller that gives up while waiting does not hold back
the calls behind it. `IPoolHostObserver.HostCall` is `[AlwaysInterleave]`: Orleans runs the calls of an observer one at a time otherwise, and a long host call would hold up every other host call of the pool. `PoolHostObserver` is the backend's `IPoolHostObserver`, one per pool and replica
(`PoolHostObservers`); it registers every `IPoolHostEndpoints` against a registry under a `PoolReplicaId` that is a hash
of the backend replica id and the pool id, so it is the same after a disconnect, so `HostEndpoints` resolves the binding
and checks its subject and kind exactly as it did for a session. The binding in the `HostCall` becomes the call's binding
meta. The bindings a replica issues for a pool must carry that id (`PoolHostObservers.IdOf`).

**Registration.** `PoolObserverRegistrar` runs on every replica; it registers only while the replica serves and is not in
safe mode (`PoolClientDemand.Serves`, the gate of the pool clients). A round registers the observer of each pool whose
client is connected (`IPoolClientRoster`) with the pool's `HostRegistryGrain`, carrying the replica id and the egress proxy
address (`host:port`, bracketed for an IPv6 host, absent without a proxy). Rounds run at start, every 30 seconds
(`HostRegistryTimings`) and when a pool's client becomes connected; they never overlap, the pools of a round register
concurrently, and each registration is bounded by the interval. The observer reference is made once per client and
published again each round, also after a failed registration. A pool whose client is not connected for a while keeps its
observer, and with it what the observer mirrors for the pool; the observer and its reference are retired only when the pool
leaves the client set or the replica stops serving.
The grain keeps the latest registration of each replica in memory, drops expired ones when a replica registers, and
forgets one that is not renewed within 90 seconds; `Home(replica id)` answers a live replica's observer, `Any()` the live
one that registered last, `Replicas()` the ids of the live ones in ordinal order (or unknown in the first 35 seconds after its activation), and `Unregister(replica id)` forgets a replica at once, which a backend replica does for every pool it registered with when it stops. A registration that fails is logged at Warning and tried again in the next round.

**The result.** Each side maps a `CallResult` to the exception the session raised in one exhaustive `switch` (the backend's `Unconfirmed` row depends on whether the client still holds its connection):

| Result | Backend calling a pool (`GrainPoolCaller`) | Pool calling the backend (`ObserverHostCaller`) |
|---|---|---|
| `Ok(payload)` | the response, read with the caller's type | the response, read with the caller's type |
| `Failed(fault)` | `PoolCallException` with the fault's code, message and data | the same |
| `NotRunning` | `instance_unknown` | `instance_unknown` |
| `Unreachable` | `session_ended`: the call was not sent | `session_ended`: no observer could take it |
| `Unconfirmed` | `deadline_exceeded`: the call was sent and not answered; `session_ended` when the pool's client lost its connection meanwhile (the connection to the pool was lost, and whether the call took effect is not known) | `deadline_exceeded`: the same |

`EnvelopeSend` produces `Unreachable` for a message the transport rejected, a gateway that is too busy and a failed
connection, and `Unconfirmed` for a timeout and for any other failure after the send.

**Message size.** The silo and the pool clients limit an Orleans message body to `PoolPayloadLimits.MaxEnvelopeMessageBytes`, 2 MiB: one payload of at most 1 MiB and room for the rest of the message. The membership and grain-storage calls go over HTTP and are not Orleans messages.

**Deadlines.** The envelope methods `Call` and `HostCall` carry `[ResponseTimeout("00:30:00")]`; every other call keeps
Orleans' default timeout of 30 seconds, so a dead peer is noticed at the default everywhere else. `EnvelopeSend` enforces
the call's own deadline on the `TimeProvider`: it cancels the grain call and answers `Unconfirmed` when the deadline
passes. A call without a deadline waits for the 30 minutes, and on the backend it is also ended when its pool's client leaves
`Connected` (`IPoolClient.Lost`), answered `session_ended` as the session answered a call it lost. The pool has no such signal for a host call without a
deadline.

### The pool supervisor and the instance lifecycle

The instances of a pool are started, stopped and reloaded by one grain per pool, `IPoolSupervisorGrain` (keyed by the pool
id), and each instance is `IPluginInstanceGrain` (keyed by the instance id). The supervisor takes `Ensure(DesiredInstances)`;
its caller sends it on every change and every 30 seconds (`SupervisorTimings.EnsureInterval`). An
instance's lifecycle methods (`Start`, `Stop`, `Reload`, `Health`) are called by the supervisor only, because the lifecycle
targets stay out of reach of `Call`. Any typed grain call that a caller awaits goes through `EnvelopeSend` or a `WaitAsync` on its
own deadline and clock, so a dead silo is noticed at that deadline and not at Orleans' 30 seconds. `Start`, `Stop` and `Reload` carry `[ResponseTimeout("00:06:00")]` and `Operate`
`[ResponseTimeout("00:11:00")]`. The supervisor bounds each of its lifecycle calls at `SupervisorTimings.LifecycleBudget`, which
is derived: the worst failing reload (the capture, then nine steps of 30 seconds: the disposal, the release, the spec pull, the create, the start, and the cleanup after a failed start with its disposal, release and drain write) plus a margin of 30 seconds.
The ceilings lie above it, and `Operate` above two budgets, because an operator's start can wait for a stop in flight first.

**The desired set.** `DesiredInstances` is the set of enabled instances of the pool's types, each with its
`InstanceBuild` (type id, assembly digest, files digest, configuration version), stamped with the configuration generation
it was read from. The supervisor holds one generation. A set with a lower generation is ignored in full: nothing it lists is
started and nothing it omits is stopped, and the answer is the supervisor's own `PoolObserved`. A set with the held
generation applies nothing new and is the 30-second sweep: it retries what is due and asks the grain of every running instance for an idempotent `Start`, so an activation that was lost is made again. A set with a higher generation replaces the
held one: each listed instance is desired with its build and each known instance that is not listed is dismissed. A set that is ignored is logged at Warning with both generations, once for each pair of them ([after a restore](../operations/plugin-pools.md#after-a-restore-of-the-application-database)).

**One transition function.** `InstanceMachine.Transition(entry, event, now)` is a pure function from an instance's state and
an event to its new state and the effects to run (`Start`, `Reload`, `Stop`); the grain only runs the effects and feeds each
result back as an event. The state of an instance is a want (`Wanted`, `Held` by an operator's stop, `Unwanted`) and a
phase:

| Phase | Meaning |
|---|---|
| `Absent` | No instance runs |
| `Starting`, `Reloading` | A lifecycle step is in flight; it records the build and the generation it started with |
| `Running` | The instance runs the build it reports |
| `Confirming` | A running instance is asked for an idempotent `Start` at a sweep; it is observed as running meanwhile. The answer refreshes the health and keeps the incarnation: the instance grain stamps an incarnation token when it begins an instance (a start or a reload) and every `Running` answer carries it, so a healthy instance keeps its incarnation across sweeps and a reload gives it a new one. A reload that lands meanwhile waits for the confirmation and then runs |
| `BackingOff` | The last start failed; the next try is due at `RetryAt` |
| `Refused` | The spec was refused for good (`instance_not_startable`, or `type_not_found` for an assembly that exports no plugin of the type); it stands until the build changes, a set of a newer generation lists the instance, or an operator starts it |
| `Stopping` | A stop is in flight; it records the phase that follows it |
| `Unknown` | The outcome of a step is not known (a lifecycle timeout or an unconfirmed call) or a stop failed; the next sweep, dismissal or operator stop issues an idempotent `Stop` first, and the phase that follows is the back-off of the failed start, which is stored with it and resumed after a restart |

At most one effect is in flight per instance: an event that arrives meanwhile only changes the want or the build, and the
completion decides what follows from the want at that moment, so a set that arrived during a start decides what the start's
result leads to. A running instance whose loaded build differs from the desired one is reloaded. A dismissed, held or backing-off instance is stopped before it is forgotten, so nothing keeps running without an entry.

**The start back-off** is today's rule (`StartBackoff`, also used by `PluginRecoveryBackoff`): after the nth failed start the
retry waits `(2^(n-1) - 1)` intervals, at most 15 minutes, and the interval is the ensure interval. The first retry is the next sweep. A sweep
with the same generation retries a start that is due. A desired configuration version newer than the one the failed start
ran on ends the back-off at once and resets the attempts. A started instance resets it.

**Operator operations.** `Operate(instanceId, Stop | Start | Reload, generation)` takes the generation the calling replica read. An operation older than the held generation answers `Stale(held generation)` and changes nothing. Otherwise it answers `Accepted` when the operation has taken effect
and `Refused(code, message)` otherwise, with today's refusals: a start or a reload of an instance that is not in the desired
set is `instance_not_enabled` ("Enable it before ..."), a reload of an instance that is in the set and is not running is
`instance_not_running` ("Check its health for the reason"), and a start or reload that ends in a failure answers that failure's code and
message. A reload is not ordered against the desired sets, so a replica one entry behind can still reload; only a stop and a start can be stale. A stop of an instance that does not run is `Accepted`. A start ends a back-off and a refusal. A stop holds the
instance stopped at the generation it was read at, until an operator starts it or a desired set of a strictly newer generation lists it again; a disable followed by an enable cannot be undone by the late stop. `Operate` waits for the instance to settle, so the backend replica that took the API call
can write its audit entries from the answer.

**What the supervisor stores.** Its state is `SupervisorState` in grain storage: the generation and, per instance, its want, build and back-off numbers (attempts, retry time, the version the failure ran on, the fault code). It holds no configuration, no spec and no
fault message. A new activation resumes from it: wanted instances are started (an instance that still runs answers
`Running` at once), a stored back-off waits for its time, and an instance that was held or dismissed is stopped again. A change is
stored before it is adopted and before any effect runs: the supervisor computes the new state, writes it, then adopts it and starts the effects. A store that fails makes that `Ensure` or `Operate` fail with the old state kept and nothing started; the next one tries again. The result of a lifecycle step is adopted first and stored after.

**The instance grain.** `Start(build)` pulls its spec from the backend with the host call `host.instance.spec` and never
stores it. The backend answers it with the code that assembles it for the session path
(`PooledSpecs.Request`, over the configuration the start reads, the grant, the egress credentials and the log level) and
issues the instance's binding under the answering observer's `PoolReplicaId`; the answer names that replica
as the binding's home, so the pool sends the instance's host calls there. The request carries the desired generation. The backend answers `instance_not_startable`, which stands, only for an instance that is gone, disabled, of another type or of a type assigned to another pool, at a generation at least as new as the request's. When the backend's own generation (`IGeneration.Head`) is older, when the type or build is not loaded on the answering replica, or when the secrets cannot be read (`instance_secret_unreadable`), it answers a code that backs off and retries. The grain then creates and starts the instance in the pool's `PoolInstanceHost`, whose slot keeps its
create, live, ending and gone ordering, restores a drain it holds, and answers `Running` with the instance's contracts, loaded
build, facts, health and the replica id of its binding's home. `Start` of a running instance answers its state. Create, start, restore, disposal and spec pull each have a budget of 30 seconds, as a plugin lifecycle call has; a step that overruns fails the start as a lifecycle timeout, and the supervisor then treats the instance as unknown. A fault in the restore after a successful start leaves the instance running without its drain. `Stop` captures the drain
(at most five seconds), stops and disposes the instance, releases the binding with `host.instance.release` and keeps the drain.
`Reload` captures the drain, disposes, pulls a new spec, creates, starts and restores, all inside the activation, and
keeps the captured drain only when the start fails. The grain runs one lifecycle step at a time, in the order of the calls; its
capability `Call`s interleave freely (`[Reentrant]`). While the instance runs the grain is not collected for idleness, and a
deactivation stops the instance.

**The drain.** `InstanceDrainState` holds the plugin's drain bytes in grain storage from a stop (or a failed reload) to the
next start, which restores and removes them. At most `DrainLimits.MaxBytes` (1 MiB) are kept; a larger drain is refused with a
warning that names its size, is not kept, and the next start has none. A drain crosses one envelope today, so one of 1 MiB always fits. The pool stores grain state through the backend's HTTP storage endpoints and not through an Orleans message: the state is written as JSON with its bytes in base64 and sent again in base64 in the storage request, about 1.8 times the drain, well under the request body limit of the backend (30 MiB by default).

**The backend side of the spec.** `host.instance.spec` and `host.instance.release` are host calls served by
`InstanceSpecHostEndpoints` over `PooledInstanceSpecs`. Both bind through `PooledSpecs.Bind` (the egress credentials and the binding) and build the request with
`PooledSpecs.Request`, as `PooledPlugin` does for a session start. A spec answers in this order, and the first step that fails ends it:

1. Admission: the row is known, enabled, of the requested type, and the type is assigned to the pool whose observer asked.
2. The type is loaded here as a pooled type, and its assembly digest equals the build the request names; a replica that holds another build answers a code that retries.
3. Verification. The instance grain describes the type inside the pool before it asks for the spec (`DescribeTypeRequest` over the build's entry path and files digest, the same describe a session start used) and sends the description in `InstanceSpecRequest.Described`. The backend compares it with the declaration it holds (`PluginDeclarations.FirstDifference`). A mismatch answers `instance_not_startable` with the verification text when the backend's head has caught up with the request, and a retrying code otherwise; it raises the `plugin.load.rejected` audit entry and the type's refusal once, and it issues no binding and touches no runtime record. An assembly that exports no plugin of the requested type is reported with the spec request instead of a description (`InstanceSpecRequest.Refused`, code `type_not_found`): the backend raises the type's registration refusal `type_not_found` and the `plugin.load.rejected` audit entry once, as the in-process load does, and answers `type_not_found` with the same text, which stands as a refusal when the backend's head has caught up with the request and retries otherwise. Any other description the pool cannot take (the assembly does not load, the factory is missing) ends in the pool as `instance_not_startable` without a spec request. A request without a description, or one whose description does not fit into one call of 1 MiB, is refused as `instance_not_startable`.
4. The runtime record of the instance is set to starting; the configuration is read; the host services and the event sink are built; the generation guard confirms that the row did not change since the read (`TryRegister`), and a row that moved answers a code that retries.
5. The binding is issued, and the workload ingestion of the instance is activated. A failure after this point retires the ingestion again and disposes the services and the sink.

A release unbinds the binding, disposes the instance's host services and event sink, and retires the workload ingestion of the instance.

The pool reads the files of a build by digest through `plugin.files.list` and `plugin.files.read`, which a host call without a binding may route to any replica. A replica serves a digest it has an offer for, and otherwise the digest of the build it has loaded for that type.

### Who drives the supervisor

Every serving backend replica runs `PoolInstanceReconciler`. For each connected pool, on each change of the configuration generation (instances, assignments, plugin types or grants), when a pool client connects, and every 30 seconds, it waits until its own observer is registered with the pool and then sends `Ensure`. A replica that is not serving, is fenced or is in safe mode sends nothing, and nothing in the backend starts or stops a pooled instance except this loop; an operator's stop or reload of an instance goes through the supervisor's `Operate(operation, generation)` from the replica that took the request, which writes the audit entries once. An enable or a disable is a write of the row: the supervisor starts the instance from the next desired set, and a disable stops it through `Operate(Stop)`. The call has its own deadline, the cluster's `ActionTimeBudget` (55 s by default) less 2 s, as the connection-lease holder call has. An `Operate` that does not answer in time answers 504 `plugin_operation_unconfirmed` while the supervisor carries on, and a pool that this replica has no client for answers 503 `plugin_pool_unreachable` because nothing was sent. A stop first waits, within the deadline, until this replica's generation shows the row disabled or gone, and is sent at that `Head`, so that no newer set can want the instance; a `Stale` answer to a stop goes straight to the confirmation, and every other `Stale` is sent again once with the head this replica reads now, and a second one answers 409. A `Refused` start or reload answers 409 with the supervisor's code and text (`instance_not_running`, `instance_not_enabled`, or the failure of the start), and a stop the supervisor refuses because the instance's state is unknown answers as unconfirmed. A stop that the supervisor accepted is confirmed by one read-only `Observe()` that is not older than the stop's head and shows the instance stopped (an instance with an unknown outcome is not stopped); the delete of an instance tears down only after that, and a stop that cannot be confirmed fails as a stop that did not finish. The boot pass leaves a supervised instance to the supervisor. A create or an enable of an instance whose type is assigned to a pool that this replica has a connected client for answers once this replica holds the instance's proxy, at once when an observation of the pool at the generation this replica read when the wait began, or a newer one, lists the instance failed, or after 20 seconds (`PluginInstanceManager.StartedWait`), so a request made right after it finds the instance running or failed as it would an in-process one. The wait and the lane's start of a supervised instance share one answer, `PooledStart` (`Running`, `Failed` with the pool's fault, `Unconfirmed`): a start answers the pool's fault as a failure and is unconfirmed only when neither came within `PluginLifecycleCall.Budget`; the demo content seeder waits within 30 seconds for the proxy of an instance it started.

**The generation of a set.** A set is built from one `IGeneration` and carries its `Head`. The set holds the enabled instances of the types the generation assigns to the pool; an instance's build is the type's assembly digest, the digest and the entry path of its files, the instance's configuration revision, and a fingerprint of the grants of the type, so that a change of configuration or of a grant is a different build and reloads the instance. An install or an upgrade commits the `plugin_type` aggregate with the installed version, so the head moves. A replica sends a set for a pool only when, for every installed type in it, the version it loaded equals the version the generation names, and when it has loaded every type of the set; otherwise it sends nothing for that pool and says why once at Information, so that a replica that has not yet applied an upgrade stays silent and never moves an instance back to an old build. A type the generation names as uninstalled leaves the set. A type this replica refused is a different case from a type that is behind. It is refused when this replica holds a registration refusal that carries a refusal code (`NativePluginRefusals`) for the very version the generation names, or when the type is registered without running in a pool; a refusal of another version, a note such as "kind changed" and a raw exception of an install are not counted, and everything else that is not loaded yet is behind. The instances of a refused type leave the set, each stands faulted with the text of the refusal, and the other types of the pool keep converging. A start verification that rejects a build leaves the type registered, so its instances stay in the set and fail as `instance_not_startable`. The first set a replica sends at a head is final for that head: the supervisor treats a set of the held generation as a sweep and ignores its content. A replica therefore sends only what it is sure of, and when it is unsure it stays silent. When the replica finishes applying a generation (the type catch-up, the grant convergence, the assignment and instance convergence) it sends again.

**The proxies.** The answer of `Ensure` is the supervisor's `PoolObserved`. Each `PoolObserved` carries an `ObservationStamp`: the lineage and the epoch the supervisor keeps in its stored state, and a sequence that grows with every change of its state. Each activation stores the next epoch before it answers anything, and the lineage is drawn once, when the supervisor starts from an empty stored state. The answers of `Ensure` and `Observe` reach a replica in no fixed order, so a replica applies a snapshot to its proxies and its records only when it is not older, by epoch and then by sequence, than the last one it applied for that pool; a late snapshot of an earlier activation therefore changes nothing. A snapshot of another lineage, after the Orleans database was emptied, starts the order afresh, and a replica forgets the order of a pool it no longer knows. An operation the supervisor stores while it is being deactivated, or that is still waiting when it is deactivated, answers `operation_unconfirmed`, which the replica answers as an unconfirmed operation. A pass in which a replica stays silent for a pool reads the same state with the read-only `Observe()`, so that proxies and health stay current on a replica that is behind. The answer of `Ensure` shows an instance that it set off as starting, and the supervisor tells no replica when the start ends. While its last observation of a connected pool lists an instance as starting or stopping, a replica therefore reads that pool again with `Observe()` every second (`PoolInstanceReconciler.SettleInterval`), without sending a set, until no instance of it is starting or stopping. The health of a running instance is not a reason to read again: the proxy reads it from the instance itself. From it each replica keeps one proxy per instance that runs (`GrainPooledInstance`, handed out through `IRemotePlugins`), keyed by the instance id. A capability call of a proxy is a call on the instance grain of that key (`PoolRoute.Instance`): it carries no binding and needs none, so any replica reaches the instance, and the grain pins the call to its key. A scope's call keeps `PoolRoute.Binding`. A proxy is replaced when the instance's incarnation differs from the held one, whether it is higher or lower, and is dropped when the instance is no longer running or when the pool is no longer known. A proxy of a pool that is known and not connected to this replica reads Unknown with "pool unreachable" and does not count as running. An instance the pool lists as starting or stopping reads Unknown with that state. The proxy exposes the observation and drain contracts as an in-process plugin does, and the observation, checkpoint and data-frame paths resolve the proxy and its incarnation through the instance manager. A camera's media origin that only the pool's host can reach answers `camera_origin_local`. A proxy reads its health as a session-hosted pooled instance does: `GetHealth()` answers the last report at once and, when no read is running, starts one, a `plugin.health` call on the instance grain in the urgent class bounded by `PoolDeadlines.Health`. The health a replica shows therefore lags the plugin by one read and waits for no sweep, and each replica reads for itself. The first report is the health the supervisor observed. The reports the pool gives, the observations and the answers of reads, are ordered by the pool's clock: a later observation replaces the held report only when it was checked after the last report the pool gave, so the answer of a sweep that repeats an earlier report changes nothing and does not undo a newer read, and a read's answer replaces it when it was checked no earlier. A read that answers older than what is held, because an observation came in while it ran, is dropped. A failed read, stamped by the replica's clock, stands until a newer report of the pool replaces it and does not hold one off. A read that fails stores `Unhealthy`, a read while the replica holds no client of the pool stores `Faulted` with the pool's text, and a proxy of a pool the replica cannot reach reads Unknown and starts no read. The same observation records what the instance manager records for an in-process plugin: the runtime record (starting, running, faulted, stopped) and the standing fault of a failed instance. An instance that is no longer in its pool's observation counts as stopped, and a stopped instance completes its stop, so that the devices of a disabled instance read Offline.

**A pool that is gone.** The proxies of a pool that a replica cannot reach read Unknown, but the instances stay recorded as running until the pool is lost everywhere. The alert reconciler judges that when it raises `plugin.pool_not_connected` and writes it as `lostEverywhere` in the alert's metadata: true when no replica hosts the pool (the "any replica" source), or when every serving replica (one that is not in safe mode) reports the pool as not connected or reports a client fault for it older than the alert's wait. A pool that only some replicas fail to reach raises the alert without the flag, because the others still run its instances and one replica's partition must not take shared devices offline. On every pass the reconciler reads the open alerts of that kind, serving or not, and hands the applier the pools whose alert carries the flag. For each of those pools the applier sets the instances it has recorded as starting, running or stopping Faulted with "pool unreachable", which the outage recorder turns into the Offline state of their devices, and keeps them Faulted while the flag stays, even when this replica still observes the instances running. When the alert clears or loses the flag and the next observation of the pool lists an instance as running, the running record lifts the fault and the outage; an instance that comes back in the incarnation it had before the loss keeps its record and counts no restart. An instance that is failed or stopped keeps its own state. The host services and the event sink of an instance binding are disposed when the binding ends, whether the pool released it, a newer binding of the instance replaced it or the pool's session was lost, so a pool that crashed without releasing leaks neither. A replica releases the instance bindings it issued to a pool whose client it has lost for more than 2 minutes, and when that pool connects again its reconciler sends `Operate(Reload)` for each instance whose bindings it released, so that a pool that kept its silo running gets fresh bindings; the reloads run apart from the pass, so they never delay the ensure of another pool. An instance that now runs in another incarnation than at the release already got fresh bindings and is skipped. The bindings a replica issued live in its process, so a replica that restarts while the pool keeps its silo holds none of them, and the pool's host calls for those instances answer `instance_unknown` at the same observer id. Every observation a replica applies, of an ensure or of a settle read, therefore also lists the instances it shows running with this replica as their home whose binding this process does not hold, and the reconciler sends `Operate(Reload)` for each, once per incarnation, the same way as after a pool returns; the reload pulls a new spec and so a binding from a live replica. A replica that is replaced by one with another replica id (a new pod name) is not the home of anything, and the pool's registry says so: a replica that drops the pool's client, which it does when it stops, leaves the serving phase, enters safe mode or when the pool is deleted, unregisters from the pool at once, and one that crashes drops out when its registration expires. When an observation shows a running instance whose binding home is not among the registry's live replicas, the live replica with the lowest replica id sends `Operate(Reload)` for it, once per incarnation, the same way as above; the other replicas send nothing. A replica reads the registry (`IHostRegistryGrain.Replicas`) only when an observation lists a running instance homed on another replica, so a single backend asks only after it was replaced under a new replica id, which is how it reloads its own instances, and a registry that cannot be read, or that answers unknown, leaves the instances as they are until the next pass. The registry keeps its registrations in memory and answers unknown for the first 35 seconds after its activation, so that a reactivated registry never lists only the replicas that registered again so far; the first failure to read it is logged at Warning and its recovery at Information. `Operate(Reload)` carries no expected incarnation, so in narrow windows, such as a replica with a lower id registering while the reload runs or a replica of several restarting under its own id after another one already reloaded, an instance can be reloaded twice, which costs one extra restart. The reload pulls a new spec, and the spec's binding replaces the one the departed home issued. An instance is reloaded again at the next pass unless the answer was an acceptance or a refusal because the instance is not running or not enabled, and each failed attempt is logged at Warning. The client faults raise the alert on a single node as well, after their wait, and there the one replica is every serving replica. If the open alerts cannot be read, the pass logs a Warning and the recorded states stay.

**Endpoints of a pooled instance.** A proxy serves plugin endpoints only when the instance exposes the endpoint contract and the type's effective grant holds `http.endpoints`. The effective grant is resolved from the generation as for an in-process instance: the repository is the type's installation row, or the bundled repository when there is none, the stored row is the one of that repository (a row of another repository is ignored), and the requested set is the loaded type's. A bundled type with no row is granted what it requests.

**A fresh snapshot after a start.** When an observation first lists an instance as running, or in another incarnation than before, the applier asks the workload sessions of that instance's workloads that this replica holds to close and reconnect, so that the plugin that just started receives their full device state again (a session another replica holds is asked by that replica, which observes the same start). Without it, a session that connected while the instance was not running keeps its frames from a plugin that was not there to ingest them, and no device is discovered.

**The supervisor state.** The applier derives one closed state per observed instance from the phase and, for a failed one, the fault code: `Starting`, `Running` (the supervisor's confirmation of a restart reads as running), `Stopping`, `BackingOff` (a failed start or stop that the supervisor retries with back-off), `Refused` (`InstanceFaults.IsRefusal`: the replica's own refusal of the type, listed by `Refuse`), `Unknown` (`InstanceFaults.IsUnknownOutcome`), and `PoolUnreachable` for an instance of a pool that is lost everywhere. A stopped instance has none. The instance manager keeps it beside the standing fault and adds it as the optional `SupervisorState` of that instance's entry in the replica's published plugin health; the entry of an instance that no supervisor drives leaves it out. The system status API carries the state of the picked report as the optional `supervisorState` of a faulted instance and of an unhealthy one, and the status page shows it beside the health.

**The instance manager.** For an instance of a type that is assigned to a pool or loaded as a pooled type, a start, a restart, a reload or a stop on a lane goes to the supervisor as described above; the recovery sweep, the row reconciler and the grant and assignment convergences leave the instance to the supervisor. After the grants converge, the instances that the supervisor reports as failed are started again through `Operate(Start)`, which ends their back-off as `ResetAll` does for an in-process plugin.

A stop on behalf of a disable or a delete is sent at the generation in which the replica reads the row disabled, and it counts as done only when an observation of the pool at that generation or a newer one lists the instance stopped or not at all: an older set could still start an instance that the supervisor holds no entry for. A stop of an instance that never started takes effect at once, before the replica's next `Ensure` raises the supervisor's generation, so `PoolOperations` then asks the reconciler for a pass and waits up to 20 seconds (`PoolInstanceReconciler.EnsureDeadline`) for an observation at that generation. Without one the stop answers that the instance is not known to have stopped, and the instance stays marked Deleting for a retry.

### What a pool does not get from the backend

A pool is a process in a container of its own, and the backend neither starts nor supervises it, so a pool has this from
its container and its fetch, not from the backend:

| Row | A pool |
|---|---|
| The kill of the process tree | Never killed by the backend. That the copies are gone comes from the grace; a child a plugin started ends with the container |
| Exit codes | Read only by the container's runtime |
| The working directory | The working directory of the pool's container, which is the image's |
| The `DOTNET_` variables | The container's own, so a heap limit can differ from the backend's |
| The assembly it loads | The image's `/app/Reeve.PluginHost.dll` |
| Plugin files | The pool's own fetched copy of a build ([the pool's directory](#the-pools-directory-for-plugin-files-and-its-fetch)) |
| The network | Where the pool's container runs: a pool on a closed network reaches neither a device on the LAN nor a workload of the backend with its own socket, while the backend dials calls through the vended client |

In its container the pool host is the first process and reaps no orphaned child, and the image starts no init
process (see [what a pool does not do](#what-a-pool-does-not-do)).

### The build identity

The pool says its build in the hello and the backend compares it ordinally ([both sides are one
build](#both-sides-are-one-build), which says what the identity covers). The sources of `Reeve.PluginHost` are not
in it, so two pool hosts of one version that differ only there are admitted as one build, and a hand-built pool host
with stale host code runs against a backend of the same version string. A released image has its own version, which is
what tells its builds apart.

### What a pool request answers

`IPluginPoolService` answers four requests besides the assignment, and `PluginPoolsController` reaches them at
`api/plugins/pools` behind the policy `integrations.manage`. A pool is a Reeve application of the built-in type
`plugin-pool` ([applications](applications.md)): the pool row names its application (`ApplicationId`), and the
application's workload runs the pool process. Deploying a pool checks the capability `PluginInstall` and then the
permission `IntegrationsManage`, as the assignment does, and the application's deploy checks `workloads.approve`.
Rotating a token and deleting a pool check the permission only, so a deployment that switched the capability off can
still revoke a leaked token and remove a pool; the list needs the permission only. The codes and texts of a refused
request live in `PoolRequestRefusals`; the exception is `PluginPoolRefusedException`. No answer holds a token.

| Request and route | Answer | What it does | Refusals |
| --- | --- | --- | --- |
| `DeployAsync`, `POST api/plugins/pools` with `{ id, name, parameters, requiredProcesses, requirementsFingerprint }` | 201, the pool (`PluginPoolResponse`) | stores the row with the hash of a generated token, its copy protected with Data Protection (purpose `Reeve.PluginPools.Token.v1`) and the id of a new application, with the audit entry `plugin.pool.created` (the id, the name, the required process count, 1 when the request names none, and the application) in one save, then deploys the application of the type `plugin-pool` with the parameters and the fingerprint of the preview `POST api/applications/types/plugin-pool/preview`. A deploy the applications refuse removes the row again and answers their refusal | `pool_id_invalid`, `pool_name_invalid` (blank, over 100 characters after trimming, or holding a control or invisible formatting character), `pool_required_processes_invalid` (a count other than 0 or 1), `pool_exists`, and the refusals of an application deploy, among them a changed `plugin-pool` manifest the deployed pools are not updated to yet ([updating the pools](../operations/plugin-pools.md#updating-the-pools)); a new pool otherwise joins the others at their installed version |
| `UpdateAsync`, `PATCH api/plugins/pools/{id}` with `{ requiredProcesses }` | 204 | sets the pool's required process count and writes `plugin.pool.required-processes-changed` (the pool, the count it had and the count it has) in one save; a request for the count the pool has writes nothing. The count is not part of any state a replica holds, so the write appends no change entry and its answer waits for no replica | `pool_unknown`, `pool_required_processes_invalid` |
| `RotateTokenAsync`, `POST api/plugins/pools/{id}/token` | 204, or `202 write_unconfirmed` when the wait for the replicas runs out | replaces the hash and the protected copy and writes `plugin.pool.token-rotated` in one save, closes the pool's session, then has the provider apply the pool's workload again, so the pool restarts with the new token | `pool_unknown`, `pool_not_deployed` for a row that has no application |
| `DeleteAsync`, `DELETE api/plugins/pools/{id}` | 204, or `202 write_unconfirmed` when the wait for the replicas runs out | tears down the pool's application, its files volume included, then removes the row, and the rows of its types that are neither installed nor loaded by this host (a type that declares parts and no factory is loaded), and writes `plugin.pool.deleted` (with `wasDefault`) in one save, then closes the pool's session. The default pool may be deleted and then no pool is the default | `pool_unknown`, `pool_has_types` (the installed types it holds, sorted, ten named and the count of the rest; for an assignment that lands during the delete, every type the pool is assigned then) |
| `ListAsync`, `GET api/plugins/pools` | 200, the list (`PluginPoolResponse`) | answers the rows by id, each with `isDefault`, with the presence of each pool from `IPoolPresence`, its required process count and the types it holds; on a clustered host also the host that [the host table](#which-replica-hosts-a-pool) names | none |

Three more routes complete the pool API. `POST api/plugins/pools/{id}/default` makes the pool the default: in one
transaction it clears the flag of the current default and sets the pool's, writes `plugin.pool.default-set` (the pool and
the one it replaced), answers 204 and answers a repeat 204 without writing; a second change that loses on the unique index
answers 409 `pool_default_changed`. Two concurrent requests for the same pool both succeed and each writes its audit
entry; the flag ends the same. A change whose target or previous default is deleted meanwhile answers `pool_unknown`
naming the pool that is gone. `DELETE api/plugins/pools/{id}/default` clears the flag and writes
`plugin.pool.default-cleared`. Setting needs the capability `PluginInstall` and the permission, clearing the permission
only; both answer `pool_unknown` as 404.
`GET api/plugins/pools/unplaced` answers the native types this host offers that have no assignment row, each with its
instances (`PluginPoolTypeResponse`); it needs the permission only.

The assignment of a type, `PUT api/plugins/pools/{id}/types/{pluginTypeId}`, has no body and no contract record and is
described under [moving a type](#moving-a-type). The records are in `Reeve.Api.Contracts`. A refused request is answered
with the refusal's code as `errorCode` and its text as the detail: `pool_unknown` is 404; `pool_id_invalid`,
`pool_name_invalid` and `pool_required_processes_invalid` are 400;
`pool_exists`, `pool_not_deployed`, `pool_has_types` and `pool_default_changed` are 409. A blank or missing `id` or `name` reaches the service
and is refused as `pool_id_invalid` or `pool_name_invalid`; a code the controller does not map is answered as a 500.
The request bounds its strings at the transport, an `id` at 256 and a `name` at 200 characters, to guard against
absurd input; a value over them is answered 400 by the framework, without an `errorCode`, before the capability check. The domain's rules stay in the service, which also answers an id of 64 to 256 characters
with `pool_id_invalid`, and a name holding a control or invisible formatting character with `pool_name_invalid` and a
text that names the rule, so that a caller that does not go through HTTP meets the same check.

Deploying, rotating and deleting a pool are configuration writes, because a pool row is captured
([the pool rows](#pools-and-the-assignment-of-a-type)). The request is answered once every serving replica applied
the write, and when that wait runs out it is answered `202 write_unconfirmed`, an error envelope in place of the body
of the request: the pool exists, the hash is replaced or the row is gone. The answer and the wait are those of every configuration write
([configuration writes](cluster.md#configuration-writes)).

The list answers, for each pool, whether it is connected, the replica's id and the build of a connected pool, `Since`
and the types it holds. `Build` is the backend's build, which a connected pool shares by the exact match of the
handshake ([both sides are one build](#both-sides-are-one-build)); `ReplicaId` is the pool process's own id; `Since` is
the time the pool connected, or the time its last session ended, and is absent only for a pool that has not connected
since the backend started. `Types` holds the pooled types the list of plugin types answers (a `PooledPluginFactory` of
the registry whose state offers the type) whose assignment row names the pool, and each row whose type is not such a type (not offered, or offered and not pooled), with no display name
and no instances, so that the list names every type the request of an assignment checks. The assignment is read from the
rows and not from the applied state, so the list shows a move the moment its request has written it, where a type's card
may still name the old pool until the reconcile. Each type lists its instances with `RunningPoolId`, the pool the
running instance was started in (absent when it does not run, and after a loss the pool that is away until the restart),
and `MoveRefusal`, the move's reason that [moving a type](#moving-a-type) describes. The list is not paged.
`PluginTypeResponse` carries `PoolId`, the assigned pool of a pooled type read from the applied state of its factory,
and null for a type that runs in no pool; the card of a type on the Available plugins tab shows a chip when it is not
`default`.

Neither the token, its protected copy nor its hash is written to an audit entry. Two simultaneous deploys of one id
answer one pool and `pool_exists`. The generic application routes refuse to deploy, update or remove an application of
the type `plugin-pool`: the pool's row and its application are created and deleted together here, and the pools are
updated together through `api/plugins/pools/update` ([updating the pools](../operations/plugin-pools.md#updating-the-pools),
[applications](applications.md#plugin-pools)): `GET` previews the cohort for `integrations.manage` (200, 204 when
nothing is to update, 409 while the replicas run different builds), and `POST` with each pool's `applicationId` and
`requirementsFingerprint` starts it for `workloads.approve` as well (202 with the `cohortId`, 400 for a pool named twice,
409 for a pool deployed or removed since the review, a stopped pool, a pending provider switch or a fingerprint that
does not match). The cluster unit `plugin-pool-follower` starts the update itself when it widens nothing. A pool's image
follows the backend's version at every reconcile, so the update is needed only when the built-in manifest changes. The audit entry of a delete and of a rotation is written in the same save as the change.

### A pool that is not connected raises one alert

The alert kind `plugin.pool_not_connected` has the fingerprint `poolId`, the severity Error, the lifecycle Condition,
the box `plugins` and the route `/app/admin/plugin-pools`. `ReplicaStatusAlertReconciler` raises it from
three inputs, the third of which is [the pool clients' faults](#the-backends-pool-clients) below. For a backend that is not clustered it sees a pool only through the replica's report, the member
`PoolsNotConnected` (the pool, the time its last session ended and the number of waiting instances). For a clustered
backend it reads [the cluster rule](#a-pool-no-replica-hosts-on-a-clustered-host) below, and ignores the entries of
`PoolsNotConnected` that name a pool. The report's writer lists a pool
that is away and has at least one faulted instance whose fault carries that pool as the pool its start met away
(`AwayPoolId`, kept with the fault in the manager's fault map and handed out with it by `IPluginFaultSnapshot`), and
leaves those instances out of `FaultedPlugins`, so a fault is in at most one of the two lists and these instances raise
no `plugin.load_fault`; an instance with any other fault keeps its own alert. "Its pool is away" is one rule,
`PoolAbsenceRule`, which `PluginHealthView` asks for the cause `Pool` too: for an instance with a standing fault,
the pool is away only when that fault carries it, so the status box and the alert
read one input. An instance refused for its own release is refused before any pool is looked for, carries no pool and
keeps the alert that tells the operator to update the plugin.

An instance whose fault carries a pool that is present again is in neither list until its next start attempt (up to one
recovery sweep): it is not counted under the pool and raises no `plugin.load_fault`. An instance whose fault carries a
pool its type was moved away from is a faulted plugin with that fault until its next start attempt.

The title is "Plugin pool not available" and the text names the pool, the replicas that report it away, "it was last
available until {time}" or "it has not been available since the backend started", and the number of waiting instances.

The third input is the replica's member `PoolClientFaults`. It raises the alert on a single-node install as on a clustered
one, once a fault is two minutes old, while the pool's required process count is 1, and it needs no waiting instance. The
two inputs above are the session's and keep their rules; when both name the same pool, the text of the client fault is
the one the alert carries.

Through the session's inputs, a pool that is not connected and keeps no instance from starting raises nothing, so a pool just created, which is not
connected by definition, does not teach operators to ignore the kind. The alert clears at the reconciler's first pass
after the pool is published, under the rule that clears `plugin.load_fault` (no silent replica, faults known), and the
reconciler runs every 30 s, so it outlives the reconnect by up to that long. After a start of the backend a pool that
was never published is not counted until `PooledPlugin.FirstDialWindow` has passed (`PoolAbsenceRule` is the one place),
so a pool that comes up or redials within it raises nothing. A report without the member raises nothing, and while one
is present no pool alert clears.

A pool is reported as one entry in the report and one alert for the pool, and for an instance whose pool is away when it
starts the cause `Pool`, one Information line and one recorded occurrence per stretch of starts that met no pool, no
"requires restart" badge, no error count and no `plugin.load_fault`. An instance whose own create, start or describe was
running when its pool ended is not counted under the pool: it keeps its own text and cause, raises its
`plugin.load_fault`, counts in `reeve_plugin_errors_total` and backs off, and that is what a pool that keeps ending its
session mostly produces. The rule `PluginPoolRestarting` names the loop. While a pool ends its session again and again,
the pool's alert can clear and be raised again: the pool is published for a few seconds of every cycle, and a reconciler
pass that reads a report written in that window finds no instance waiting for it. Each raise notifies, so
`PluginPoolRestarting` is the steady signal of a crash loop, and the alert is not. The words in the log line, in the
health text and in the refusal of an assignment, "not connected", come from `PoolFailures`, and the Pools tab words a
pool "Connected" and "Not connected".

### A pool no replica hosts, on a clustered host

For a pool on a clustered backend the reconciler asks `ClusterPoolAbsence`, one rule in the application
layer that the alert job and the health view share. Its inputs are the roster's reports and `IPoolAlertFacts`
(`PoolAlertFactsReader`): for each pool, the pool's id, the creation of its row, its required process count and the number of enabled instances of the types assigned to it, and the pools this
replica hosts itself, the start of this process and `PooledPlugin.FirstDialWindow`. A pool is away when no counted
report lists it in `HostedPools`, this replica does not host it, and the first-dial window has passed, counted from the
later of this process's start and the pool row's creation (a pool with no row of its own in the report: this process's start). The reports are
those of the members whose state is `joining` or `active` and whose lease is valid, as for the host table, and this
replica's own report is never read: its sessions are. The alert is raised for every such pool whose required process
count is 1, whether or not an instance waits for it, and cleared, under the rule that clears `plugin.load_fault` (no silent replica, faults known), at the first pass in which a counted
report lists the pool. The text says "The pool '{pool}' is not available on any replica: no replica hosts it now. Plugin instances
waiting for it: {n}." where `{n}` is the number of the facts, and the alert's `replicas` metadata is an empty list. A
pool with a count of 0 raises nothing; the health view reads the pool as the cause of its instances either way. A host
change whose gap spans a run of the job raises the alert until the new host reports, and a report lags the host's session
by one or two status intervals, so an alert can open for a pool that was just admitted and clear by itself. A pass that
cannot read the roster or the facts is skipped and clears nothing.

The cause `Pool` of the health view reads the same rule for an instance of a pooled type on a clustered host: the
instance reads `Faulted` with the cause `Pool` and "The pool '{pool}' that runs this plugin is not connected. No replica
hosts it now.", when the pool is away and the report published for the instance says `Faulted`, `Unhealthy` or nothing.
A pool that is not away leaves the published report as it is, and a roster or a facts read that fails leaves the health
without the cause.

### Which replica hosts a pool

The `reeve` status section carries `HostedPools`: the pools this replica holds a live session of, each with the pool id,
the pool process's replica id, the time the session was published, the build and the running instances. An instance is its id and
its incarnation (a number of this replica's process, read together with the report's `ProcessId`), the plugin type id,
the contract names it exposes, the facts the other backends need (the discovery provider type, the onboarding kind and
display name, the plugin's version), whether its granted codes hold `HttpEndpoints`, and the loaded and the pending
build of the assembly it runs from (two SHA-256 values read from the host's memory, as the instance page reads them;
absent when the host knows none). An instance without the type id, the contracts or the grant flag comes from an older
report and is skipped by the readers, and one without the builds reads as not known. The facts are carried as the
instance reports them, each at most 2,048 characters, and the section has no cap of its own. For ASCII text, one
instance with typical facts takes about 300 bytes of the section's JSON without a build, about 360 with the loaded build
(the usual case) and about 420 with both; one with every contract and every fact short about 650, 710 and 780, and the
worst case, a type id and four facts of the full length, about 10.9 thousand and, with both builds, 11.0 thousand; a
character the JSON writer escapes (a non-ASCII character, or one of `<>&'+`) takes up to six bytes. Every report of this
build has the member, an empty list when the replica hosts nothing; a report without it comes from a build that does not
say. A pool in the grace after its session ended is not listed. The member holds free text only in the plugin type id,
the discovery provider type, the onboarding kind and display name and the plugin's version, each cut to 2,048
characters; the two builds are hex digests of 64 characters. The section reads this replica's memory only:
`LocalHostedPools` builds the list from the published pool replicas and the manager, and the section never touches the
database.

`IPoolHostTable` answers, per pool, which replica hosts it. It reads the replica roster and names a host from the fresh
report of a member whose state is `joining` or `active` and whose lease is valid; a fenced, draining, expired or unknown-state member names none. Among several
reports for one pool the latest `SinceUtc` wins, equal times going to the lower replica id. This replica is described by
its own live sessions alone and its own report is never read, so a report that lags behind a session that has ended
names no host. A roster that cannot be read answers "not known", which callers say instead of "no host". An entry
carries the host's replica id and process id, the pool process's replica id, the time, the build and the instances.

**The pool's host key.** The backend that publishes a pool replica also owns the cluster library's keyed resource
`plugin-pool-host` under the pool id, so a request for that key (`IOwnerRouter`, [the router](cluster.md#requests-between-replicas)) reaches the
host by the owner row in PostgreSQL rather than by a status report. `PoolHostKeys` creates the key as soon as the pool
replica is published and, every 2 s, for each published pool whose key this backend does not hold. The same 2 s pass ends
the key of a pool replica that is no longer published, so a pool in the grace after its session loses its key within 2 s
and a pool that moves has no owner for 2 to 4 s. A tenure that starts after the session ended is ended at once. The kind's adoption policy is `None`: the row of a host
that died waits for the next backend that publishes the pool, which takes it over by creating the key. Until then a
request for the key ends after the router's owner wait of 2 s as `not_pool_host`. The key does not decide admission:
[the host slot](#one-session-per-pool-the-slot-and-the-grace) does, and the key follows the admitted session. The
instance forward and the type forward (blocks, alerts, assignments) reach the host by
this key. `IPoolHostTable` and the status reports serve the pool list, the start rule, the texts of a refusal and the
table of remote instances.

### The instances of a pool another backend hosts

A backend that does not host a pool still answers for the running instances of the pool's types. `RemotePoolInstances` is
a hosted refresher on every clustered backend: once per `Cluster:StatusReportInterval` it reads the roster once, takes the
pool hosts by the counting rule above (this replica's own pools excluded, an instance that two hosts both report is not
known) and keeps the instances they list as a table with the time it was read. The accessors read this table and never
the roster. A read that fails keeps the last table; the table is "not known" once it is older than 45 s, and then no
accessor hands out a remote object. Until then a call forwarded during PostgreSQL trouble ends as the router ends it,
because the key's owner cannot be read; the table never stands in for it. The table lags the host by one or two status intervals, so an
instance that started at the host is not callable from the other backends at once, and one that stopped stays callable
until the next report. A backend that holds an adapter session of such an instance asks the session to reconnect when its
table first shows a new incarnation of the instance, so the snapshot of the new session follows the start by one or two
status intervals; a call for an instance that is gone ends `gone`, and the table forgets that host process, instance
and incarnation until a report names another one.

A remote object (`PooledRemotePlugin`) is built from one table entry and the pooled factory of the type, and the same
object answers every lookup while the entry's host process, pool replica and incarnation stay the same; a new host or a new
incarnation gives a new object. It exposes the capabilities of the entry's contracts, and none of the observation,
checkpoint or drain capabilities: the adapter telemetry and data-frame ingestors it exposes forward frames to the host, and
the observation of a pooled plugin is off. Its calls go through
the pool forward ([a call for a pooled instance goes to the host of its pool](cluster.md#a-call-for-a-pooled-instance-goes-to-the-host-of-its-pool))
and are mapped to the same exceptions a local call is, with the pool of the entry named in the texts. It is never in the
instance manager's running set: `IsInstanceRunning`, `GetRunningInstanceIds`, `GetPluginIncarnation`, `GetLoadedPlugin`
and `GetDeviceEventSink` do not know it, and it is never started, stopped or disposed into a pool. Which accessors answer
one, and when, is in [the checked accessors](constraints.md#a-running-plugin-is-dispatched-to-through-the-checked-accessors).

What a person, an automation or another plugin does with a running instance works from every backend through the forward:
device commands, resync, redescribe, the plugin's HTTP endpoint, views, navigation, the action list, the start and the end
of an action, diagnostics, onboarding, notification sinks and test notifications, the camera's media origin and plane
ingest, the WebRTC sessions of a viewer, the peer calls of a plugin (a remote instance whose contracts hold peer calls is
listed with the local ones, each instance id once), the REST reload of an instance (the host runs it, writes its audit
entries once and answers with its own replica id), the telemetry, discovery and data frames of an adapter session that
another backend holds, and the refresh of an OAuth token, which reads the refresh context from the host. A plugin's HTTP endpoint answers 404 at a
backend whose table holds an instance of the type without the `HttpEndpoints` grant, as at the host; a type no entry holds
is refused with `not_pool_host` while the pool is hosted by another backend. The menu of a remote instance (its views,
navigation and actions) is fetched by a forward of `plugin.menu` on its first read, which answers empty, and at most once
per status interval after; the list is a status interval behind. Diagnostics of a remote instance take the health from
the roster as the health view does. What only a local run has is left out: the start time and the assembly path are
absent, and the restart count reads 0. A redescribe on a backend that holds an instance only as a remote object answers not-owner and walks to the
peers, so the host's own walk runs it. The start of an action flow at another backend is relayed to the host, which owns
the flow ([flows of a pooled type](#flows-of-a-pooled-type)), and every later submit of it reaches the host as a submit of
any flow does.

### A clustered host and its pools

A pool keeps its session in one backend, and on a clustered host that replica is the pool's host. The
gateway admits the session on whichever replica the dial reaches, takes the pool's host slot there
([one session per pool](#one-session-per-pool-the-slot-and-the-grace)) and publishes the session; a dial to another
replica is refused `pool_hosted_elsewhere` until the slot is free. Every part of a pool's life is open on a clustered host:
deploying a pool, assigning a type, and the gateway. The Docker workload provider serves one backend only, so a
clustered host runs its pools with Kubernetes or the Manual provider.

- **The start rule.** The instances of a pooled type start on the pool's host only. On any other replica
  `PluginInstanceStartAttempt` answers `NotStarted(NotPoolHost)` when `IPoolHostRule` holds (the host is clustered and
  this replica holds no session of the pool) without a fault, a back-off, an overdue mark or a "starting" record, the
  recovery sweep leaves the instance out, and a move into such a pool stops the copy that ran here. A start that joined
  a start still pending on a replica that skips it when the session was admitted is answered `NotStarted` and waits for
  the next recovery sweep, at most 60 s. The rule reads the type's placement, not this replica's registry: a type placed
  in a pool that another replica hosts is held elsewhere on every other replica even when that replica did not load the
  type, so its sweep leaves the instance out and no local fault hides the cause, while the host, which holds no such
  exemption, still tries the start and records the outage when it fails. In-process types are never skipped. The host of a pool is read from
  `IPoolHostTable`, one or two status intervals behind the host's session ([which replica hosts a
  pool](#which-replica-hosts-a-pool)).
- **`not_pool_host`.** The entry points that need the pool's session, or a type-level call, on a replica that does not
  hold it answer the code `not_pool_host`, with the text from `PoolHostRefusals`: "{subject} runs in the pool '{pool}',
  hosted by replica '{replica}'", "which no replica hosts now" or "whose host is not known now", and "This replica cannot
  reach it (not_pool_host)." The assignment of a type has its own wording, with the same code: where no replica reports the pool it says so and what to do. The status of each entry
  point is the one it answered before: 400 for a device command, a resync and a test notification, 409 for a reload and
  for an assignment (with the forward codes of an assignment as below), 503 for a plugin's HTTP endpoint. A call for a running instance does not end there while the table
  names the instance: it is forwarded ([the instances of a pool another backend hosts](#the-instances-of-a-pool-another-backend-hosts)),
  and `not_pool_host` is what a backend answers that has no host, no readable table or no entry for it, what a forward
  ends with when no replica owns the pool's host key, and what the type-level calls that are not forwarded
  (verification) answer. The assignment of a type is forwarded to the host ([moving a type](#moving-a-type)). An alert of a pooled type is forwarded to
  the host and ends as `not_pool_host` only where no replica owns the pool's host key. A block is not forwarded: [any replica runs it](#a-block-reaches-its-pool-from-the-replica-that-runs-the-workflow). The configuration, options, repair and action flows of a pooled type are not relayed to the host: [any replica runs them](#flows).
- **A forwarded call that ends without a result.** `gone`, `not-host`, `host_fenced`, `not-admitted`, `build_mismatch`,
  `forward_not_taken`, `forward_too_large` and `not_pool_host` mean nothing ran, and each entry point answers them as it answers
  `not_pool_host`: 400 with the code for a device command, a resync and a test notification, 503 for a plugin's HTTP
  endpoint (413 for `forward_too_large`), 409 with the code for a reload, and "not available" for a peer call.
  `forward_failed` and an unconfirmed forward (a timeout, "forward unconfirmed") are answered as a failure or a timeout of a
  local pool call is at that entry point, except that a device command ending in `forward_failed` is recorded as timed out
  and answers 504 like an unconfirmed forward, because it may have run. A reload the host refuses as a local reload refuses (not found, being deleted,
  forbidden, not running) is answered as that local reload is: 404, 409, 403 and 409 without the code. A forwarded device command that
  carries an idempotency key replays safely; one without a key, an actor's command, may have run, like the other
  unconfirmed forwards. A forwarded assignment of a type is answered 503 with the code for `not-host`, `host_fenced`,
  `build_mismatch`, `forward_not_taken`, `forward_refused` and `forward_request_too_large`, and 504
  `assignment_unconfirmed` for `forward_failed`, `forward_response_too_large`, a timeout and an answer that cannot be read,
  because the host may have written the assignment. A forwarded assignment to a pool whose host key no replica owns
  is answered 409 `not_pool_host`.
- **The pool list.** `HostReplicaId` of the list names the host: this replica when it holds the session, otherwise the
  host that the table names. For a pool that another replica hosts, `Connected`, `Since`, `ReplicaId` and `Build` are the
  host's, and each instance's `RunningPoolId` is what the host reports. A table that cannot be read leaves the local
  view only where this replica holds every pool; otherwise the list is refused with 503 and the code
  `pool_hosts_unreadable`, because the local view would show a pool another replica hosts as not connected.
- **Network egress.** A clustered host takes `Plugins:Pools:EgressProxy` like any other, and each replica advertises its
  own address, because a binding's credentials are held in the memory of the replica that holds the pool's session. A
  pool is told the address of the replica that hosts it, and after a host move the address of the new host. A type whose
  effective grant includes `http.outbound` therefore runs in a pool on a clustered host. A replica without the section
  refuses the assignment of such a type to a pool, and its instances cannot start in one, with
  `egress_proxy_not_configured`.
- **A mixed fleet.** A build that is not this one refuses the dial of every pool with a 409, refuses to boot when the
  database holds a pool row, and reports the waiting instances of a pool as faults.
  The version gate cannot tell the builds apart, so no pool is created or assigned on a cluster until every replica runs
  this build, and the reconciler of this build ignores every `PoolsNotConnected` entry and reads the roster instead.
- **Outages.** The outage recorder records an outage for a failed start of an instance of a pool, on a
  clustered host, and for each instance whose restart after the loss of its pool is answered `not_pool_host`; a start
  at the replica that admits the pool lifts it, unless the host's queued outage record lands after the lift ([devices](device-model.md#a-down-plugin-instance-holds-its-sources-offline)). Other instances of a clustered host record an outage on a disable only
  ([devices](device-model.md#a-down-plugin-instance-holds-its-sources-offline)).

### Pools are not managed

A pool is deployed only through its request, as a Reeve application. The backend refuses to start while a
`Managed:Pools` section or a `Managed__Pools__` variable is present (`PluginPoolsOptions.LeftoverManagedPoolsText`), and
while `Plugins:Pools:Default:Token` or `Plugins:Pools:Default:RequiredProcesses` is set, in any of its forms, with a
text that says to remove them and deploy the pools in Settings > Plugins > Pools.

### Plugin files in a pool

A pool in a container of its own cannot read the backend's file system, so the backend does not send it the path of a
plugin's files and expects it to open them. It names a build to the pool, serves the build's files over the session on
request, and the pool keeps its own copy and loads from it. What follows describes the list of a build,
what a pool is told, the pool's directory and its fetch, what the first fetch of a large build does to the first use of
it, and the failure that neither side counts as a verdict on the build.

#### The file list of a build

`IPluginFileLists` lists the build of a pooled type: the build directory is the directory of the entry assembly, so an
entry under a framework directory lists that directory only. The list holds every regular file of the build below that
directory, as `PluginBuildDigest.Files` of the `Reeve.PluginPackaging` package enumerates them (the two files the host
writes itself left out, a link or an ambiguous path refused), with each file's path within the build, its length and
its SHA-256, and the entry's path. The digest of the list is the digest of the build's files that a signature covers
together with the manifest (`PluginBuildDigest.DigestOf` of the same package), and it is the value
`PluginBuildDigest.Compute` answers for the same directory: the package holds the rule, and the host holds none of it.
A flat build (no target-framework directory) that is its entry alone is signed over the entry's hash, not over a list,
and its list is that one file. A file's hash is kept per full path while its length and last write time are unchanged,
in this process only; the list and the hash of the entry assembly that keys a type's verification read the same kept
hash.

The files are enumerated again at every offer, and only their hashes are reused from one offer to the next, so a build
that did not change costs a directory walk. The list is refused with a `PluginFilesUnreadableException` when the
directory cannot be enumerated, a file cannot be read, the build holds no entry, a path is longer than 512 characters
(`PluginFilesLimits.MaxPathChars`), or the list serialized as it is sent is larger than 768 KiB
(`PluginFilesLimits.MaxListBytes`). The limit exists because a frame is at most 1 MiB, a count of files does not bound
the answer, and one write lock serializes frames, so a list that travels in one answer has to stay well below a frame; a
build of several thousand files cannot run in a pool and the text says so. No text of a refusal names a directory of the
host, and a text that names a file names it by its path within the build; the full path goes to a Warning log line of
the backend.

#### What a pool is told about a build and the two calls that serve it

`PoolFileOffers` decides what a pool is told about a build. The request that names a type's assembly (the describe, the
scope grant, the instance create) takes the assembly from it. The offer is the entry's
path within the build and the digest of the build's file list; the backend lists the build, keeps the list under the
replica's id and the digest together with the type id, and logs at Information, once per digest and replica, the pool,
the type, the number of files, their bytes and the digest. Which pools fetch is decided there and nowhere else. The
offers are state of this process: they are dropped when the replica's session ends, and a new session of the same
replica is served nothing until the build is offered to it again.

A pool reads an offered build with two calls, `plugin.files.list` and `plugin.files.read`. Neither carries a binding,
because a describe runs before any binding exists, and neither goes through the binding check of the other host calls:
the rule is that the backend named the build to that replica. A request names the type id and the digest, and `read`
a path in the build and an offset.

| Call | Answer | Bound |
|---|---|---|
| `plugin.files.list` | The offered list: path, size and SHA-256 of each file | The type id and digest must match an offer made to this replica, else `plugin_files_not_offered` |
| `plugin.files.read` | At most 256 KiB at the offset, and whether the file ended there | The same match; the path must be in the offered list (compared ordinally) and the offset between 0 and the listed size, else `plugin_files_not_offered`; a file that is gone or cannot be read is `plugin_files_unreadable` |

A type id longer than 512 characters, a digest that is not 64 lowercase hexadecimal characters and a path longer than
512 characters are refused with `plugin_files_not_offered` before any lookup. A path from the pool is looked up in the
offered list and never joined to a directory, so `..`, an absolute path and the name of a file the host wrote into the
directory are not in it. The two calls answer no directory of the host: every answer is built from a file's path within
the build, its size and its hash, and a refusal that names a file names it by that path. A refusal is logged at Debug
only; the backend's log names the full path of a file that cannot be read.

#### The pool's directory for plugin files and its fetch

`PoolFileDirectory` resolves the directory of a pool as `reeve-pool-files/{pool id}` below the value of
`REEVE_POOL_FILES_DIR`, which a pool must set and which the pool application sets to its `files` volume,
`/var/lib/reeve`. Before its first dial the pool host deletes that directory with
everything in it and creates it, for its owner only where the platform has file modes; it touches nothing beside it, so
a directory shared with other files loses only that folder. It refuses to start, with exit code 2 and a line on standard
error that names the directory, when the directory or the folder `reeve-pool-files` is a link, or cannot be prepared. A
directory is emptied at the start of the process and at no other time: an uninstall, an update and a release leave what
was fetched, and the process ends with its session, so the files of a version stay until the next start of the pool. A
second process started on one directory empties it, and the first then refuses its next load by the check below; one
pool process uses one directory.

`PoolPluginFiles` fetches a build the backend offered, by the type id and the digest it was told. The first caller
starts the fetch and callers that arrive meanwhile share it; each waits with its own token, so a caller that gives
up ends only its wait, and the fetch goes on until it ends or the session does. A fetch that failed is forgotten and
the next caller starts another. The fetch calls `plugin.files.list`, refuses a list that is empty, holds a path twice,
a negative size or a path that is not relative, `/`-separated, free of an empty, `.` or `..` segment, a backslash and a
control character, at most 512 characters and inside the directory when resolved, and then reads each file with
`plugin.files.read` from offset zero, one chunk at a time, into `{guid}.partial`. A chunk that is empty without ending
the file, more bytes than the listed size, another size at the end or another SHA-256 fails the fetch and removes the
partial directory; a complete one is renamed to `{guid}`. A directory on disk is named by a fresh GUID and never by a
type id or a digest. Every call has the deadline `PoolDeadlines.Call` and the normal class, carries no owner and no
binding. Every failure, the pool's own and the backend's refusal as the pool read it, is a call failure with the code
`plugin_files_unavailable`, which is no verdict on the build.

A request that names an assembly carries the digest of the build, and its assembly path names the entry within the
build. The three loads of the pool host read the fetched copy, and a request without a digest is refused with
`plugin_files_unavailable`:

- A describe awaits the fetch with the call's token, then checks the copy and describes the entry of the copy in a load
  context of its own.
- An instance create awaits the fetch before it builds the instance's host services, checks the copy right before the
  load context is opened on the entry of the copy, and leaves no slot when the fetch or the check fails.
- A scope open awaits the fetch before it creates the scope's services and before it takes the type host's lock, so a
  failed fetch leaves no scope and no context, and an open that waits for a fetch holds up no other open. Under the
  lock, an open whose build has no context, because its grant names another build, loads that build and checks the copy
  under the lock, as the load itself runs under it, so the check of a large build delays the opens of other types for
  the time of one hash. The check covers every listed file and every file present in the build's directory when the pool
  loads the build ([known limitations](security/known-limitations.md#a-native-plugin-is-not-contained)).

A failed fetch, a path that is not listed and a failed check each fail the call with `plugin_files_unavailable`. The
type host's lock is never held while a fetch is awaited.

The fetched build answers the full path of a listed path and refuses one that is not listed, and `Check` hashes every
listed file again: a missing file, another size or another hash fails with a text that names the file by its path within
the build and says to restart the pool, and a copy that cannot be read in full fails with a text that says to restart
the pool. A file in the directory that is not listed fails with a text of its own: it names the file, says that it was
written there after the fetch and that a pool runs a plugin only from the files of its build,
and says to use a release that does not write beside its assembly. A restart of the pool fetches a clean copy, which the
text says last. The pool neither deletes the file nor the directory, and it does not fetch the build again. The pool
host logs at Information a fetched build (the type, the number of files, their bytes, the time and the name of the
directory) and at Warning a failed fetch or check (the type and the reason); no line holds a token or a path of the
backend, and none names a directory but by its own name.

#### The first fetch of a large build

The fetch runs inside the call that needs it and no budget changes for it. A start holds the describe and the create in
one budget of 30 s, and a describe has the budget of 30 s, so the first use of a large build can overrun. A describe
that overran is `pool_not_answering` for the request that assigns a type and a failed start for an instance; the fetch
is not cancelled by it and goes on until it ends or the session does, so the next attempt finds the directory and the
use succeeds. The first start of a large build in a pool can therefore fail once and succeed at the next attempt of the
recovery back-off. An update whose judgement in the pool overran stops the old copy before the new one can start,
because the reload goes on after a failure that is no verdict, so the instance is down until that attempt. The backend
lists a build before the budget of the describe starts, so hashing a large build is not read as a pool that did not
describe.

#### What `plugin_files_unavailable` means

A failure of the pool's fetch, or of its check of the fetched copy before a load, answers the call code
`plugin_files_unavailable`, with a text that says what failed and, for a copy that no longer matches its list or cannot
be read, to restart the pool; for a file that is not in the list the text says that the file was written after the fetch
and to use a release that does not write beside its assembly. It is no verdict on the build: nothing is kept, no refusal
is recorded, no part of the type is withdrawn. A request that assigns a type answers it as `pool_not_answering` with the
text, a start that meets it is a failed start like any other, a scope open fails the use that asked, and a block fails
with a failure whose text starts with the code ([the pool verifies a type before its first
use](#the-pool-verifies-a-type-before-its-first-use)). A build that the backend cannot list is not this code: it is the
`PluginFilesUnreadableException`, which no call carries.

### What a pool does not do

- The backend does not run the pool process itself: the workload provider runs the pool's workload and starts it again
  after every exit. The image starts no init process and the pool's workload adds none
  ([plugin pools](../operations/plugin-pools.md)).
- No readiness or liveness check of the backend reads a pool, and there is no metric beside `reeve_pool_restarts_total`, no dashboard
  and no route for one pool. The pool's name has no request that changes it, the list is not paged, and an issue with the
  cause `Pool` carries no pool id (the Pools tab shows every pool with its state).

## Flows

Configuration, options, action and repair flows are multi-step interactions between an operator, the host and
a plugin. Their answers live in Redis, and a plugin may keep a flow's work in memory.

### A flow runs on the process that started it

Every flow records the process that started it: replica id plus an id drawn at process start. A submit that
reaches another replica is forwarded to that process over the cluster library's member ask, run there, and its
HTTP answer returned unchanged. When the owner no longer runs, the replica that receives the submit adopts the
flow by a check-and-set against the stored flow, so there is one adopter per former owner. A step write, and
the end a step's outcome causes, succeed only while the writing process is the stored owner, checked in the same
transaction, so an owner whose flow was adopted carries out nothing of its result. Liveness is the owner's
member row in PostgreSQL, not Redis.

A plugin may hold per-flow state in memory, and treats a submit for a flow it holds nothing for as a fresh
start. An owner that is stopping, fenced or not yet serving, and a roster that cannot be read within 2 seconds,
answer 503 `FLOW_OWNER_BUSY`, which the web application retries; an owner that took the submit and did not
answer in time answers 504, which nothing retries, because the step may still complete. A stopping replica
starts no new submit and finishes the ones it has taken for a quarter of the shutdown timeout before its
services stop. A cancelled submit keeps its flow.  Without this rule, under round-robin balancing, a polling
step landing on another replica would start the same work twice.

### A flow's end is claimed once in Redis when it is decided

Every end of a flow, the plugin's own Finish and Error included, first writes the flow's end claim with
set-if-absent at the moment it is decided and before any other host work; the end that wrote it is the flow's
end, and one that loses does nothing. A winning end that is not the plugin's own is delivered to the plugin
after the request answers, by a host-lifetime runner that asks the flow's owner process through the replica
request relay and calls the plugin locally on any answer but "done". A second set-if-absent key, the call
claim, keeps a fallback from repeating a call the owner started; each call is bounded by
`ConfigFlow:EndHookTimeoutMs`. Expiry is recorded, not observed: every write of a flow's state also writes its
deadline into a Redis sorted set (`configflow:deadlines`), and the reconciliation leader sweeps the due entries
in bounded batches, taking the end claim as `Expired`. State is deleted only after a claim. Native commands
order the ends, with no server-side script ([constraints](constraints.md#redis-runs-no-server-side-code)).

The end hook is best-effort and at most once: a notice not yet delivered when the host stops, a sweeper down
for longer than the state's backstop TTL, or a flushed Redis tells the plugin nothing, so a plugin keeps its
own deadline. The hook may run on a replica that holds none of the flow's in-memory work, so a plugin stops
that work through something shared. How a plugin implements the hook is in
[the flow end hook](../development/flow-end-hook.md).

### A client-supplied secret is a generic `ClientValue` step

A flow asks a capable client for a secret with a `ClientValue` step and gates itself with `RequiredClientCapability`.
The answer is the single field `value`; the host encrypts it at rest, decrypts it only for the plugin's submit and never
logs it. The host knows no kind and no capability, and it refuses a submit that is not exactly one non-empty `value`
before calling the plugin. A kind is a string the plugin and the client agree on, declared in no SDK, and a client lists
a flow only when it supports its capability; the web client supports none. Repair flows keep their answers in plain
text, so they refuse the step. A plugin that uses the step declares the SDK version that introduced it as its floor.
The plugin SDK has no protocol-specific interface, because it would put one protocol with one implementer into the SDK
and open a second route for secret input. Authoring detail: [client value flows](../development/client-value-flows.md).

### A flow slot is the flow's id in a set, not a counter

A user's config-flow budget is a sorted set at `configflow:user:{userId}:slots` whose members are flow ids and
whose scores are reservation times. Taking a slot is one `MULTI`/`EXEC` that adds the flow's id with `ZADD NX`,
counts the members with `ZCARD` and sets the key's TTL; a count over the cap removes the id again and refuses the
start. Releasing is `ZREM` of that id. A repeated reserve or release is therefore harmless, and nothing is compared
before the write, so no `WATCH` is needed. Reconciliation adds a slot for an active flow that holds none and drops a
slot whose flow key is gone; it is safe to run twice. A release that faults costs the slot for a grace of
`max(2 minutes, 2 × the reconcile interval)` plus one interval.

### Repair flows reuse the flow step contract with their own store

A repair flow is started from an issue, not from an instance, and creates no plugin instance at its finish, so
it reuses the configuration-flow step contract but keeps its own session store. Sessions are shared across
replicas with a 15-minute sliding TTL, and writes and removal are atomic against the recorded owner. Answers
round-trip through Redis as JSON elements. User-facing behaviour: [repairs](../reference/repairs.md).

### Flows of a pooled type

The orchestrators of the configuration, options, repair and action flows reach plugin flow code through `IPluginFlows`
and never call a plugin themselves. The registered implementation, `PluginFlows`, is a router over two others:
`InProcessPluginFlows` runs the code of a type whose factory is not pooled in place, and `PooledPluginFlows` runs it in
the pool through
[type scopes](#a-type-scope-is-the-pools-home-of-code-that-is-not-an-instance). Everything else that a flow does stays
in the backend: navigation, the step check, the rules for client values, the encryption of answers, the OAuth 2.0
exchange, the timeouts, the audit and the flow's state.

A member keyed by a plugin type (configuration start, submit and ended, repair start and submit) goes to the pool when
the registry's factory of the type is a `PooledPluginFactory`, the rule that decides every lane
([a pooled type starts through the pool](#a-pooled-type-starts-through-the-pool)); a factory a host
registers itself runs in the backend. The router reads the registry and nothing else: the assembly path, the version
and the declaration of the scope come from that factory. A member keyed by an instance (the action list, and the
start, submit and ended calls of an action flow) goes to the pool when the instance's plugin is a pooled plugin. An
action submit for an instance that is not running answers `NotRunning` without opening a scope, and one whose type has
no pooled factory in the registry fails with an `InvalidOperationException` that names the type.

**Any replica runs the flow.** A flow of a pooled type keeps its work in the pool, in the type's factory, so the backend
that receives a start or a submit runs it, whichever replica started the flow
([the relay](cluster.md#flows-of-a-pooled-type-run-on-any-replica)). A start is never relayed. A submit that arrives at a
replica other than the flow's recorded owner takes the flow over by the check-and-set that adopts a flow whose owner is
gone, then runs. The replica opens the scope of the call through `ITypeScopeGrain`, whose key is the type id and the
binding's id, so no two calls share a scope. `Open` carries the binding, the subject (the pending instance of a
configuration or options flow, the instance of an action or repair flow), the grant of the restricted host services and the
replica's id, so the pool's host calls of the step return to the replica that issued it. `Close` names the binding and
ignores another one, and the grain deactivates after it. The call goes to the grain by the binding, and a scope that was
never opened, or that came back empty after its silo restarted, answers `NotRunning`. An open the backend could not
confirm (a deadline, a lost connection, a caller that gave up) is closed in the pool by its binding. The assembly of an
open flow scope counts as in use, so the pruner keeps its directory.

The first scope this replica opens for a build in a pool asks the pool to describe the type, and the backend judges the
description against the manifest's declaration as it judges the description an instance start carries
([type verification](#a-pooled-type-starts-through-the-pool)). A refusal, or a pool that cannot load the type for a reason that
judges the build, closes the scope and fails the call as a verification failure, and the refusal is kept as for an instance.
A build that passed is not described again for the scopes after it on that replica.

A plugin call is one scope: the backend opens it with the plugin type id, the installed assembly, a subject id and the
host services of the call, makes the call and closes the scope, whatever the call did. After an answer the close is
awaited. After a call that failed, timed out or was cancelled the close runs in the background and its failure is
logged, because the pool answers a close only once the scope's running calls have ended or
`PoolDeadlines.ScopeCloseWait` has passed, and then its disposals have ended or its 25 s teardown clock has ended, and
the caller does not wait for that. Whoever built the host services still owns and disposes them.

| Call | Host services of the scope | Subject of the scope |
| --- | --- | --- |
| Configuration start | none (a grant with no facade and no egress) | the caller's subject |
| Configuration submit | the context's host services | the caller's subject |
| Configuration ended | none | a new id |
| Repair start | none | the instance id |
| Repair submit | the context's host services | the instance id |
| Action submit | the context's host services | the instance id |

A start and an end hook take no host services, so their scope grants nothing a plugin could use.
Action start and action ended use no scope: they are calls on the pooled plugin of the instance, with its owner, and
only for an instance whose `plugin.create` answer named the `actions` contract; for an instance without it a start
answers `NoFlows` and an ended call does nothing, each without a call. The action list is read from the instance's menu
and is empty when the menu has none.

Every scope of a flow is opened with the assembly of the registry's factory of the type, which is the one the catalogue
chose at boot or a hot install registered, and never with the assembly an instance runs. This is the backend's choice.
An open for another build makes the type's current context superseded, and the pool retires it once nothing claims it,
which would discard the memory of every open configuration flow of the type and load the assembly again at each call. An
action submit never reads the scope's type context, since its flow object is the running instance's, so the hash and the
path it opens with only have to be the ones every other call uses. The consequence is that, between the install of an
update and the restart of an instance, a repair of an instance that is not running in the pool, or whose factory
publishes no repair flow, runs the repair code of the new version, and a repair of any other running instance runs the
repair code of the version that instance runs.

A call made through a scope carries the owner `PoolOwners.TypeWork(<type>, "flow")`, so the flow steps of one type have
16 places of their own and do not wait behind the type's other scope work, and the flow steps of all types together hold
at most 32 of the pool's 48 places. The calls on an instance carry the instance's owner. The deadlines are
`PoolDeadlines.Call` (30 s) for the starts and the ended calls, and `PooledDeadlines.Over` of the orchestrator's bound
for a submit: the larger of `PoolDeadlines.Call` and the bound plus `PooledDeadlines.Slack` (10 s), so that the
orchestrator's own timeout answers first. `IPooledScopes.OpenAsync` waits for no replica ([the paragraph that begins "A
scope open waits for no replica"](#the-manifest-holds-the-declaration-of-a-native-plugins-code)), but the flows still
run the open under a token that is also cancelled at the member's deadline, and the call that follows carries the same
deadline. When that token fires during the open and the caller's own has not, a start or an ended call fails with the
pool-not-running failure and a submit answers `Retry`, because nothing ran. The caller's token cancels the open and the
call, and a cancelled call closes its scope in the background. A call that reaches its deadline fails with a
`TimeoutException`, never with a cancellation the caller did not make.

When the replica is lost during the open of a submit or between the open and the answer (a `session_ended` failure, or
the scope's `Ended` token), the submit answers `Found` with the result `Retry("The plugin's process restarted. Submit
this step again.")`. The flow is not ended, the answers the backend stored survive, and the next submit works once the
pool has connected again. The open does not wait: with no live replica it ends at once with the pool-not-running failure
and the flow answers its loss answer, so a submit answers `Retry` at once. A start, an ended call and every other
failure are thrown, and the orchestrators' existing paths handle them. Pool loss between steps needs nothing, because
the backend holds the flow's state, not the pool.

The pool's refusals become the seam's lookup answers. `capability_missing` becomes `NoFlows`, `flow_unknown` becomes
`UnknownFlow` and, from an action target, `instance_unknown` becomes `NotRunning`; a null step from a configuration
start becomes `NoStartStep`. An action start answers only `NotRunning`, `NoFlows` and `UnknownFlow` besides `Found`. An
ended call swallows every one of these. A step id the plugin does not know is the plugin's own answer and arrives as a
result.

A step id or a poll step id that a pool answers longer than `PoolCallLimits.MaxErrorMessageLength` is refused as a
malformed answer naming the member, because the backend stores and logs step ids and cutting one would break the step
check.

The answers of a step cross as JSON. An answer value that is a `string`, null or a `JsonElement` crosses as itself; any
other CLR type is refused with an `InvalidOperationException` that names the key and the type and never the value. The
pool's answers come back in the shapes the SDK has: the enums are mirrored by name in both directions and a value
without a mirror is refused. A final configuration is rebuilt into a new dictionary: a string, a boolean and null as
themselves, a number that reads as a 64-bit integer as a `long` (a `decimal` the plugin wrote without a fraction among
them), any other number as a `double`, and an object or array as a `JsonElement`. A result that lacks the member its
kind needs, or an OAuth 2.0 endpoint that is not an absolute URI, is refused as a malformed answer
(`PooledCallFailures.Malformed`, code `malformed_response`) that names the member and no value. A step's secrets, the
client secret of an OAuth 2.0 definition and the answers among them, are carried and never logged or printed.

## The plugin authoring tool

`reeve-plugindev` is the author's command line (`watch`, `test`, `validate`, `deploy`, `pack`, `declare` and
`observe`). It ships with the SDK, and its source, reference and architecture are in
[the SDK repository](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md). It runs the SDK
libraries the host runs, the manifest reader, the build digest and signature payload, the SDK floor rule and the
deployment parser, so a check the tool passes is the check the install makes. What the platform owns is the other half
of those checks: the host reads the manifest with the same reader, judges the floor with the same rule, verifies the
signature against its trusted keys and refuses what the tool cannot know, such as a `declared` section that differs
from the code in the pool. [The plugin authoring guide](../development/plugin-authoring.md) describes the manifest and
the release flow from the platform's side.
