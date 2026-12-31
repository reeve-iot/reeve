# Plugin installs

How a plugin type is installed, updated and removed, what a person sees while that runs, why an install can be refused,
and where the plugin's files are. The plugin model is in [plugins](plugins.md), packaging and signing in [plugin
distribution](plugin-distribution.md).

## Three independent states

A plugin type is in three separate states, and they can disagree:

- Installed: cluster-wide and durable, a row in `integration.plugin_installations`. It survives having zero instances.
- Offered: what each replica makes of that row. A replica judges the manifest stored on the row and offers the type, or
  refuses it with a reason ([every replica reads its plugin types from the installation
  records](../architecture/plugins.md#every-replica-reads-its-plugin-types-from-the-installation-records)). It needs no
  file of the plugin for that.
- Instances: the configured rows in `plugin_instances`, zero or more per type.

Installing a plugin creates no instance. Install adds the type (the stored artifact, the installation record and the
permission grant) and stops there. The operator adds instances afterwards from Integrations, and a type can stay
installed with zero of them indefinitely. The install dialogs create the first instance themselves, as a second call
after the install commits, so the two steps can fail independently. An install that succeeds followed by a create that
fails leaves the plugin installed without an instance, and the dialog reports exactly that.

### What an install request means

`POST /api/plugins/repositories/{id}/install` requires `integrations.manage`:

| The type | The request | Result |
|---|---|---|
| has no instance | names no instance | a first install: the installation record, the grant and the artifact |
| has instances | names one of them (`instanceId`) | an update of that instance; its configuration, deployment parameters and adoptions apply to it |
| has instances | names no instance | refused with `instance_not_named` (400), whatever else the request carries |
| any | names an instance of another type, or none that exists | refused with `instance_not_found` |

A new instance of an installed type is made through create-instance, never through install. Auto-update names the type's
oldest instance, and so does its approval, except for a release with a deployment: that approval names the instance the
type's workload update review picks, which is the oldest instance holding workloads, or the oldest instance when none
holds any.

The optional `poolId` names the pool a type is placed in when it has no placement; without it the default pool takes the
type. A type that already runs in a pool keeps it.

### Instances and their configuration

Configuration defaults are applied by the server. The dialogs render the manifest's `configSchema`, which a plugin may
omit, while the create validates against the loaded factory's schema, which only the server has. A required field the
request leaves out is filled with the factory's declared default before validation; a value sent blank is the operator's
and is still refused, and an update is never filled, because it replaces a configuration the client already holds.

After a replica registers a version, it best-effort migrates the type's stored settings, including those of disabled
instances. A later registration or boot retries rows a failed pass could not migrate. Before creating an instance, the
host also performs a blocking per-instance migration: it locks the instance and settings rows, verifies ciphertext
before commit, and records the sensitive names for stale replicas. A failure leaves that instance stopped and faulted;
its pool's supervisor
retries the start. Sensitivity comes from the factory schema, so a field collected only by a configuration
flow must also be declared there. An already-running older factory keeps its in-memory configuration until reload; the
newer factory protects stored settings before its next create.

Deployment parameters come only from the caller. The wizard's create carries the parameters its Parameters step
collected. Integrations → Add instance sends none, so an instance added there resolves the author's defaults. When the
install recorded consent for another posture (Matter installed on an operator network, say), the consent enforcer
refuses that instance's workloads until they are covered.

A deployment-bearing plugin deploys no workloads until its first instance exists. Workloads belong to an instance and
are created with it, not with the install. Installing such a plugin therefore starts no container, and the wizard's
Deploy step streams the workloads of the instance it just created.

Deleting the last instance of a plugin does not uninstall it: the installation record stays, so the marketplace keeps
reporting it as installed at its version instead of offering "Install" again, and so do the grant and the recorded
consent, so the next instance deploys without asking again. Only a type with no installation record, a development
build, loses them with its last instance.

## One operation per install

Every install, update and uninstall is one row in `integration.plugin_operations`. A type has at most one open
operation. A second one answers 409 `install_in_progress`, naming the time the first one began, and creating or deleting
an instance of the type answers 409 as well. Other types are not affected. The five latest ended operations of a type
are kept. `GET /api/plugins/operations` answers the latest operation of each type.

A request for a repository, release, manifest or type id that cannot be installed at all is refused before an operation
exists. Every later refusal is recorded on the operation as `Failed`, with the reason code and the text the caller gets.

| Phase | What happens |
|---|---|
| `Installing` | The checks of the request and the release, the download with its hash, signature and declaration checks, and the put into object storage. An uninstall stays in this phase until it ends |
| `CheckingInPool` | The pool the type runs in, or is placed in, describes the new build, and the answer is compared with the manifest's declaration |
| `UpdatingContainers` | Only for an update of a plugin whose instances have containers: the workload update runs ([updates that change containers](#updates-that-change-containers)) |
| `Done` | The version is installed |
| `Failed` | The operation ended with a reason; the version before it stays installed |

A build the pool refuses fails the operation with the pool's code and text. A pool that does not answer fails an update,
and lets a first install continue. A release whose manifest names no build for this runtime is not asked about.

After the check, one database commit writes the submitted settings, the grant, the pool placement, the consent and the
installation record. Until then nothing has changed, and an operation that was closed in the meantime makes the commit
fail (`operation_ended`). The steps before the commit have 10 minutes and do not stop when the browser goes away. After
the commit nothing stops the rest: this replica refreshes its types, judges the installed version and cleans up [older
versions](#version-retention).

What the install answers when this backend cannot offer the version it just installed is in [the table of an install's
outcome](../architecture/plugins.md#an-install-reports-why-its-version-is-not-offered).

### What a person sees

The plugin's card, the cards of its instances and its marketplace page show the operation and read it again every 3
seconds while it is open, so every browser and every replica shows the same state.

| State | Text |
|---|---|
| `Installing` | "Installing 1.3.0", or "Uninstalling" |
| `CheckingInPool` | "The pool checks the build" |
| `UpdatingContainers` | "Updating the containers", with the link *View the update* |
| `Failed` | "Installing 1.3.0 failed: …" or "Uninstalling failed: …", with the reason. It stays until the next operation of the type. The version before it stays installed, except after `update_last_step_failed` |
| `Done` | Nothing; the new version is shown |

While an operation is open, the install, update, version and uninstall buttons of the type are disabled with the title
"An install, update or removal of this plugin is running."

### An interrupted operation

An operation belongs to the replica that began it. When that replica stops or crashes before the operation ends, the
[plugin upkeep](#the-plugin-upkeep) closes it as failed with the code `interrupted`: "This operation was interrupted before it
ended. Nothing is half installed. Start it again." That happens within about a minute and a half after the cluster
drops the replica, or within about half a minute after the replica runs again, whichever is sooner. Nothing is resumed,
because the version is written in one commit: either it is installed or the previous one still is. An update that had
reached its containers is not interrupted: another replica goes on with it.

An interrupted uninstall says "If the plugin is still listed, uninstall it again." When the uninstall had already removed
the records, the type is gone from the list and only its stored artifact can stay behind in object storage.

## Updates that change containers

An update of a plugin whose instances have containers does not install the version at once. The install stages a
workload update, the operation moves to `UpdatingContainers`, and the request answers 201 with the id of the update
(`workloadUpdateIntentId`). The [workload update](../architecture/workloads.md#updates) replaces the containers, waits
for their health, and then commits the version. From that commit on there is no way back; every replica loads the
version from the database by itself. The operation is `Done` when the update has ended.

An update that does not get that far puts the previous version back, and the operation fails:

| Code | What happened |
|---|---|
| `update_rolled_back` | The new containers did not become healthy. The version before the update runs again |
| `update_rollback_failed` | The new containers failed and the previous ones could not be put back. Open the update's page and repair the deployment |
| `update_abandoned` | An operator abandoned the update |

When the new version is installed and only the last step of the update failed, the operation fails with the code
`update_last_step_failed`: the new version runs. Open the update's page and check the deployment.

An error after the containers' update has started does not end the operation. The request answers with the error, and the
[plugin upkeep](#the-plugin-upkeep) ends the operation with the result of the update.

When more than one instance of the type has containers, one update covers all of them. The selected instance is first
and receives the submitted parameters; the others keep their stored parameters. The instances are updated and checked
one after the other, and the plugin's version commits only after every one has passed. Abandoning before that rolls all
of them back. The update's page shows a waiting instance's `stage.params` detail, and its confirmation says the whole
group is rolled back. No new instance of the type can be created meanwhile.

### What an install answers while an update may be running

The answer is decided from the recorded version of the requested repository, the running workload update and its target,
and whether the request carries deployment parameters or adopted resources. A request that arrives while the operation
itself is open answers `install_in_progress` before any of this.

| Recorded version (this repository) | Running workload update | Request | Answer |
|---|---|---|---|
| not the requested one | none | any | a new update is staged |
| any | one, to the requested version | parameters equal | the request joins it and returns its id |
| any | one, to the requested version | parameters differ | refused, `update_already_in_progress` (422) |
| any | one, to another version | any | refused, `install_in_progress` (409): try again once it has ended |
| the requested one | none | the version alone, or parameters the workloads already hold | 201 with no update id; nothing is staged |
| the requested one | none | other parameters, or adopted resources | refused, `install_in_progress` (409): the retry applies them in place |
| the requested one, but from another repository | none | any | a new update is staged (a source switch, which the operator acknowledges as `source_repository_changed` first) |

### How the signature verdict survives a container update

The version commits later than the install, and from whichever replica leads the workloads by then. That replica
verified nothing, so it has no verdict of its own to record.

The install that downloads and verifies the artifact therefore stages its verdict on the installation record against the
exact version it describes (`StagedSignatureVersion`). The commit adopts it only when it lands on that version, and
records `Unknown` otherwise. A verdict is never carried across a version move.

The verdict is more than a badge. The update anomaly detector reads it as the previous install's signature state, so a
record stuck at `Unknown` would disable the critical `signature_dropped` and `signing_key_changed` anomalies for the
plugins that take this path.

### A staged update holds its grant until it commits

An update that changes containers writes the new grant when it stages the workload update, because the update's consent
checks read it, but the version moves only at the commit. The grant row therefore keeps a restore point
(`update_restore_point_json`) next to the grant: the installed version it was taken under, the version being staged,
when it was staged, the grant and the consented deployment profile in force before it, and what the staging wrote. While
the installed version is unchanged, a new staging keeps the grant from before the first staging as the one to restore,
and moves the staging time, so only updates of the new attempt are judged. Reading the grant of the installed release
(an approve, an unattended auto-update) takes that prior grant while a restore point is pending, not the staged one.

A restore point applies only while the version it was taken under is still the installed one and the staged version is
not; any other installed version drops it. It is settled in one of these ways:

- Committed. The commit records the version on the grant and drops the restore point; the new grant stays.
- Never started. When the install wrote the grant but no update was started, the install puts the grant and the previous
  restore point back before it returns, and audits `plugin.permissions.restored` with outcome `not_staged`.
- Ended without committing. The [plugin upkeep](#the-plugin-upkeep) looks at every restore point every 15 seconds. While
  any workload update of the type is open, the restore point waits. After an update that was rolled back, abandoned or
  whose rollback failed, the grant from before the update comes back, audited as `plugin.permissions.restored` with the
  outcome, and the workload consent is enforced again. A restore point with no update found is restored the same way,
  with outcome `NotObserved`: when the upkeep ends the operation that staged it, or after an hour when no operation of
  the type is open.

The settle locks the grant row and decides on what it reads under the lock. When the grant no longer holds what the
staging wrote, the restore point is dropped and the grant kept; an owner's edit drops the restore point outright. The
consented deployment profile of an update of a single instance goes back on the same condition: only while it is still
what the staging wrote.

A rolled-back approved auto-update is restored like any other. The next pass retries the release from the restored grant
and parks it again for the same anomalies, so it needs a new approval.

## Auto-update and permissions belong to the type

Both are properties of the artifact, so both are addressed by the plugin type and are readable and writable while the
type has no instance at all:

- `GET`/`POST /api/plugins/types/{pluginTypeId}/auto-update`, plus `/approve` and `/reject`. Two instances of one type
  cannot sit on different versions, so there is one subscription and one decision per type. `/approve` and `/reject`
  take `{ "version": "<parked version>" }`: the version the caller reviewed. When another version is parked by then (a
  sync pass parked a newer release, or a second tab decided first), the call is refused with 409
  `pending_version_changed` and nothing is installed or skipped, so a decision never applies to a version whose changes
  were not shown.
- `GET`/`PUT /api/plugins/types/{pluginTypeId}/permissions`. The grant is keyed on `(repositoryId, pluginTypeId)`; the
  route takes the type id.

The subscription does not end with the last instance; only an uninstall deletes it. The sync pass also evaluates a type
that has no instance.

A permissions read for an id nothing on this host knows (no release declaring it, no registered factory, no installation
record, no instance) is a 404 rather than a panel showing an empty requested set, which would read as "this plugin asks
for nothing".

An installed plugin's grant identity and requested set come from its installation record. Release rows go with their
repository and can be yanked; the record outlives both. A type with a record runs under that record's repository, asking
for what the installed version's manifest asked for (the record's snapshot, else its own version's release row when
there is no snapshot; the factory's declared set when neither is readable), so the operator's narrowed grant clamps it
whatever became of the catalogue. A type with no record that this host offers is a development build: it requests what
its loaded build declares, and a stored grant row of a development build, when there is one, still clamps that. A
catalogue release that declares the same type id never takes it over, so a later sync neither withdraws its grant nor
hands it the grant of another repository. A type with no record that this host does not offer takes its identity and
requested set from the release that declares it, which is what the permissions panel shows before an install; with no
such release it requests nothing. The start-time and reload-time compatibility judgements and the update feasibility
gate read the same snapshot.

Approving a parked update for a type with no instance requires `workloads.approve` when the candidate declares a
deployment. The escalation diff the approve consults is addressed by instance, and an approve records the consented
deployment profile, so a diff that cannot be computed is never treated as an all-clear. A candidate with no deployment
section cannot escalate host privileges and needs only `integrations.manage`.

### How an automatic update runs

The sweep runs after each repository sync ([sync](plugin-distribution.md#sync-rate-limits-and-removal)) and installs
through the same operation as a person. Which releases it takes and which it parks is in [plugin
distribution](plugin-distribution.md#auto-update-parks-rather-than-installing-an-anomaly).

It waits when the type is busy. An open operation of the type, an install that answers `install_in_progress` and a
plugin pool that does not answer (`install_pool_not_answering`) are logged with the reason; nothing is audited, no
attempt is counted, nothing is parked, and the next pass tries again. Any other failure writes a failed
`plugin.autoupdate.applied` audit row.

It also waits while a workload update of the type is open. It judges the newest phase start among the open updates:
while that lies within the time a healthy phase is expected to take (the larger of the workload library's health-gate
budget and its rollback timeout), it waits quietly. Past it the update is stalled: every pass logs a warning and writes
a failed audit row (`update_stalled`), and takes no candidate behind it. The time is only a threshold for the report,
not a point at which the update ends. It is compared on the sweeping replica's clock, so a clock skew moves the warning
by the skew.

An update that changes containers is counted as an attempt when it is staged, and as applied only when its version
commits. The sweep saves the attempt on the subscription (`AutoUpdateAttemptVersion`, `AutoUpdateAttempts`,
`AutoUpdateAttemptStartedUtc`) after the install call returned with a running update, or after it failed and the update
had started all the same. The start time is the one from before the call. A later pass reads how every update of the
type's instances to that version ended, whoever started it. An approve begins the same attempt with a fresh budget. The instances settle
together: a running one keeps the attempt open; then a failed rollback outweighs an operator's abandon, which outweighs
a rollback; and the update took only when every instance committed.

| Outcome | What the sweep does |
|---|---|
| Committed (every instance) | `plugin.autoupdate.applied` with `success: true` and the replaced version as `oldVersion`; the attempt is cleared |
| Rolled back by the health gate (any instance) | `success: false`, reason `update_rolled_back`; the candidate is staged again on a later pass until `Plugins:AutoUpdateMaxAttempts` (default 3) attempts at it are spent. When another instance had already committed, the baseline has reached the version: the failure is audited once, the attempt is cleared and the version is not retried |
| Rollback failed (`update_rollback_failed`) | the whole budget is spent at once; this includes an abandon pressed during a rollback, which leaves the deployment unrestored, and an abandon whose own rollback then fails |
| Budget spent | the candidate is parked for approval with that code, announced once; the sweep then skips it silently |
| Abandoned by an operator, on any instance, whoever started the update, and its rollback finished | a decision, not a failure: the baseline moves past the version without installing it (`plugin.autoupdate.abandoned`; a park or attempts for another version stay) and it is not retried |
| Failure for a version the baseline already reached | audited, the attempt cleared, nothing parked |
| Refused by the workload library before it starts (`workload_update_refused`, for example a disabled or consent-held instance of the type) | the candidate is parked with that code and the library's reason, announced once; the sweep then skips it until it is approved, rejected or superseded |

A candidate written in Python that does not fit the Python of the type's pool is held with `pool_python_unfit` and the
reason, announced once. Every pass judges it again, and it installs by itself once the pool fits. The plugin's page
offers no approval for it, because approving does not change the pool.

A candidate of a type that has workloads is judged by the workload update review before anything is staged: when the
review holds it back, it is parked with the review's reasons (refreshed when a later pass finds different ones) and the
sweep stages nothing, writes no grant and counts no install for it; it goes ahead on the first pass the review clears
it.

The abandon endpoint tells the subscription whether the abandon requested a rollback. The subscription then waits for
that rollback and declines the version when it has finished, so a rollback that fails is parked, never declined. The
endpoint answers success even when that write fails; the sweep recognises the abandon by the library's reason text.
Repeating it changes nothing.

Spent attempts are always parked. Whoever finds a version with a spent budget and no park, for instance after a mode
change cleared the park, creates the park again with one audit, so a version is never skipped without the operator being
told. A newer candidate has its own budget and retires the older park; approve or reject also resets it. An install that
fails before staging is not counted, but an update the install had already started is adopted so that a repeating fault
cannot stage a new one on every pass. A fault while settling one subscription skips only that subscription for the pass.

## Why an install is refused

Each refusal carries a stable code on the problem document's `errorCode` (`reason` carries the same value). An operation
shows the same code and text. A refused install changes nothing: the version before it stays installed.

### The state of the installation

`approve` and `reject` of a parked auto-update use the same codes and statuses.

| Code | HTTP | Meaning | What to do |
|---|---|---|---|
| `repository_not_found`, `release_not_found` | 404 | The repository does not exist, or it lists no release of that version | Sync the repository and choose a listed version |
| `install_in_progress` | 409 | An install, update or uninstall of the type is running. Also: another install of the type committed first, the instances of the type changed while the update was prepared, the running update has another target, or an update just finished and the submitted parameters were not applied | Wait until it ends, then install again |
| `operation_ended` | 409 | The operation was closed while it ran, for example after a restart of the backend | Read the installed version, then install again if it did not change |
| `install_timed_out` | 503 | "The install did not finish within 10 minutes and was stopped. Nothing was changed. Try again." | Check the plugin's repository and object storage, then install again |
| `plugin_directory_not_writable` | 409 | The replica that served the request cannot write to its temporary directory, which the detail names together with the system's error. Nothing was installed | Free space on the disk that holds the directory, or make it writable for the user the backend runs as, then install again |
| `install_pool_not_answering` | 503 | "The plugin pool does not answer. Nothing was changed. Try again." Only an update ends this way | Check the pool in Extensions > Plugins > Pools, then install again |
| `no_plugin_pool` | 409 | No plugin pool exists | Deploy a pool in Extensions > Plugins > Pools and make it the default, then install again |
| `install_pool_required` | 409 | The type has no placement, no pool is the default, and the request names none | Name a pool, or make one the default |
| `install_pool_differs` | 409 | The request names a pool other than the one the type runs in | Leave the pool out: an update keeps it. Move the type in Extensions > Plugins > Pools |
| `pool_python_unfit` | 409 | The plugin is written in Python and the pool has no version it runs on, or is still installing its Python or could not. The text says which | Choose a fitting Python in the settings of the pool, use a pool that has it, or remove the reason the installation failed |
| `install_pool_unknown` | 422 | The pool the request names does not exist, or was deleted while the install ran | Name an existing pool |
| `requires_confirmation` | 409 | The release differs from the installed one in a way that needs a person's decision; the answer lists the [anomalies](plugin-distribution.md#update) | Review them, then install again with the acknowledgement |
| `instance_not_named` | 400 | The type has instances and the request names none | Name the instance to update |
| `instance_not_found` | 422 | The named instance does not exist or is of another type | Name an instance of the type |
| `instance_deleted` | 409 | The instance was deleted while its update was prepared | Nothing, or install for another instance |
| `plugin_config_field_invalid` | 400 | A submitted setting is not valid | Correct the named field |
| `required_permissions_missing` | 422 | The grant withholds permissions the plugin requires; the answer lists them (`missingRequiredCodes`) | Grant them |
| `install_failed` | 500, or the status of the error itself | An error that has no code of its own, such as a download the provider answered with an error. Only the operation carries this code | Read the text and the backend's log |
| `uninstall_failed` | 500, or the status of the error itself | An uninstall ended with an error that has no code of its own. Only the operation carries this code | Read the text, then uninstall again |
| `interrupted` | none | [The replica that ran the operation went away](#an-interrupted-operation), or no update of the containers it waited for was found. Only the operation carries it | Start it again |

Only for `approve` and `reject`:

| Code | HTTP | Meaning | What to do |
|---|---|---|---|
| `subscription_not_found` | 404 | The type has no auto-update subscription | Choose an auto-update mode first |
| `nothing_pending` | 409 | No version is parked | Nothing |
| `pending_version_changed` | 409 | Another version is parked now | Review that version, then decide |
| `new_required_parameters` | 422 | The version needs a configuration value that an approval cannot supply | Update from the update dialog |
| `approval_outdated` | 422 | The version requires a permission that the grant no longer holds and the approval did not list | Grant it on the permissions page, or update by hand |
| `device_types_need_choice` | 422 | The plugin's device types cannot be carried over | Update by hand and choose the device types |

### Containers of the plugin

| Code | Meaning | What to do |
|---|---|---|
| `workload_consent_required` | The deployment asks for host privileges and the request does not acknowledge them | Accept the deployment consent in the install dialog |
| `workload_privilege_determination_failed` | The deployment's privileges could not be worked out, so the install is refused | Read the backend's log |
| `workload_parameter_value_invalid` | A deployment parameter's value is not valid | Correct the named parameter |
| `workload_network_attachment_refused` | The network a container asks for cannot be attached | Read the text, then choose another network |
| `workload_deployment_infeasible` | The workload provider cannot run the deployment | Read the text; change the provider's settings or the parameters |
| `secret_binding_requires_operator` | An automatic update would change which secrets the containers use | Install the version by hand, with the permission `secrets.bind` |
| `update_already_in_progress` | An update of the type is running with other parameters, or without the named instance | Wait until it ends, or abandon it before its version commits |
| `workload_update_refused` | The workload library does not start the update, for example because an instance is disabled or its consent is held | Read the text |

These answer 422.

### The release and its files

These answer 422, except `artifact_store_migrating` (503). A repository sync skips a release it can already see to be
refused.

| Code | Meaning | What to do |
|---|---|---|
| `manifest_too_large` | The manifest exceeds 1 MiB. The install, the update and the syncs check it before they parse | The publisher makes it smaller |
| `invalid_manifest` | Strict validation failed: a missing field, malformed JSON, an unknown permission code, invalid `hosts`, a `minSdkVersion` that is not a version, or one beside `minBackendVersion` or a `compatibility` block | The publisher fixes the manifest |
| `declaration_missing` | The manifest has no `declared` section: the plugin was packed before it existed | Update to a release packed with Reeve.PluginDev 1.3.0 or later |
| `invalid_declaration` | The `declared` section cannot be read or fails the checks the backend runs on a plugin factory or an alert subscriber. The detail names the member or the check, never a declared value | The publisher fixes the declaration |
| `nothing_declared` | The `declared` section has no factory, no block and no alert subscriber, so the plugin would contribute nothing | The publisher fixes the declaration |
| `block_declaration_refused` | The `declared` section names a workflow block this host's workflow library refuses. The detail names the block ids and the category of each refusal | The publisher fixes the block |
| `padded_plugin_type_id`, `non_canonical_plugin_type_id` | The type id has leading or trailing whitespace, or an upper-case letter | The publisher declares the lower-case, trimmed id |
| `reserved_plugin_type_id`, `unroutable_plugin_type_id`, `reserved_storage_namespace` | The type id is reserved for the platform, contains `/`, or contains `:` or is `.` or `..` | The publisher chooses another id |
| `sdk_too_old` | The release's `minSdkVersion` is above the SDK this Reeve provides, in the same major | Upgrade Reeve. The compatibility warning mode installs it anyway |
| `sdk_major_mismatch` | The release was built for another SDK major | Upgrade Reeve when the release's major is the higher one; otherwise install a release built for this SDK |
| `sdk_floor_missing` | The release declares no `minSdkVersion`: it was built before the SDK split | Update to a release built on SDK 1.4.0 or later |
| `sdk_floor_below_build` | The verified signature covers a `deps.json` that names a `Reeve.PluginAbstractions` above the declared `minSdkVersion`, or in another major | The publisher packs it again |
| `target_framework_unsupported` | The entry assembly targets a .NET major newer than the host's runtime, or no build of the list targets one the runtime can run. The compatibility warning mode does not admit it | Upgrade Reeve |
| `runtime_identifier_unsupported` | A native plugin has no build for the platform the backend runs on. The detail names the platforms it is built for. The compatibility warning mode does not admit it | Ask the publisher for a build for that platform (`linux-x64` or `linux-arm64`) |
| `signature_retired` | The manifest carries an Ed25519 signature, which Reeve no longer accepts | Update to a release signed with ML-DSA-65 |
| `signature_required` | `Plugins:RequireSignature` is on and the artifact is unsigned or failed verification | Install a signed release, or trust its key |
| `invalid_build` | A `builds` list is malformed or one of its builds fails verification. Malformed: declared beside a top-level `sha256`, `signature`, `minSdkVersion`, `minBackendVersion` or `compatibility`; empty; a framework that is not `netN.0` (N below 1000) or a platform that is not `linux-x64` or `linux-arm64`; two builds of one target; some builds signed and others not; an unknown or malformed build field; on a GitHub or GitLab release. Failing: a missing build directory or entry, an entry that is not managed, a framework attribute or a SHA-256 that differs from the claim, builds that verify to different statuses or keys, or a `reeve-plugin.json` below the layer's top. For a native plugin also: no `reeve-native.json` in a build or one that differs from the manifest, a program that is not a dynamically linked one for the build's platform or does not need `libreeve.so.1`, a glibc newer than 2.43, or a `libreeve.so` in the build. A flat manifest's entry hash mismatch uses the same code. The detail names the build | The publisher packs the release again |
| `invalid_asset_name`, `invalid_sha256` | The name of the entry assembly or the executable has path separators or fails the filename pattern; a hash is not 64 lower-case hex characters | The publisher fixes the manifest |
| `untrusted_host` | The download host is outside the allowlist | Add the host to `Repositories:AllowedHosts` |
| `oci_pull_failed` | The registry did not deliver the artifact | Check the registry and its credential |
| `sha256_mismatch`, `artifact_digest_mismatch` | The downloaded bytes do not hash to the digest the release declares | Install again; if it stays, the publisher's release is inconsistent |
| `invalid_artifact`, `entrypoint_missing`, `invalid_assembly` | The layer cannot be extracted, lacks the declared entry assembly, or that file is not a managed assembly | The publisher packs the release again |
| `asset_too_large`, `artifact_too_large` | The artifact is larger than one of [two size caps](#two-size-caps-and-they-are-not-the-same-setting) | Raise the cap the code names |
| `artifact_not_stored` | Object storage reported success, but reading the object back found nothing or the wrong size | Check the object storage backend, then install again |
| `artifact_store_migrating` | An object storage migration blocks writes for as long as it runs | Wait for it to finish, then install again |

### The pool refuses the build

The pool's own code and text answer with 422. The version before it goes on running.

| Code | Meaning |
|---|---|
| `type_not_found` | The plugin's code holds no plugin of the manifest's type id |
| `declaration_mismatch` | The assembly differs from the manifest's declaration, or a native plugin's program does not answer what its declaration needs; the text names what differs |
| `assembly_not_loadable`, `preflight_host_type_missing` | The assembly or one it needs cannot be loaded, or it uses a type this host does not provide; a native plugin's program did not start, ended at once or brought its own `libreeve.so.1` |
| `factory_failed`, `plugin_failed` | The plugin's own code failed while it was described |
| `response_too_large`, `malformed_response` | The description cannot be used |
| `plugin_files_unreadable` | The backend cannot read the build's files; the text says what is wrong |

All but the last need another release from the publisher.

### Two size caps, and they are not the same setting

An oversized artifact refuses under one of two codes. They name different settings, and acting on the wrong one changes
a number that cannot help.

| Code | Cap it names | Where it is configured | Default |
|---|---|---|---|
| `artifact_too_large` | The active object-storage backend's per-object cap | Runtime settings, category `object_storage`, key `backend_caps`: one JSON object keyed by backend name | `db` 50 MB, `fs` and `s3` 5 GB |
| `asset_too_large` | The plugin asset cap | `Plugins:MaxAssetSizeBytes` | 50 MB |

A GitHub or GitLab install is measured against both and reports whichever cap actually bound, a tie reporting
`asset_too_large`. An OCI install is measured against the object-storage cap alone, which replaces the OCI client's own
256 MB, and so reports `artifact_too_large`. The default active backend is `db` and both caps are then 50 MB, so the
same situation reports different codes on different providers.

An OCI install refuses on the declared `Content-Length` before the body is read, and hard-stops mid-stream if the header
understated the size. The streaming providers are handed a stream with no declared length, so a running total is the
only check available to them.

## The plugin upkeep

One [home singleton](../architecture/constraints.md#exactly-one-in-the-home-is-a-home-singleton) runs the upkeep of the
installed plugins, on one replica at a time. Each piece of work is logged and repeated on its own when it fails, and is
cut off after two minutes. Each looks first at what the replica holds in memory and reads the database only when there
is something to do.

| Work | Every | What it does |
|---|---|---|
| Plugin operations | 15 seconds | Ends the open operations that no replica ends anymore, and settles the restore points of staged updates |
| Consents after updates | 15 seconds | Enforces the workload consent of a type or an application once after each update that ended within the last hour |
| Installed signatures | 15 seconds | Checks the installed builds again when the trusted or revoked keys differ from those of the last check |
| Held consents | Minute | Retries the workload consent of held plugin instances |
| Plugin pools | Minute | Starts the pools' update when it widens nothing ([updating the pools](../operations/plugin-pools.md#updating-the-pools)) |

An open operation ends in one of these ways:

- **Its replica is gone or restarted.** The replica that began it is not among the active ones, or runs since a later
  time than the operation, at two looks in a row. A staged grant goes back and the operation fails with the code
  `interrupted`. The type can be installed again at once. An operation of a replica that still runs is left to that
  replica, unless the update of its containers has started.
- **Its containers' update started.** While the update runs, the operation stays open. When it ended, the operation is
  done, or it fails with the update's own detail and the code `update_rolled_back`, `update_rollback_failed` or
  `update_abandoned`. A failed rollback with the new version installed fails it as `update_last_step_failed`. An operation
  that waits for its containers while no update of them exists ends as `interrupted`.

The signature check opens each installed build and records the new verdict on its installation. A build that cannot be
opened keeps its verdict, is named in the log and is checked again after 15 minutes; a changed list of keys is checked
at once.

## Where an installed artifact lives

The cluster keeps one copy of each installed artifact, in object storage. No plugin needs a volume of its own.

The copy lives in the `core:plugin-artifacts` namespace under the key `sha256/<64 lowercase hex>`. The key is the
content's own digest, so identical bytes share one object and anything read by a key can be checked against it. A write
hashes the content against that digest, refuses anything over the active backend's per-object cap, and then reads the
object's metadata back: a write that reports success and stored nothing is a failure. The artifact is stored before the
install is recorded, so a failed write leaves no record and no install.

A replica that has to read a build, to serve its files to a pool, to compare it with its declaration or to check its
signature, unpacks the stored artifact into a directory of its own below the system's temporary directory
(`reeve-plugin-builds-*`). It is a cache: a build nobody opens for a day is dropped, the directory goes when the backend
stops, and deleting it costs one more unpack. While a build is unpacked, its artifact lies there too.

When object storage has no copy, or one that does not hash to its digest, the replica downloads the recorded release
again, checks it and puts the object back. That works only while the repository still exists and still lists that
version with that digest. Otherwise the build's files are not available, and its instances cannot start: "The files of
the plugin '…' … are not available: … Install the plugin again if this stays."

The replica that serves an install downloads and checks the release in a directory of its own below the system's
temporary directory (`reeve-plugin-install-*`), which goes when the install ends, whether it succeeds or not. The
temporary directory is the only place the backend writes plugin files to, so it needs no volume for them and can run on a
read-only root filesystem.

### The record names its own artifact

`PluginInstallation` carries the digest (`ArtifactSha256`) and the manifest (`ArtifactManifestJson`) of what was
installed. The digest is the object's key, and the manifest says which entry assembly to load after the release row is
gone. A record without them is refused as `not_stored`: "… Install the plugin again."

The digest cannot be read out of the manifest: for a GitHub or GitLab release the manifest's `sha256` names the entry
assembly, but an OCI artifact is addressed by its *layer's* digest, which appears nowhere in the manifest.

Removing a repository does not strand what it installed. Its release rows go and the installation records stay, so every
replica goes on with the stored object and the manifest on the record.

A sync never rewrites an installed release. When a repository republishes a version that is installed (or that a staged
update is moving to) with a different manifest or digest, the sync keeps the release row as it was and logs a warning
(once per version and digest on each replica, at debug level after that); a version nobody runs takes the new content.

A container update whose release row is missing when the version commits, or whose row holds no digest, writes nothing.
The update reports it as its `walkFault` (`Plugin '…' version … has no release with an artifact digest …`) and tries
again until the row is back (sync the repository) or the update is abandoned; an abandoned update leaves every replica
on the previous version.

## Uninstall

`DELETE /api/plugins/types/{pluginTypeId}` requires `integrations.manage`. The marketplace detail page of an installed
plugin offers it.

| Answer | When |
|---|---|
| 409, `reason: "instances_exist"` with the names of the instances | The type still has instances. There is no cascade, because deleting an instance deletes the logical devices it owns with their history, scenes and telemetry, and that stays behind the explicit delete of each instance |
| 409, `reason: "install_in_progress"` | Another operation of the type is open |
| 404 | No installation record: the type was never installed, is a development build, or is the platform's own `system` type |
| 204, or 200 with the outcome of the type's workflow blocks for a caller that sends `Prefer: return=representation` | The type is removed |

The uninstall deletes the installation record, the permission grant, the recorded consent, the pool placement and the
auto-update subscription in one commit. From then on the type is gone. This replica withdraws it before it answers, and
every other replica with its next refresh. The uninstall then deletes the stored artifacts and ends the operation,
within 10 minutes in all. Installing the type again asks for consent again.

The type's workflow blocks go once no live run uses them, and stay until the replica restarts when a run still does ([an
uninstall retires a plugin's
blocks](../architecture/plugins.md#an-uninstall-retires-a-plugins-blocks-once-no-live-run-uses-them)). Its
discovery matchers go at once. No new alert reaches its alert subscribers, and each is disposed once the deliveries in
progress end, waited for at most 30 seconds.

The plugin's code can go on running after the uninstall. The backend asks the pool to release the type's load
context and does not wait for the answer. The pool retires the context when its last scope closes, and a plugin that
left a static, a thread or a subscribed handler behind keeps it alive until the pool process ends. Restart the pool's
container when a plugin has to actually stop, which also empties the directory where the pool keeps the files it
fetched.

### What an uninstall reclaims

The uninstall deletes every stored object of the type: the digests its records named and those of its releases in their
repositories, so nothing kept for a rollback outlives the type. An object stays while another installation or another
plugin's release names its digest, and the records are read again immediately before each delete. An object written
within the last 5 minutes is left alone: an object no record names is also what an install looks like between its write
to the store and its commit.

During an object-storage migration the uninstall completes and the object stays. An audit entry
`plugin.type.artifact_retained` records `pluginTypeId`, `artifactSha256` and a reason: `artifact_store_migrating`,
`reclaim_deadline_passed` for each object the uninstall had not yet examined when its 10 minutes ran out, or
`artifact_delete_failed` for any other storage fault. A retained object is not looked at again; the digest in the audit
entry is the only handle an operator has left on it.

## Version retention

An update keeps the artifacts of three versions: its **target**, the **version it replaced**, and the **highest stored
version below the replaced one**. It deletes the stored artifacts of the rest. With 1.0.0, 1.1.0 and 1.2.0 stored, an
update from 1.2.0 to 1.3.0 removes 1.0.0. A downgrade follows the same rule, so it can never remove its target or the
version it replaced; a first install and a reinstall of the installed version delete nothing.

The deletion runs after the version has committed, once per update, and stops after 2 minutes. It deletes nothing while
an operation or an update of the type to another version is open. An object stays when an installation record, a kept
version, or a release of another repository or type names its digest. A version whose release row left the repository's
history is not reclaimed until the type is uninstalled. Reclaiming needs no other replica's word, because no running
code reads a stored object, and a replica that restarts reads the version its record names.

## When a backend starts

A replica reads the installation records before it starts anything that needs a plugin type. A start that cannot read
them fails, like one with an unreadable database. It needs no file of a plugin for that. To run a development build,
keep it below `Plugins:PluginsDirectory` ([which entry file loads](plugins.md#which-entry-file-loads)).

The pools' supervisors start the instances when a serving replica sends them the set. An instance that cannot start at the
installed version reads *Faulted* with the failure's reason, and the supervisor tries it again with back-off. The start
pass of a replica only records why an enabled instance cannot run in a pool.

What reaches the other replicas after an install, an uninstall or a change of an instance is under [cross-replica
convergence](plugins.md#cross-replica-convergence). A create or a flow that names a type the replica does not know reads
the installation records once and then answers: 404 when there is no record. A type whose record this replica refuses
answers a flow with 503 `PLUGIN_TYPE_NOT_LOADED` and leaves the flow as it was. The two install markers, *Rejected* and
*Backend too old*, are kept per replica.
