# Workloads

A **workload** is a container a plugin declares and Reeve deploys beside the backend: a protocol
sidecar pinned to a radio, a camera restreamer, a per-node scanner. The plugin half runs in a pool;
the workload half runs where the hardware or the heavy runtime is. Which integrations take this shape,
and why it is topology rather than a trust boundary, is in
[constraints](constraints.md#hardware-bound-integrations-run-beside-the-backend).

The workload library (`Reeve.Workloads`) owns the manifest grammar, the providers, the reconciler and
the update pipeline. Reeve, as its host, owns the gateway, the workload token, the `reeve` manifest
extension, the `adapter-session` health mode, consent, and the plugin swap at the end of an update
([constraints](constraints.md#reeve-owns-what-its-workloads-see-and-the-workload-library-composes-only-its-two-keys)).

## Three providers, one manifest

| Provider | Targets | Notes |
|---|---|---|
| `kubernetes` | in-cluster, or a remote cluster by saved kubeconfig | the multi-node answer |
| `docker` | one local daemon socket | the daemon the backend reaches; no replicas |
| `manual` | nothing; Reeve renders artifacts, the operator runs them | needs an externally reachable gateway URL |

One active provider per installation, overridable per instance. All three consume the same typed
manifest. Each provider declares, per feature of the workloads library's catalog, whether it supports it, supports it
where the installation has what it needs, or does not. A workload that asks for a feature its provider lacks still
deploys: it runs with the feature's fallback, and the fallback is reported, never silent. The fallbacks:

- A per-node workload runs once on Docker, and `http` health follows the container's state.
- A config-map mount is skipped on Docker.
- A scratch directory of `medium: disk` mounts an anonymous volume on Docker, without the size bound.
- A `scan-per-node` workload runs on Docker as one run-once container per triggered scan.
- A pod patch is skipped on Docker, and on Kubernetes when the installation does not allow unsupported overrides or
  when the patch would grant more than the resolved spec.
- A workload without CPU or memory requests runs on Kubernetes with small defaults when a namespace `ResourceQuota`
  requires them (a `LimitRange`'s defaults win).

The instance carries its degradations, each with the feature, the reason, what it costs and an operator-facing message.
The cost is a weight: `security` and `functional` mean the workload loses isolation or function; `performance` and
`none` mean it runs differently with nothing lost that matters (for example `health.http` and `storage.diskScratch` are
`none`, `workload.replicas` and `resources.unbounded` are `performance`). A degradation is decided from the spec and
again when the provider applies, and the instance shows both. The workload panel shows a `none` or `performance`
degradation as a blue note, "Reeve adjusted this automatically; you do not need to do anything", and a `functional` or
`security` one as an amber warning. The preflight carries a `feature-degraded:<feature>` check per degradation: a
passing note for `none` and `performance`, a warning for the others, never a blocking error. The install wizard shows
the passing ones in blue and the warnings in amber, and neither offers a re-run, since re-running cannot change a
degradation. The orchestrator settings list each provider's feature support. A settings write naming a provider that is
not compiled in is refused.

A saved remote kubeconfig must carry embedded certificate and token data. File references, exec or
auth-provider credential plugins, and skip-TLS-verify are refused at save time.

Inspecting a remote cluster degrades per read. A `403` means the identity is RBAC-limited but the cluster is reachable, so only that field is unavailable and the remaining reads still run. A `401` or a transport failure (a TLS or certificate-authority error is named separately) ends the inspection at once, instead of stacking every read's timeout against an unreachable API server.

### The Docker provider drives the one daemon its backend reaches

One machine with Docker is enough for this provider: all it needs is a daemon socket that the backend can reach. Reeve
registers Docker's auto-detect probe on every backend, so Automatic resolves to Docker where the socket is reachable, and
accepts a settings save that selects Docker. Docker has no replicas.

With more than one backend replica, let every replica reach the same Docker socket; otherwise run only one replica.
Reeve does not check this. Only the leader applies container workloads, and a leader that moves to a machine with
another daemon cannot adopt the previous host's containers or volumes.

## The manifest

Workloads are declared under the `deployment` section of a release manifest and by nothing else. Its JSON
schema is a closed contract: unknown keys are refused. The parser collects all errors, fails closed at install
and is tolerant at load.

| Field | Purpose |
|---|---|
| `id`, `displayName`, `description` | identity, and the author's own prose, rendered quarantined at consent |
| `image.ref` + `image.digest` | pinned by the digest of the multi-architecture index |
| `image.component` | the format has the form; a release that uses it is refused at install and in the install preview |
| `image.platforms` | hard node affinity |
| `kind` | `service`, `single-node`, `per-node`, `scan-per-node` |
| `resources`, `network`, `privileges`, `volumes[]` | author defaults and declared posture; `privileges` covers capabilities, privileged, root, host bus, tun, host and device paths, node-local state, backend-REST opt-in |
| `health` | `container` or `http`, or `adapter-session` (observed over the gateway session) |
| `extensions.reeve` | required on every workload ([below](#the-reeve-extension)) |
| `hostRequirements[]` | prerequisites: a bus service, a kernel module, a stable serial link |
| `observability.metrics` | a named service port plus scrape annotations |
| `env[]`, `parameters[]` | value sources and install-time parameters |

A new top-level manifest key must be added to the strict parser, the release manifest passthrough and
every DTO allowlist. A key that one of them does not know is dropped without an error.

A `per-node` workload may not declare volumes, since a read-write-once claim cannot be shared across
nodes. It uses node-local state.

### The reeve extension

Reeve claims the `reeve` namespace. No other key is allowed and the namespace is required, so a misspelt
key is an error.

- `protocol` (`version`, `minSupported`) is the plugin-to-sidecar compatibility range, checked in both
  directions. The integers have at most 9 digits. Absent means undeclared, and a blank token is refused.
- `apiSchema` is the module-to-sidecar pair contract. When declared, Reeve forces `REEVE_API_SCHEMA` into
  the workload's env.
- `health.mode` must be `container`, `http` or `adapter-session`. `http` needs a `livenessPath`, a
  `readinessPath` or both (`DEPLOYMENT_INVALID_HEALTH_SHAPE`), and a path under any mode starts with `/`
  (`DEPLOYMENT_INVALID_HEALTH_PATH`). A `scan-per-node` workload may not use `http`. Kubernetes renders the paths as
  kubelet probes on the cluster address, so a workload on an operator network must listen on the probe port of its
  cluster interface too.
- No workload takes broker material. An adapter speaks to the gateway
  ([constraints](constraints.md#sidecars-talk-to-the-backend-never-to-the-broker)).

A malformed stored part reads as undeclared. The update axes compare the extensions on both sides and
fail closed on an unparseable token or an unreadable previous side. An added workload has no previous
pair, so both axes pass. Module and sidecar ship as one release, so the pair-contract check is equality,
not a floor.

### Parameters

Install-time parameters are typed: text, integer, boolean, password, enum, device path, node selector,
network interface, storage size, storage class. Reeve synthesizes reserved parameters instead of the
author declaring them: network mode and attachments, a host bus path, per-port host ports on the container
provider, resource overrides, and per-volume existing-claim and size. That makes an already-published
plugin attachable or resizable without a release. Path-typed values are validated against allowlisted
prefixes.

Resource overrides are set with `PUT /api/workloads/{id}/resources`. The body is total: a null or blank
axis clears that override. CPU is at most 64 cores, memory is between 6Mi and 1Ti, and a limit below its
request is refused. A change recreates the workload on the next reconcile and is refused with 409 while an
update is active. An update keeps every override except for workloads named in
`adoptDeclaredResourceWorkloadIds` in the update request.

`security.userNamespace` (default false) runs a workload in its own user namespace. Only Kubernetes offers
it. The value is stored and validated on every provider; elsewhere the workload runs without one and reports it as a
degradation.

`workload.replicas` is reserved by the workloads library for a `service` workload. Reeve offers it for the plugin pool
alone, through the pool's replica count ([a pool's replicas](../operations/plugin-pools.md#a-pools-replicas)); for every
other workload the install and edit forms do not show it and the provider feature list leaves it out, so every workload
runs one replica. A provider without the workloads library's
`WorkloadFeature.Replicas`, such as Docker, is not offered a pool's replica count, so a pool there runs one process.

`security.runAsUser`, `security.runAsGroup` and `security.fsGroup` set the user, the primary group and the volume
group a workload's container runs with, on every provider. They are the operator's choice: a manifest may suggest
values (`privileges.runAsRoot` suggests user 0, `privileges.fsGroup` a group) or declare the parameter with a default
and `required: true`, which makes the install form ask for it. With no user set the container runs as the user its
image names, which may be root; Reeve does not read the image to decide. On Docker and Compose a group needs a user.

`security.readOnlyRootFilesystem` (default false) makes the container's root filesystem read-only. A manifest that
suggests it lists the directories its program writes outside its volumes under `scratch`, each with a size: a
memory-backed `tmpfs` on Docker and an `emptyDir` with `medium: Memory` on Kubernetes, counted against the workload's
memory. `memory` is the default medium; `disk` is an `emptyDir` without a medium on Kubernetes, bounded by the size and
counted against ephemeral storage. On Docker it is an anonymous volume per container without the bound, made writable
by the helper image, and reported as a `storage.diskScratch` degradation.

`security.appArmorProfile` (default empty) names an AppArmor profile the operator loaded on the host or
node, and the workload runs confined by it instead of the runtime's default. Docker and Kubernetes offer
it; a manifest cannot give it a default, and pinning or changing it needs consent, which the
`PrivilegedInstall` switch covers. Reeve never writes or loads the profile.

A plugin update that omits a network key, `security.userNamespace`, `security.appArmorProfile`,
`security.runAsUser`, `security.runAsGroup`, `security.fsGroup` or `security.readOnlyRootFilesystem` keeps the value
the instance's workloads stored, as long as they agree; the update wizard prefills the same values. The two switches
are carried only when they were on.

#### The resolved parameter map is the accept-list

On install and on the day-2 edit, the resolved map's keys are exactly the declared plus the reserved
names. A submitted name absent from it is rejected. A name the server populates itself is protected by
being absent from the map, so an edit path must not merge unknown keys.

#### The parameter mask and its un-mask are one policy

- On read, a value is returned verbatim only when the installed manifest proves it non-secret: a declared
  non-password parameter, or a reserved name Reeve synthesized for that workload. Everything else reads as
  the mask literal. An unreadable manifest masks everything.
- On write, a posted mask literal means "keep the stored value" for every parameter name.

The halves must stay inverses, because the install wizard prefills from the read projection and posts it
back. Otherwise the mask would be persisted as a literal. It follows that no parameter can be set to the
literal mask string.

#### Sections and switches are presentation

A parameter may name a `section`. The install wizard and the day-2 form group parameters per section. An
`enum` parameter may also carry `widget` (`select` or `radio`), `enumLabels` (value to label) and
`reveals` (value to section names). A section named in any `reveals` is gated, and that parameter is its
switch. A gated section shows only while the switch's current value lists it.

A switch hides fields and never withholds values. Hidden values are still submitted, stored and
delivered, so the container must decide from the switch which fields to use. A container that infers the
choice from which fields are filled acts on stale values.

The parser rejects inconsistent use: the keys on a non-`enum` or reserved parameter, an unknown revealed
section, a section revealed by two switches, and a `required` parameter or a switch in a gated section.

### Bootstrap keys

Bootstrap keys are a closed set. The library resolves `instanceId` and `specHash`. Reeve answers
`gatewayUrl`, `backendBaseUrl`, `workloadToken` and `trustedCaCertificates`. A manifest may reference only
those six and `workloadHost:<id>` of a sibling in the same deployment. A workload that talks to an MQTT
broker takes its address and credentials from its own parameters.

The gateway URL is composed per provider from the stored gateway URLs ([below](#the-gateway-urls)) and
`Workloads:GatewayEndpoint`. `backendBaseUrl` is the gateway base, and `gatewayUrl` adds the instance
route. The workload token is provisioned as `REEVE_WORKLOAD_TOKEN` under the credential id
`gateway-token`.

Every answered value is hashed, except `trustedCaCertificates`, so a change to what a key composes moves
the spec hash of every workload that references it.

### Trusted certificate authorities are one host TLS setting

The operator lists extra trusted CAs once, in `Tls__TrustedCaCertificates` (chart
`tls.trustedCaCertificates` or `tls.trustedCaCertificatesFrom`): a PEM bundle, validated at startup. A
list that does not parse stops the start.

The host trusts the list after the system roots for its own outbound TLS: its HTTP clients and secret
providers, and so the plugins that use them. A plugin that opens its own
TLS asks for `IHostTlsTrust`. Database, Kubernetes and Docker clients keep their own settings.

A workload that declares `trustedCaCertificates` receives the PEM in an env. The value is not part of
the spec hash, so a change needs a host restart and rolls out no workload: a workload sees it on its next
apply, or when the operator redeploys it.

### The spec hash

The spec hash is lowercase hex with no algorithm prefix, computed over a canonical sorted rendering. It
excludes secret values (a secret reference is hashed by name), host requirements, resource names and
labels, the workload token and the trusted-CA env.

## Consent, not blocks

Nothing in the workload surface is vetoed on the operator's behalf. Privileged containers, images from a
registry outside the plugin's own, and the raw pod-patch escape hatch are all permitted, including from
the official index. They are rendered verbatim at consent with dangerous fields highlighted and explained.
A new risk gets a consent line item, never a block. Catalogue badges never gate an install.

The highlighting is best-effort. The patch revalidator is the enforcement authority and fails closed on
anything the annotator missed. Severity comes from one coded privilege catalogue that the install preview
and the update diff both use. Labels are Reeve-authored, and plugin author prose is quarantined and never
merged into a label.

An `operatorNetwork` workload carries two Danger items: `networkMode.operatorNetwork`, which names the
attachments it runs on, and `network.unfiltered`, because the platform's filtering does not see traffic
on them. Nothing the network contains is disclosed, since no gate reads or judges it
([operator networks](#an-operator-network-is-judged-by-name-and-existence)). The names are the whole
disclosure, and the decision is the operator's.

### The consented profile

The grant stores the consented profile verbatim: kind, network mode, privilege booleans, capability set,
resolved device, bus and host paths, the pinned AppArmor profile, volumes, node-local state, and the
digest of any normalized pod patch.

Consent is judged where a spec can change, not at every apply. Each write that can change what a workload
requires (install, update, day-2 parameter edit, an instance created with parameters, consenting again)
compares the resolved requirements against the profile, and asks or refuses on any increase. The consent
enforcer re-judges the stored workloads at replica boot, after a consent, grant or settings change, and
once after each update intent ends. Both plugins and [applications](applications.md) are judged.

A repository sync never changes the release row of a version that is installed or being updated to: a
tag republished with other content keeps the row as installed, with a warning.

The profile is one per plugin type, so every instance of the type is judged against the same entry. A consent recorded for one instance is the join of that instance's
requirements with those of each other instance the entry already covers. A path the operator never
approved for any instance is not added on a sibling's behalf.

| Axis | Contents | On increase |
|---|---|---|
| Security | kind, network mode, privileges, resolved paths, patch digest | parks and asks |
| Informational | volumes | flows through auto-update with a note |

Attachment network names are not a drift axis: the mode is the privilege, the names are operator
inventory. Consent still records which names the operator accepted.

A device slot (`privileges.devices`) lets the operator bind up to `maxCount` devices (1 to 8), filtered in
the install wizard by `deviceKind` (`usb-serial`, `gpu-render` or `accelerator`). With `group: auto` the
container also joins the device's owning group, read from the node hardware inventory and never from the
manifest. Consent records that the workload joins the owning group, not the numeric id. On Kubernetes and
Manual a bound device needs a privileged container, so consent for such a workload includes privileged
mode.

`GET api/workloads/consent/{pluginTypeId}` lists the workloads of an installed type whose recorded consent
does not cover what they require now, judged per instance on its effective provider. It returns the
fingerprint of what consenting would record. `POST` to the same route (`workloads.approve`) echoes the
fingerprint, is refused with 409 when the requirements changed since or the `PluginInstall` switch is off,
and records consent for exactly that. A changed kind, network mode or unsupported pod patch is not renewed here: only a reinstall records
that consent.

### Consent covers what a workload may do, not which bytes it runs

A clean update whose candidate profile is a subset of the recorded one installs without a fresh
acknowledgement, decided server-side and audited. The candidate is derived from the parameters the staged
spec deploys with: the instance's resolved parameters overlaid by the request. An `operatorNetwork`
workload is covered only when its attachment names equal the recorded ones, in order. The install, the
staged update and the day-2 parameter edit record the names they deploy.

The image digest is not a consent axis. No axis describes what a workload *runs*, so a publisher, or
whoever takes over the repository or registry, can change privileged code on the operator's node without a
prompt. The change shows afterwards in the informational note and the audit trail.

The server decides whether an update needs fresh consent, by comparing the recorded profile with one
derived from the release manifest and the resubmitted parameters
([constraints](constraints.md#the-server-decides-whether-a-privileged-update-needs-fresh-consent)).

### Park reasons split into consent axes and feasibility axes

The unattended-update gate is fail-closed. Every reason a deployment can park declares an axis.

- Consent axes are questions a human may answer: a security escalation, an added workload, new required
  parameters, an unparseable protocol declaration. An operator-initiated install skips them, because the
  consent panel already asked.
- Feasibility axes are facts computable from the two manifests: a raised protocol floor. They block on
  every path with no override, because a sidecar whose floor exceeds the backend's protocol version would
  stay mute. The refusal names both plugin versions and both protocol declarations.

An unknown security change reads as an escalation. Volume-only changes never park, and a narrowing is
only a note.

### Consent enforcement keeps its outcomes apart

Nothing runs unless recorded consent is present and covers what the workload requires.

| State | Outcome |
|---|---|
| consent recorded but not covering the requirements | never applied beyond consent |
| no consent, privileged by declaration, deployed | torn down, volumes kept |
| no consent, not privileged, deployed | suspended, resumable |
| no consent, never deployed | waits; nothing torn down, not a revocation |

The privilege decision uses the manifest declarations, so a cleared device parameter cannot turn a
teardown into a suspend. A pre-consent instance has no profile and is never read as a revocation.

The library keeps one host hold per workload, for two reasons (instance disabled, consent withheld):
enabling an instance lifts it only when consent also allows, and restoring consent never starts a disabled
instance. At boot consent enforcement is settled before the reconciler starts, on every replica.

A module whose enforcement throws during a pass over all modules is held and the pass continues. Each of
its instances, except one an update owns, gets a `workload.consent_unchecked` diagnostic and is
suspended. The grant restore job re-enforces them every minute, lifts the hold where consent allows and
clears the diagnostic. A module that can be neither enforced nor held fails the pass, and at boot that
stops the replica. An application that cannot be judged is neither held nor a reason to stop: it keeps the
state it had and an error in the log names it ([applications](applications.md)).

### Approval is its own permission

`workloads.approve` gates approving any privileged deployment, changing provider settings,
force-adoption, switching a workload to the Manual provider, revealing or rotating a workload token, and
the dangerous global toggles. Ordinary reads run on `integrations.view` or `integrations.manage`, workload commands and logs on
`integrations.manage`. The
plugin side requests `workloads.deploy` for a `deployment` section and `workloads.command` for the command
facade bound to its own instance. "Can manage integrations" must not imply "can cause root-equivalent code
execution on a node".

Granting `workloads.approve` is approximately granting node-root authority. Every escalating mutation and
every live-credential return fails closed without it. A parameter edit needs it only when the edit
changes a resolved host, device or D-Bus path or the network posture.

### The install preview is side-effect-free and fails closed

The install wizard's consent projection and the provider preflight share one resolution of the
prospective desired spec. They write nothing and mint no token. Any resolution fault blocks the whole
preview instead of dropping a workload, and a provider throw in the preflight becomes a blocked 200
result, never a 500. Network checks in the preview are advisory; the install gate is the authority.

Before a provider is chosen, the consent preview resolves on the Docker grammar without the Docker-only
reserved keys, which yields the provider-independent posture. The prospective spec is null on this leg,
and the response says it was computed for no provider. The privilege items are always judged on the
effective provider, because that is the provider the install records consent for.

## Values are stored with what they belong to

A new plugin instance is stored in one transaction with its settings, its workload rows and the values given for its
containers, and so is an [application](applications.md), with or without a plugin pool, with its workload rows and
values. Either everything is there or nothing is, so no container starts on the author's defaults because the backend
stopped halfway. The reconciler is told after the commit.

An instance created with values is refused when its containers cannot be created or a value is not accepted; nothing is
stored, and the answer says why. An instance created without values is stored even when its containers cannot be created
yet, and the consent enforcer creates them later.

An install or update that brings an instance its first containers, with values, commits the version, the workload rows and
the values in one transaction. A value that is not accepted, a pending provider switch or any other failure refuses the
install, and nothing of the new version stays. Without values the containers are created after the version is installed,
with the defaults. Values given for containers that exist already are stored after the install; when one of them is not
accepted, the containers keep the values they had, and a volume restore that fails keeps its workload waiting. Values
given for an instance without containers, in an update that runs through the containers of other instances of the type,
are not stored: its containers are created with the defaults.

## Tokens

Each workload instance authenticates with a 256-bit random token prefixed `rwt_`, distinct from the
personal-access-token prefix `pat_`. Only the SHA-256 digest is stored, and the raw value is returned once,
at mint or rotate. A token carries zero permission codes, travels in the `Authorization` header only and
is never logged.

A token authenticates the gateway handshake and the self-scoped `/api/workloads/self` surface, nothing
else. That surface authorizes only a workload whose manifest declares the backend-REST privilege and whose
recorded consent carries `callsBackendRest`. No grant, no entry or no flag all answer 403.

Mint, rotate and revoke-all run in one transaction under a PostgreSQL advisory lock keyed by the
instance id, so overlapping rotates never leave two live credentials.

Rotate revokes every active token and adds the new one in a single save, so there is never a moment with
zero active tokens. After the commit, the follow-up steps (force-close the live session, mark drift) are
uncancellable, because cancelling would drop the only copy of the new token. Revoking closes the live
session even when the token was already revoked. Audit entries never contain the raw token or its hash.

A token is outside the spec hash, so rotation clears the applied-spec hash and the next permitted apply
re-renders the workload. On Manual the operator re-renders.

Resolution runs on every handshake and fails closed: a malformed input yields no principal, and a
transient database error denies instead of answering 500.

## The gateway session

A sidecar's control plane is a raw WebSocket session the backend terminates at
`/ws/workloads/{instanceId}` on the same origin as the API. The frame vocabulary and a sidecar's standing
obligations are on the [integrations](integrations.md) page. This section is the host side.

### The handshake is verified before anything is registered

The bearer token comes from the `Authorization` header only. Authentication and route binding happen
before the socket is accepted, so the client sees an HTTP status. The HELLO frame is then verified
before a session is constructed:

1. Shape.
2. Three-way binding: the route's, the token's and HELLO's instance ids are the same non-empty GUID.
3. Protocol overlap: `m.minSupported <= s.version` and `s.minSupported <= m.version`. A non-numeric or
   blank version fails closed.

Registration supersedes any prior session of the instance.

Handshake attempts are rate-limited per connection source by a per-replica, in-memory fixed-window
limiter, with IPv6 sources sharing a window per /64. A permit is refunded on success or when the refusal
is the host's own (a drain, a failed registration), so a healthy reconnect is never charged.

Inbound frames are de-duplicated and acked before dispatch, so a sink fault does not tear the session
down. A frame is handled outside any request, and what handles it reads the configuration as it is when the frame arrives, not as it was when the socket opened. A frame whose handling fails is logged and dropped. A tagged frame (`dataKind`) whose payload does not bind is logged and dropped. For a pooled plugin the frame's call to the plugin's ingestor is a call on the instance's grain: what the plugin writes while it handles the frame is written at the host, under the host's own handling, and not in a unit of work of the replica that holds the session.

Each session looks after its own token, on the replica that holds its socket:

- **Renewal.** Once the token is within `ReauthWindowSeconds` of its expiry, the next heartbeat is followed by
  one `reauth` frame, so the sidecar reconnects with a freshly read token instead of the socket dropping. A
  session is asked once: its expiry is the one its handshake read, and a renewed token arrives with a new
  session. Expiry closes the session.
- **Revocation.** Revoking or rotating a token asks the replica that holds the session to close it. That
  request can fail, so every second heartbeat interval (50 s by default) the session also reads its token
  from the database and closes with the cause `ServerRevokedToken` when the token is no longer valid. The read
  runs beside the heartbeat, never ahead of it, and is given up after 5 s. A database that does not answer
  closes nothing: the session stays open and the next check asks again.

### An instance start asks its adapters for a fresh snapshot

A plugin reload leaves the adapter sessions of the instance open and refuses no new one. After an instance
starts, session resync sends a CLOSE frame to each session this replica holds so each sidecar reconnects
with a full snapshot. For a pooled plugin every replica sends it for the sessions it holds when the pool's observation first lists the instance as running, or in another incarnation than before ([the supervisor's observation](plugins.md#the-pool-supervisor-and-the-instance-lifecycle)). Before it does, the replica lifts the block it put on the instance's workload frames when it stopped the instance or when the pool released the binding this replica had issued. The pool may take the new spec from a peer, and only the replica that answers a spec lifts the block itself, so without this the sessions held here would reconnect into a replica that drops every frame they send. An instance the observation lists as running again in the same incarnation once its pool is reached again has the block lifted, and its sessions are asked to reconnect only when there was a block, because a snapshot that came under it reached nothing. A frame that reaches the instance while it is reloading or restarting fails its call and is dropped, and the resync that follows the start re-asserts it. How the swap is placed across replicas is on [cluster](cluster.md).

### Every replica knows where a session is

A session terminates on exactly one replica, and only that replica holds its socket. One grain per workload instance
knows which one it is ([cluster](cluster.md#one-grain-per-adapter-knows-which-replica-holds-its-session)). A session is
*here*, *at* a named replica, *nowhere* or *not known yet*. The health gate, the reconciler and the device state read
that answer.

- Not known yet is never taken for absence. It is the answer while the grain cannot be reached.
- When a sidecar reconnects, the newest session wins. The replica that holds an older one is asked to close it, and
  closes it at the latest when it misses its heartbeats.
- The replica that holds the socket ends a session that missed its heartbeats. When a replica stops, its sessions end
  with it and their sidecars reconnect to another one.
- The server's own work is not peer silence. A sink call still running after three liveness windows (270 s
  at the default heartbeat) is stalled: the session closes with the cause `DispatchStalled`.
- A session whose snapshot the server could not handle, for example because the database did not answer, closes with
  the cause `SnapshotNotHandled`, and the sidecar sends the snapshot again when it reconnects. A frame of another kind that
  fails is dropped and the session stays.

The adapter outage singleton runs the session-outage pass every 30 s on one replica of the home. It takes the enabled
instances and their workload rows from [the state in memory](cluster.md#configuration-writes) and reads the tables again
only before it writes. It marks a session
plugin's devices offline once the session has been absent for 90 s, and it lifts the marks when the session is back
by the time they are written. A reading that is not known or fails starts the count again.

### A command is sent once

A command to an adapter goes to the replica that holds its session: over the local socket, or as one request to the
other replica, whose answer carries the adapter's response. It is stored nowhere and never sent again.

- When the session ends, or the replica that holds it stops, before the response arrives, the caller gets no session.
  The adapter may have carried the command out.
- A replica that does not answer in time gives a timeout, with the same doubt.
- While it is not known where the session is, the caller gets no session after at most 2 s and nothing was sent.

A payload is never logged, because it can carry secrets such as a Matter setup code.

### Adapter frames enter the device pipeline

Authenticated, de-duplicated frames from an adapter feed the same device pipeline the plugin
path feeds, attributed to the owning plugin instance. A frame for an unresolvable workload is dropped,
never mis-attributed.

- Snapshots are resync, not replay. A device absent from a snapshot is never deleted, because the protocol
  has no removal message.
- A discovery candidate is never a device. It goes to the candidate pipeline and never back-pressures.
- Plugin-specific DATA frames go to the plugin's ingestor uninterpreted. An unclaimed kind is dropped,
  but observably.
- For a pooled plugin on a cluster, the snapshot entries, states, discoveries and data frames of a
  session at any replica reach the one copy in the pool, each as one call on the instance's grain that is awaited before
  the next frame is read. The order within a session holds. Across two sessions of one workload (a handover between
  replicas while frames are in flight) it does not, and the new session's snapshot re-asserts. One call is bounded by
  its own 30 s, well inside the 270 s after which the gateway closes a stalled session. A snapshot is one dispatch: when
  a hanging pool makes its entries each wait their 30 s, the gateway closes the session after the stall bound and the
  reconnect sends the snapshot again. A failed call drops its frame, logs one error per
  plugin instance every 10 minutes, and again after the instance's lifecycle changes on this replica (a local start or
  stop, or a new incarnation in the pool), and leaves the session open. A call that failed because the pool is not
  connected or could not be reached (a pool restarting, for example) logs at Warning instead, under its own 10-minute
  mute per plugin instance, so that it does not hide an Error of the same instance: the start of the instance after the
  pool returns resyncs the sessions and re-asserts the dropped frame.
- The states of a session belong to one incarnation of the plugin instance: the one this replica observed when the first
  SNAPSHOT frame of the session came (`AdapterSessionStates`). Every state, of a snapshot or live, names that
  incarnation in its call, and the pool refuses it when another one runs or none has started yet
  ([the call envelope](plugins.md#the-envelope-transport)). A new incarnation does not know the devices before
  a snapshot told it, so it would report the state without a type, the device would lose its typed state, and the change
  would start no automation. The refused state is dropped, noted once per session at Information, and comes again with the
  snapshot after the resync, typed and with the previous value still in place. A session whose snapshot met no running
  instance has its states dropped the same way, and one that sends a state before any snapshot gets a warning.
  Discoveries, health and private DATA frames go to whichever incarnation runs, because no snapshot repeats a DATA frame.
- A frame for an instance that is not running is dropped with a warning that names the instance and says nothing can
  interpret the frame.
- When a pooled instance is deleted, a replica that neither served the delete nor answered the instance's spec keeps its
  cached owner and sink for the instance until it restarts. No frames arrive for them, because the workloads are torn
  down before the row is deleted.
- An undeliverable frame warns once per (session, reason), then logs at Debug. Logs never carry the
  device id or payload, because the adapter controls the device id.

The Matter bridge opens a gateway session without being a workload instance. It owns no devices and its
snapshot never enters the device pipeline ([matter-bridge](../operations/matter-bridge.md)).

### The client side, in .NET and Node

The shared session client (`Reeve.Adapters.Protocol` for .NET, `@reeve-iot/workload-client` for Node)
carries the sidecar's obligations so a workload author does not re-derive them.

- Handshake: HELLO then HELLO_ACK within a deadline.
- Reconnect is resync. Buffered incremental frames are discarded just before the SNAPSHOT is sent. A
  snapshot above the gateway's 1 MiB frame cap goes out as several SNAPSHOT frames, and an entry too large
  for a frame of its own fails the session. The outbound queue is bounded and drops the newest frame when
  full, reporting the drop to the caller. Every SNAPSHOT is followed by the last health the adapter
  published. Backoff is bounded exponential with jitter, and a session that served for the backoff cap
  resets it. A CLOSE frame from the gateway after the handshake, such as the resync after an instance start,
  also resets it, so the sidecar's first reconnect attempt comes within the first backoff step.
- Private data kinds: `PublishAsync(payload, dataKind, typeInfo)` (`publishData(payload, dataKind)` in
  Node) sends a kind the gateway hands to the plugin's `IAdapterDataFrameIngestor`. A blank kind, a well-known one (`state`, `discovered`,
  `health`), `snapshot`, and a frame above the 1 MiB cap are refused with an argument error. A data frame
  is best-effort: no snapshot carries it, so a frame the queue dropped is not re-sent. A kind that holds
  current state is re-published from `OnSnapshotSent` (`onSnapshotSent`), which runs after every connect.
- Commands are acked, de-duplicated by `messageId` and handled off the receive loop. A handler fault
  becomes a `handler_error` response.
- Enums serialise as member-name strings parsed by name only (`ColorModel` is the one numeric exception).
  Optional members are omitted, while `null` means "present, no value". The TypeScript constants match the
  C# ones byte for byte.

### Sidecar self-config and self-discovery are self-scoped and default-deny

A sidecar can address only its own instance: the instance id comes from the authenticated principal's
claim, never from a route or body. An unknown or terminating instance answers 404, and a profile without
consented `callsBackendRest` answers 403. The self-config parameters use the
[default-deny mask](#the-parameter-mask-and-its-un-mask-are-one-policy).

Self-discovery (candidates and node hardware inventory) enqueues nothing for an unknown, terminating or
non-consented instance. Batches are capped at 1000 items. A hardware-inventory record is accepted only when its device path lies inside a host
path the operator consented the reporting workload to inspect (`privileges.hostPaths`, which under `/dev`
can only be `/dev/serial` or `/dev/dri`). The node name is still the reporter's own claim: one credential
serves every node of a per-node scan.

## Updates

```text
stage.params -> stage.sidecar -> stage.health-gate -> stage.operator-redeploy
             -> stage.commit-version -> stage.host.plugin-roll -> stage.commit-params
```

An update is a walk over these stages, with a journal on the update row. A failure or an abandon before the
first stage that cannot be undone walks back through the stages entered. Past it, nothing is undone and an
abandon is refused while the walk goes on.

A walk past that point that cannot be planned, or whose stage keeps throwing, records `walkFault` and
`walkFaultSinceUtc` on the update detail. An abandon after a minute of failing is accepted (200) and ends
the update `RollbackFailed` with nothing undone, so the deployment is reconciled by hand. A younger fault
answers 409 with the time from which an abandon is taken.

The sidecar goes first, while the plugin still matches last-known-good, because its rollout is the
fragile step.

### The health gate is certified by the new rollout's own evidence

Health requires provider-ready plus a live gateway session established after the apply whose handshake
echoes the applied spec hash. Protocol compatibility is checked against the running and the incoming
module. A workload that never opens a session is certified by its declared health contract (provider-ready,
or the apply itself for scan-style workloads).

The rollout certifier reads the session registry and is required for `adapter-session`. It is asked under
every mode, so a session with the wrong identity fails the gate under provider-ready too. It reports the
first failing reason of `SpecHashMismatch`, `AppVersionMismatch`, `ApiSchemaMismatch`,
`ProtocolIncompatible`.

A session that echoes the outgoing spec hash is the replaced workload still answering. It is neither a
failure nor a pass: under `adapter-session` the gate keeps waiting, under a provider-ready mode it passes
on provider Ready. While it is not known where the session is, the gate's clock is paused.

### Parameters and the profile commit last

Parameter values are committed only at completion, so a rollback never renders the old manifest against new
parameters. The consented profile of a plugin commits with the version. Until then the rolling containers run the
candidate's spec, so the workloads are judged by the profile of the update's candidate ([the
candidate](../reference/plugin-installs.md#the-candidate)); an update that ends without committing leaves the recorded
profile as it was.

### The commit of the plugin version is a one-way door

`stage.host.plugin-roll` records the candidate on the installation record, the grant and the consent. Once entered it
cannot be rolled back. It waits for no replica: each replica loads the committed version by itself after the update has
ended ([a plugin update across the replicas](cluster.md#a-plugin-update-across-the-replicas)). A commit that fails, such
as a database error, is tried again on the next pass and shows as the update's `walkFault`.

### Edits during an update, and write conflicts

Parameter edits, token rotation and workload commands are rejected while an update is in flight on that
instance. Every route that rotates a workload's gateway token answers `409` with the id of that update and leaves the
tokens and the workload as they were. Changes of a plugin type's permissions and consent, a parameter edit among them, also
answer `409` while an install or update of the type is open and not committed. A parameter edit that loses a write race on the instance row is retried up to
three times while the resolved parameters and network pin are still the ones the edit was judged against.

| Outcome | Answer |
|---|---|
| Another operator changed the parameters or the network pin | `412 Precondition Failed`, nothing written |
| Every attempt lost to other writers | `409 Conflict` with a problem body, nothing written |

The same exception from any other workload endpoint maps to `409`, never `500`.

A parameter edit stores the parameters, the clearing of a network attachment pin and the recorded consent in one
database transaction, which opens after the edit has been judged and approved. If any of them is not stored, or the
request is cancelled before the commit starts, none is. A consent that cannot be stored answers `500` with a problem
body that says nothing was changed; a database outage during that write answers `503` with `Retry-After`, as it does
during the others. The container is woken again after the commit, so it applies what was stored. The
secret binding audit entries are written after the commit: an entry that cannot be written is logged and leaves the
edit standing, and a refused edit records none.

### A host refusal is a 422, except in the artifact render

When Reeve's bootstrap source refuses a workload, commands, volume resize, resource limits, parameter edits
and relocate answer 422 with the reason. The artifact render keeps its 400s. A new refusal must not refuse
a value that stored specs were composed with.

## Reconciliation

The reconciler runs on one replica, under a leader the library elects, driven by cluster nudges, a periodic
resync and gateway presence events.

### The periodic pass is never removed

Watch-based reconciliation is only a trigger optimisation. One loop runs the full pass (status and drift)
every `Workloads:Reconciler:StatusResyncSeconds`. A watch fault or a delete event is never read as "tear
the instance down".

### Apply rules

- Apply with server-side apply and no forcing. A conflict marks the workload failed and names the
  conflicting field manager. Forcing is allowed only during adoption, once, after ownership evidence
  (labels, image reference, volume binding) is verified, never on a name match alone.
- Managed providers pull by immutable digest. A mirror that cannot serve the pinned digest fails the apply,
  so mirrors must retain the previous release's digests or rollback is impossible.
- Every managed object carries prune-suppressing metadata, so a declarative sync does not delete it.
- Volume claims are create-only except an upward size change.
- Desired state comes from the plugin's installed grant version. When neither the installation record nor a
  release row holds a readable manifest of that version, hold. Never fall back to the manifest of a newer parked or a
  rolled-back version.
- A failure inside an authorization or gating path resolves to deny or hold. Secret masking fails closed.
- Every image requires an authored digest.

## Workload logs

### The live tail follows a position, not a text diff

The log stream hub (`/hubs/workload-logs`) compares each read with the last line it sent, by the runtime's
timestamps, so a repeating line does not freeze the tail. When the read no longer holds that line, the
result starts with a gap marker, sent as `isGapMarker`.

## Image pull credentials

Operator-configured registry credentials are matched by host pattern and attached only to TLS registries.
A pull against a plain-HTTP host is refused rather than sending them in the clear. Enabled OCI plugin
repositories that carry a credential also supply one, only for the exact host and port they pull from. The
token is never logged.

## Networking

`network.mode` is `cluster`, `hostNetwork` or `operatorNetwork`, with an attachment list under the last.
Both are synthesized reserved parameters, not manifest fields. A Kubernetes workload on `hostNetwork`
runs without a user namespace even when the switch is on: the instance reports the degradation and the preflight
warns with `feature-degraded:security.userNamespace`.

### Reeve never owns the operator's network

Reeve never creates or deletes a network it did not make. Operator attachment networks are connected to,
never changed or removed, on teardown and uninstall alike. The provider's own network stays beside an
attachment, because replacing it would cut the workload off from a backend on the same host.

### Health listeners bind to all interfaces

Workload authors bind health listeners to all interfaces or the primary one, never to the attachment
address, which the node cannot reach. Otherwise a working workload reads as permanently unhealthy. Under an
attachment, readiness means container-running plus service-endpoint membership, not a probe pass.

### An operator network is judged by name and existence

Reeve judges an attachment by its name and whether an object of that name exists: a Multus
NetworkAttachmentDefinition in the workloads namespace on Kubernetes, a network on the Docker daemon. What
the object contains is the operator's, and no gate reads it. A new name asks for consent again, because
consent records the names
([consent covers names](#consent-covers-what-a-workload-may-do-not-which-bytes-it-runs)).

The install gate, and the day-2 edit gate when the network posture changes, refuse an `operatorNetwork`
workload that names no attachment, a named attachment that is not listed, and a listing that could not be
read (all `network-attachment-exists`). On Kubernetes they also refuse a fan-out workload without a
node-eligibility selector (`network-attachment-node-eligibility`), a warning for any other kind. No check
reads a driver, a published port or IPv6, so a setup that cannot work fails at container start.

### A pin holds the consented names

A workload that resolves to an operator network holds a pin: the mode and the ordered attachment names
taken from consent. The library apply compares the pin with the spec and asks the provider whether each
pinned attachment exists.

| Condition | Result |
|---|---|
| The pin cannot be read, names other attachments, or a named attachment is missing | apply parks as `AttachmentConfigDrifted` |
| The listing faults, is refused or times out | apply parks as `AttachmentExistenceUnverifiable` and is retried; never counted as missing |

A missing attachment refuses a redeploy or a parameter save with the name, and resumes by itself once the
attachment exists again. An unreadable listing is not drift and blocks no unrelated edit.

## The gateway URLs

A sidecar dials the backend over a base address, the gateway URL, onto which Reeve appends
`/ws/workloads/{instanceId}`. There is one per provider:

| Provider | Property | Fallback when blank |
|---|---|---|
| Kubernetes | `gatewayUrl` (an override) | derived from `Workloads:GatewayEndpoint` |
| Docker | `gatewayUrl` | Manual's external URL, then `ws://<BackendServiceName>:<BackendPort>` inside the Docker network, or `ws://127.0.0.1:<BackendPublishedPort>` for a workload on the host network |
| Manual | `externalGatewayUrl` | none |

### Reeve stores them in the provider entries

They are keys inside the provider entries of the workload settings (`providers.docker.gatewayUrl`,
`providers.kubernetes.gatewayUrl`, `providers.manual.externalGatewayUrl`), written with the entry by
`PUT /api/integrations/workload-orchestrator/providers/{provider}` and read back by
`GET /api/integrations/workload-orchestrator/gateway` ([configuration](../operations/configuration.md)). A
URL left out of the body is kept, a null clears it, and the value is stored verbatim. The library never
sees them: the host removes the three keys from the document it serves. With no settings saved there is no
URL ([constraints](constraints.md#the-workload-settings-are-reeves-rows)).

### The workload settings are rows and a pause

`integration.workload_settings` holds one jsonb document per feature key: `providers` (the provider
entries) and `selection` (the selected provider and the registry mirrors). While the deployment declares the
provider entries, a third document, `configured-providers`, lists the providers the declaration names. It is
ignored, and removed by the next write of the entries, when they are no longer declared. Every
secret is protected per field (`enc:` plus a data-protection payload), and a stored secret without the
prefix is refused. The global reconciliation pause lives in `core.runtime_settings`. After a write
has committed, every replica refreshes its snapshot.

The two records are the feature configs `workload-providers` and `workload-orchestrator`. The rows are
their only source, also when the deployment declares the feature
([declared workload settings](#declared-workload-settings-are-written-into-the-rows)). There is no
single-document write:

| Route under `/api/integrations/workload-orchestrator` | Writes |
|---|---|
| `PUT providers/{provider}` | one provider entry |
| `PUT selection` | the selection |
| `PUT reconciliation-paused` | the pause |

A provider or selection write builds the proposed document from the stored one (a masked or omitted secret
keeps the stored value), validates (400 naming the field), and asks the library's judge before anything is
written ([the settings are judged on write](#the-settings-are-judged-on-write)). Consent enforcement runs
after a provider or selection write, never after the pause.

Every write runs one transaction under the advisory lock `WorkloadGatewaySettings_Writers`. Helm `workloads.defaultStorageClassName` seeds the Kubernetes provider's default StorageClass only while
the settings have never been saved. From the first save onward the settings page owns it.

### Declared workload settings are written into the rows

`Managed:WorkloadProviders` and `Managed:WorkloadOrchestrator` declare the two features. A home singleton
([exactly one in the home](constraints.md#exactly-one-in-the-home-is-a-home-singleton)) compares each declaration with
the stored rows when it starts and every 60 seconds, and is the only writer of a declared part. The panel refuses to
edit one. Every replica serves the rows, so no replica serves a declaration that another one does not.

A declared part that equals the settings in memory opens no transaction. For any other, the writer takes the lock of the
panel's writes, reads the rows with their secrets decrypted and compares them with the declaration, whose file and
reference secrets are resolved first. Equal means nothing is written. Otherwise it asks the judge beside the other feature's stored part, in the same transaction:

- An allowed declaration is written like a panel save, and consent is enforced afterwards.
- A refused declaration, an invalid one, or one with a secret that does not resolve leaves the rows as they are and
  raises one `configuration.pending` alert with the reason. The next pass tries again and clears the alert once the
  declaration is written.

A declaration that waits for the other part is judged again in the same pass after that part was written.

The alert carries the code of the refusal: `declaration_invalid` for a declaration that cannot be read or whose content
check fails, otherwise the first of `target_not_configured`, `provider_switch_blocked` and `provider_in_use`. A reason
names instances and volumes, never a secret. The selection answers 400 `provider_not_declared` for a provider the
declared list lacks. The pause is never declared.

Removing a declaration needs no step: the rows hold what was declared and become editable at the next start.

A declaration is the operator's consent to the orchestrator settings and to nothing about a workload: a
declaration that widens a workload's spec suspends it until consent is given in the panel.

While the managed selection names a provider other than the one in force, the host holds a pending switch.
Installs and updates of plugins that declare workloads, restores from a retained volume and adoption answer
409 `provider_switch_pending`, and consent materialisation waits. Purge, retained volumes, orphans,
relocation, per-instance commands and the pause are never held.

### The settings are judged on write

The library's settings judge decides and the host acts on its verdict. The host hands it the proposed
settings and the providers that cannot be a target, which Reeve leaves empty. A
refusal writes nothing.

| Judge rule | Answer |
|---|---|
| A provider switch while non-terminating instances run on the current provider (`provider_switch_blocked`) | 409, with the blocking instances |
| An entry dropped or relocated while instances or retained volumes are bound to it, or the active provider's entry dropped (`provider_in_use`) | 409, each entry with its reason, instances and retained volumes |
| A target that is unavailable (`target_not_configured`), such as a provider with no configured entry | 400 |

The 409 body is `WorkloadSettingsRefusalResponse`, whose `code` names the rule. A save that keeps the
provider and moves nothing is never refused, and instances bound to a third provider do not block. The
pause is not judged.

### The install preflight checks the gateway URL and dials nothing

The preflight reports Manual's `external-gateway-url` and `external-gateway-url-tls`, and Docker's
`docker-gateway-url`, `docker-gateway-url-loopback` and `docker-gateway-reachable`. A loopback or wildcard
host cannot be reached by a container on a shared bridge, and a cluster-internal `.svc` host cannot be
resolved by a sidecar outside the cluster. A well-formed URL the Docker network cannot route to shows up
only after the apply, as a session that never opens.

### The Manual probe reads the handshake's status and speaks only for the base URL

The token-less probe dials the configured gateway URL with a short timeout and classifies the handshake's
HTTP status:

| Response | Verdict |
|---|---|
| 101 | upgrade |
| 101 whose handshake still fails | broken handshake |
| 401 / 403 | reachable, authentication required |
| any other status | reachable base URL, upgrade unknown |
| none | unreachable |

The probe dials the base URL while sidecars dial `/ws/workloads/{id}`, so only an upgrade says anything
about the workload's route. The live session count comes from presence, not from the diagnostics rows.

## Volumes and adoption

Critical retained data (Thread and Matter fabrics, Bluetooth bind keys) is never
auto-deleted. Purge is a manual operator action, and restore is offered when the plugin is installed or the application
deployed again.

Adoption, drift and teardown key on the workload-instance label, never on a reconstructed name
([constraints](constraints.md#retained-workload-data-is-matched-by-label-never-by-name)). Rules to keep:

- Every site that derives a retained physical name goes through one resolver.
- A restored claim is must-exist-else-fail. No path may provision a fresh empty volume in its place.
- A retained name is single-owner: at most one instance may restore it.
- Restore is install-time only: the install of a plugin and the deployment of a Reeve application offer it. A retained
  volume of an application carries the application type as its plugin type.
- A deploy, a new plugin instance, or an install that brings an instance its first containers, whose restore names no
  volume it can claim, is refused: nothing is stored and the retained volume stays on offer. A restore of a volume id that
  more than one workload declares is refused too. A plugin instance that has containers already stays, with its workload
  held.
- Whether a claimed volume still exists is known only at the apply. When it was deleted outside Reeve, the application or
  the plugin is deployed, its workload fails to apply and no volume is created.
- Restore binds only a volume with an active retained-volume row. The teardown of a workload writes one (an uninstall, or
  an update that drops the workload), and so does the adoption of another installation's workload.
- Adoption verifies ownership evidence. No instance here can run the workload of another installation, so adoption removes
  its objects, keeps and relabels its claims and records them as retained volumes. A workload labelled
  `reeve-iot.dev/managed-by: operator` keeps running and becomes managed.
- A claim names its volume in the label `reeve-iot.dev/volume`. Adoption refuses a claim without it rather than guess.

The installation label is co-tenancy hygiene, not a security boundary: anything with API access can forge
it.

## The chart and plugin artifact storage

The chart is restricted by default (non-root, read-only root filesystem, default seccomp, no capabilities).
No plugin ships inside the image. An installed plugin's artifact is in object storage, and a backend pod unpacks it below
`/tmp`, so the chart mounts no volume for plugins.

## The container provider

Only the leader applies container workloads: the replica that holds the engine's home singleton
([running multiple replicas](../operations/running-multiple-replicas.md#the-workloads-engine)). The leadership can move
to any replica, and a leader on another machine that talks to a different daemon could not adopt the previous
host's containers or volumes, so either every backend replica reaches the same daemon, or only one replica runs
([above](#the-docker-provider-drives-the-one-daemon-its-backend-reaches)). A remote TCP daemon is
not supported. Capabilities start from a full drop and add back exactly the consented set. With root not
consented, the image default decides the user.

### Updates are a journaled rename-first recreate

The sequence is pull, stop old, rename old, create new, start new, health-check, remove previous. The
journal is the daemon's own container state: each entry resumes from the containers the daemon reports for
the instance label. On a failed start or health check the candidate is removed and the previous container
is restarted and kept. A removal never removes volumes or the shared network.

Rules a change to this sequence must keep:

- The old container is stopped before it is renamed, so a restart policy cannot resurrect it into a name,
  port or device clash with the new one.
- The resume leg re-runs attachment reconcile before starting an already-created container, because a crash
  between create and connect leaves the right label and no attachment.
- A live container at the target spec hash but with a stale restart nonce counts as old, so an
  operator-triggered restart causes exactly one recreate.

## Troubleshooting

| Symptom | Cause |
|---|---|
| Adapter pods run but never reach healthy in a default-deny cluster | Sidecar pod labels match no existing policy, so egress to the backend is denied. Host-network adapters are not covered by pod-selector rules. |
| A workload waits for its adapter session forever | Read the last connection outcome: no attempt, a TLS failure, a bad token, an instance-id mismatch, or connected without handshake. |
| A Docker workload's session never opens though the preflight passed | The gateway URL is well-formed but the Docker workload network cannot route to it. |
| An update is refused with two protocol versions in the message | The candidate sidecar's protocol floor exceeds this backend's version. Upgrade the backend first. |
| An attachment stops working after a node rebuild | Hand-installed network plugin binaries are lost, and the attachment definition must live in the workload's namespace. A deleted network keeps working for a running pod and fails at the next apply. |
| Workloads run after a database rebuild but Reeve does not list them | The fresh install has a new installation id while the old objects carry the old one, so no instance owns them. [Adopt them and restore their volumes, or copy the data](../operations/backup-and-restore.md#workload-volumes-survived-the-database-did-not). |

## See also

- [integrations.md](integrations.md): the session plane a sidecar speaks.
- [cluster.md](cluster.md): ownership across replicas and a plugin update across them.
- [security/authorization.md](security/authorization.md): permission codes, including `workloads.approve`.
- [security/network-egress.md](security/network-egress.md): outbound guarding.
- [camera-media.md](camera-media.md): how a camera workload is reached.
