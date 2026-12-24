# Plugin trust: what to install, and from whom

Installing a plugin is a trust decision, like installing any other program on your server. This page helps you make it:
how a plugin runs and what it can reach, what a signature proves, and what you agree to when you grant a permission.
How plugins are built, distributed and loaded is in [plugins](../plugins.md).

## How a plugin runs

| | |
|---|---|
| What runs | A .NET assembly in a pool process, or a Linux program (a native plugin) in a process of its own beside it. The pool is a container of its own, a workload the provider creates from the `plugin-pool` manifest ([plugin pools](../../operations/plugin-pools.md)) |
| Isolation | The [pool](../plugins.md#the-connection-of-a-pool) is a container apart from the backend, with the user, files and network its operator gives it, none of which the backend decides (the image's default user is `app`). **Inside the pool a plugin is not contained**: load contexts are for reload, not containment. A native plugin has a process of its own, which [separates it from its neighbours](#what-separates-a-native-plugin) and does not contain it. What a pool shares with the backend is [stated below](#what-a-plugin-of-the-default-pool-shares-with-the-backend) |
| Capabilities | Declared permissions are consent and an audit trail |
| Reach | What the pool process's operating-system user can read or connect to (what its operator gave its container, which in the backend's pod or network namespace includes the backend's loopback, and its vended client reaches the proxy only through the listener configured for pools), and, for a .NET plugin, every binding of the pool by name |
| Use for | Code from a publisher you would trust to run any program on your server |

`Reeve.Application`, `Reeve.Infrastructure` and `Reeve.Domain` are deliberately absent from the shared-assembly list, so
a plugin cannot bind their types through the normal assembly resolution. Plugins are also never handed a raw
cache connection, HTTP client factory, data-protection provider or service provider, and the facades they do get are
built from their grant. All of that narrows accidental coupling and closes the obvious paths. **It
is not a security boundary**: the pool process holds none of the backend's objects, but it runs with the user and
network its operator gives its container (on Kubernetes, the pod's), and code that wants more than its facades
give it can reach it by files, sockets and the host calls of every binding in its pool. Neither is the SDK's `internal` surface: the published `Reeve.PluginAbstractions` grants
internal access to the host's assembly names, which any plugin assembly can take.

.NET plugins are not isolated from each other either.

**The permission model is consent and audit, not
containment** ([constraint](../constraints.md#a-plugin-is-trusted-code-not-a-sandbox)).

## What separates a native plugin

A native plugin runs as the pool's user in the pool's container, in a process of its own. That separates it from the
pool and from the other plugins ([how it runs](../plugins.md#a-native-plugin-runs-in-a-process-of-its-own)):

- A crash ends its own process only.
- It shares no memory with the pool or another plugin, it does not get the pool's token, and it can ask the host only in
  the name of its own instances and scopes.
- On a kernel with Landlock it reads its own build and the system's files and writes one private directory. It reaches
  neither the pool's files nor those of another plugin. On a kernel without Landlock it can read both, the pool's token
  included, and the pool logs a Warning.
- It has a memory limit of its own.

What to know when you rely on this separation:

- **Its network is open.** Nothing enforces which hosts and ports it reaches with its own sockets, the same as for a
  .NET plugin. The granted hosts bind only requests through the egress proxy. A network policy or an egress firewall
  around the pool sets a limit.
- **It shares the pool's user id.**
- **A .NET plugin of the same pool has power over it.** A .NET plugin runs in the pool process, which starts and serves
  the native ones, and can do to them whatever the pool can. Give a native plugin a pool of its own if that matters.

This limits accidents and makes a hostile plugin's work harder. It does not make an untrusted publisher safe: install a
native plugin under the same rule as any other.

## What a plugin of the default pool shares with the backend

A pool runs in a container of its own, and every plugin type runs in the pool it is assigned to. The two ways a
provider runs it differ in what a plugin of the pool reaches of the backend:

| | A pool on Kubernetes | A pool on Docker |
|---|---|---|
| Container, files | Its own container in a Deployment that the workload provider creates from the `plugin-pool` manifest, with a Secret volume that holds the pool token only, an `emptyDir` on the node's disk for the plugin files and a memory `emptyDir` for `/tmp`; none of the backend's volumes | Its own container: the token secret, an anonymous volume for the plugin files, which has no size bound, and a `tmpfs` for `/tmp` |
| Processes and environment | Its own `/proc`, in a pod of its own. Its environment is the one the manifest declares and the provider adds, and none of `backend.extraEnv` | Its own `/proc` and environment |
| Memory | Its own container's resources (the manifest's requests of 100m CPU and 256Mi memory and limits of 2000m CPU and 1024Mi memory) | Its own container's limits, the manifest's: 2000m CPU and 1024Mi memory |
| Network | The network namespace of its own pod (never the node's), not the backend's loopback: what the cluster's network lets a pod reach, the database included unless a network policy of your own stops it | The network `reeve-workloads`: the backend and the other workloads, and not the database |
| IPC namespace, user id | Its own pod's namespace, and the user id 1654 of the image, which the manifest sets as `security.runAsUser` | Its own IPC namespace; user 1654 by default, the manifest's `security.runAsUser` |
| ServiceAccount token | None: the pod mounts no token | Not applicable |

A pool holds the token of its pool, and what its plugins reach through the envelope is what [a pool token
allows](#who-holds-a-pool-token-and-what-it-allows). A multi-replica install runs the same pools ([plugin
pools](../../operations/plugin-pools.md)).
Neither is
a boundary between the plugin types of the pool: the .NET ones share its process, and [what separates a native
one](#what-separates-a-native-plugin) is stated above.

## Who holds a pool token and what it allows

A pool presents a token to the pool cluster endpoints (`/api/pool-cluster/`): `rpt_` and 32 random bytes in the URL-safe
base64 alphabet. Reeve generates it when the pool is deployed or given a new token, and stores its hash and a copy
protected with Data Protection, from which it hands the token to the pool's workload as the provisioned credential
`pool-token`; the panel never shows it. The token is how the pool is authenticated: the endpoints find the pool by the
hash, issue it the certificate of its cluster, and keep its membership and grain state. The silo and gateway ports of the
pool speak TLS and admit only a peer that presents a certificate the backend issued for that token, so a process without
the token reaches neither the store nor the pool's grains. Whoever holds it can start a pool of that id from the backend's
build, and the backend then treats that process as the pool: it serves it the files of every build of the types assigned
to the pool, hands it the configuration and the host calls of every binding the pool holds, and trusts what the pool says
within the bounds below. The token opens no other pool, no API route and no session of a user.

The holders are the backend, whoever can read the pool's container environment or the provider's copy of its secret
(the Docker daemon, a Kubernetes Secret, the files the Manual provider renders), whoever can read the network between a
pool and a backend dialled over `http`, and every .NET plugin in the pool, because it runs in the pool's process and reads
the same variable. A native plugin gets an environment without the token, and Landlock keeps the pool's environment and
files from it; without Landlock it can read the token as well. A plugin that takes the token can dial as its own pool and as no other. Give the pool a new token
when it may have left the pool: the new token restarts the pool's workload with it, so the
old holder is refused at the cluster endpoints. See [plugin
pools](../../operations/plugin-pools.md#the-token-and-its-rotation).

## What the backend takes on trust from a pool

A pool speaks a private envelope protocol to the backend over grain calls, as a peer on the network. Its token admits a
process the operator started from the backend's image, and a .NET plugin in a pool can do everything a pool process can
do over the same grains, so the backend sets a bound wherever it can, and this section names the rest. What the backend
takes on trust from a pool that was admitted:

| What the pool names | Bound | Held in |
|---|---|---|
| Its build and cluster | The build is compared ordinally by each client against the silo's name, and the cluster is the pool's own, named by its id and certified for its token | `PoolRows`, `PoolClusterFilters` |
| The subject and the binding of a `host.*` call | A call without a binding names a plugin instance, which must exist, be enabled and be of an installed type assigned to the pool whose observer took the call, else `instance_unknown`. A call with a binding, a `Guid` in `N` format, must name one of the replica that took it, with its subject, else `instance_unknown`; a binding of the wrong kind is `facade_not_granted`. A .NET plugin can name any instance of its pool and any binding its process holds; the pool passes on the calls of a native plugin only for its own instances and scopes | `HostEndpoints`, `PooledInstanceHosts` |
| A reported certificate rejection | A host of at most 255 characters that reads as a host, a certificate text of 1024, a thumbprint of 128, at most 16 chain statuses of 64 | `EgressHostEndpoints`, `TlsReportLimits` |
| The columns of an audit entry a plugin writes | Cut at 100 characters | `PluginAuditSink` |
| An issue a plugin raises | Metadata up to 32 KiB, a subject of at most 256 characters, a code of at most 128, texts of at most 2000 | `PluginIssueRegistry` |
| A text the pool answers the backend with (a health report, a view, a menu, a discovery item, an onboarding answer, a block's failure) | Cut at 2048 characters | `PoolCallLimits.CutMessage` |
| The type id, digest, path and offset of a plugin file call | A type id of at most 512 characters, a digest of 64 lowercase hexadecimal characters, a path of at most 512 characters that is one of the list's, an offset within the listed size; a read returns at most 256 KiB; the digest must be the one of the build this replica holds of the type, asked by the pool the type is assigned to, else `plugin_files_not_offered`; the pool itself refuses a list whose digest is not the one its spec names; neither call names or answers a directory of the host | `PluginFilesHostEndpoints`, `PoolPluginFiles`, `PluginFilesLimits` |
| The meters a pool declares | At most 256 meters net of the emptied ones and at most 1024 instruments net of the completed ones, names, units, descriptions, tags, series and buckets within the limits of `MetricsWireLimits`; a mirror of a pool process lives until its silo leaves the pool's membership or its pool replica leaves the registry; the limits count for each pool process; a replica mirrors at most 20 processes of a pool and answers the report of a further one `busy`, a report that reaches a mirror already released is answered `busy` too | `MirroredMeters`, `PooledPluginMeters.MaxMirroredProcesses` |
| The size of a call | At most 1 MiB, else `request_too_large` or `response_too_large` | `PoolPayloadLimits` |
| The host calls it makes at once | At most 64 are handled for each pool process (silo), the next from that process is answered `busy`; at most 20 process names are tracked at once and a call under a further name is answered `busy`; calls that name no process share one count of 64 | `PoolCallLimits.MaxConcurrentInbound`, `InboundSlots.MaxCallerNames` |
| The shape of a payload | A record that does not match its type is answered `malformed_request` and no handler runs | `EnvelopeDispatcher`, the serializer contexts of the protocol library |

Four things the backend takes on trust without a bound:

- The mirrored meters' cap is net of completions. The backend counts an instrument that the pool completed as gone, and
  completing it clears its observed values only: the meter keeps the instrument, and a meter is disposed only with its
  last one. A pool that completes and recreates instruments in a meter that keeps another grows the backend's meters
  until its replica leaves the registry, and the 768 KiB of `MetricsWireLimits.MaxReportBytes`
  is the pool's own cap on the report it builds, not one the backend enforces; the backend's bound is the call size.
- The budget of a plugin. The limits on outstanding and queued calls per owner are kept by the side that sends the call,
  which for a host call is the pool. The backend bounds the host calls of a pool by process name, at most 64 at a time
  for each of at most 20 names, plus 64 for the calls that name none, so at most 21 times 64 at once, and the name is
  taken as the pool sends it. It holds no budget of outstanding or queued calls per plugin or per binding, because a
  pool can name any instance and any binding it holds.
- The deadline of a host call. It is the one the pool sends: a request without one ends with its handler or a cancellation, and a deadline of zero or less is refused. A handler that runs another party, such as a pooled
  peer, carries a bound of its own.
- The depth of a peer call. The backend takes the depth `host.peers.invoke` carries as given within 0 to 8 and refuses
  another with `malformed_request`; a pool that sends a lower depth lifts the limit of 8 for its calls.

The trust runs the other way for one item: a request that names an assembly (`ScopeGrant`, `DescribeTypeRequest`)
carries a files digest and the path of the entry within the build. A pool has no access to the backend's file system:
the backend serves it the files of a build only through the two calls in the table above, and the pool loads its own
fetched copy. The pool checks each fetched file against the size and the SHA-256 of the list the same backend sent, and
checks the copy again before a load, which detects a damaged transfer or a copy that changed on the pool's disk, not a
backend that names another build. The architecture of a pool is in [plugins](../plugins.md#the-connection-of-a-pool),
and the copies a pool keeps are in [security boundaries](known-limitations.md#a-plugin-is-trusted-code).

## Signing

Releases are signed with ML-DSA-65 (FIPS 204, verified through the platform's `MLDsa`): a build over the digest of its file listing, a single file over its SHA-256,
each together with the digest of the manifest ([the exact payloads](../../reference/plugin-distribution.md#signing)). Verification runs **before** the
anomaly acknowledgement, so consent, acknowledged anomalies and auto-update approval can never bypass
a signature requirement.

- A key pinned on a repository **wins outright**. The operator's globally trusted key list is not
  consulted for that repository at all. A deliberate narrowing must not be silently undone.
- With no pin, every active trusted key is tried, oldest trust decision first.
- The trusted and revoked keys are read through one source on every verification, so a trust or a revoke takes effect on
  every replica on its next read, with no restart.
  The source is the table, or, when the deployment declares `Managed:TrustedKeys`, the validated lists the replica holds
  in memory, which its own configuration reload swaps; the choice is fixed until the next restart and a managed list is
  not writable through the API.
- The recorded signature verdict of an installed plugin is what a replica judges it by: the Verified badge, the update
  anomaly check and, under `Plugins:RequireSignature`, whether the type is offered at all. The [plugin
  upkeep](../../reference/plugin-installs.md#the-plugin-upkeep) compares the trusted and revoked keys with those of its last
  check every 15 seconds and verifies the installed builds again when they differ. An install applies a revoke at once. An
  installed plugin whose key was revoked is withdrawn from every replica, and its instances stop, once that check has
  recorded the new verdict. A build that cannot be opened for the check keeps its verdict, is named in the log and is
  checked again after 15 minutes.
- A `reeve-build-v1:` payload and a signature over a manifest that changed after signing read `VerificationFailed`,
  provided some key accepts the manifest's signer; with no such key the release reads `Unsigned` (`key_not_configured`),
  as any other release does.
- An installed release whose manifest carries an Ed25519 signature (top level or per build) is not judged by that
  verdict at all: one classifier reads the manifest text before any other reader parses it, and every reader (restore,
  boot reconciliation, catalogue, load, install) refuses it with `signature_retired`. The update check counts it as a
  signed release, so a candidate that is unsigned or unverified raises `signature_dropped`, whatever verdict is
  stored.
- A platform whose crypto provider has no ML-DSA-65 verifies nothing: the host refuses to start while
  `Plugins:RequireSignature` is on, and otherwise records `ml_dsa_unsupported`.
- A repository with no key at all yields "unsigned", never "verified".
- A key a publisher's index advertises is only a proposal: whoever can replace the index could replace the
  key, so only an operator trusts or pins one. A proposed key rotation waits for the operator rather than
  auto-applying.
- The one exception is rooted in the host build, not in an index: the official Reeve publisher key ships with the
  host as a row of the trusted list, so first-party releases verify from the first boot. The operator can revoke
  it and nothing writes it back; a deployment that declares `Managed:TrustedKeys` trusts it only if it lists it
  ([the official publisher key](../../reference/plugin-distribution.md#the-official-publisher-key-is-built-in)).

Signature enforcement is off by default: an install proceeds and the verification status is recorded
and badged. With `Plugins:RequireSignature` on, an unverified install is refused whichever provider
it comes from (a GitHub release, a GitLab release or an OCI registry), before the host judges the
declaration; the partial artefact is removed and no instance row is created.
A signature covers every file of
its build, not only the entry file, so a dependency or native library swapped by whoever can publish to the
repository fails verification. The digest an index names for an OCI artefact proves only that
the bytes are the ones the index meant; it says nothing about who built them, so it never stands in for a
signature.

The catalogue's verified badge is computed from `Plugins:VerifiedPublicKeys` and the built-in official publisher key,
and only for an installation whose signature verified. **A plugin author cannot set it from the manifest**, and there
is no author-declared quality tier: provenance is the only trust signal. Signing is the author's choice. For an
unsigned plugin, the update review shows you when the identity behind a release has changed, and waits for your
decision.

A signed plugin still has the full power of the pool process once loaded. A signature tells you *who* built the
artefact, not what it does.

## Permissions and the install gate

A manifest declares the permissions, device-type scope and outbound host patterns the plugin wants.
At install the operator sees the request and grants explicitly; the stored grant is clamped to what
the manifest asked for, so an unattended update can never silently widen it
([constraint](../constraints.md#granted-is-clamped-to-requested-and-the-code-set-is-closed)). A code outside the
closed set is refused, `mqtt.outbound` included: a plugin that talks to an MQTT broker opens its own connection.

**A permission marked required is a hard precondition, not advice.** A plugin that cannot function
without a capability should not reach a half-working installed state that reports unhealthy forever.

- An operator-initiated install whose grant withholds a required permission is **refused outright** and
  audited. The install answers 422 and a permissions edit that drops a granted required code answers 409,
  both with the reason `required_permissions_missing` and the codes in `missingRequiredCodes`. There is no
  override.
- An unattended update that newly marks a permission required **parks** instead of installing, and so does one
  that requests a network host its installed release did not (`hosts_changed`). Approving that park grants only
  the new hosts; a host the owner withheld stays withheld. An unattended update never runs with a device type the
  installed release was not granted. When an installed release names its device types, none of them is granted,
  and the candidate asks for all types, it parks as `device_types_need_choice`, because the empty list would mean
  all types; so does any device-scoped candidate while the installed release's manifest cannot be read. Approving
  adds only the device types the candidate requests beyond the installed release.

Create and update apply asymmetric rules on purpose. Creating a grant applies an *end-state* rule: it
must contain every required code. Updating one applies a *transition* rule: only removing a
currently-granted required code is refused. Grants narrowed while a permission was still advisory stay
editable instead of being permanently trapped.

## Privileged workloads

Some plugins ship a container workload alongside the half that runs in a pool. Whether an update escalates privilege is
computed **server-side**, by comparing the recorded consented profile against a profile derived from the release
manifest and the resubmitted parameters
([constraint](../constraints.md#the-server-decides-whether-a-privileged-update-needs-fresh-consent)). The browser
cannot manufacture coverage: a parameter reaching a wider posture widens the candidate, which is the side tested for
containment. Privileged fields are disclosed verbatim at consent, so you see exactly what you approve. There is no
deny-list behind it, because one would be easy to get around.

Coverage by a prior install is the only way to skip a fresh acknowledgement. The evaluation fails
closed on a fresh install, a missing recorded profile, an added workload, or any derivation error, and
it writes its own audit action when coverage is used.

Approving a privileged deployment needs `workloads.approve`, an Administrator-only code (see
[authorization](authorization.md#paired-codes-and-administrator-only-codes)). Minting or revealing a live
workload credential needs it too, and is checked before any instance is resolved. A workload's parameter
reads use a default-deny mask: a value is returned only when the manifest positively proves it non-secret.

**Consent covers the profile of a workload and not its image digest**, so approve a privileged workload only from a
publisher you trust with later releases too. A new build of an already-consented privileged plugin's workload
auto-applies with no consent signal. The change is visible afterwards in the informational note and the audit trail,
but nothing withholds it. Consent does not record which exact bytes were approved, because a digest axis would demand a
manual acknowledgement for every release of every privileged plugin.

## The Docker socket

The Docker workload provider drives the host's Docker daemon through its socket. The overlay
`docker-compose.docker-workloads.yml`, which `setup.sh` turns on, mounts it together with the socket's group
([deployment](../../operations/deployment.md#the-docker-socket)). Without the overlay the Automatic provider setting resolves to Manual. The Helm chart never mounts a socket; its Kubernetes
provider works through a namespaced Role. The overlay refuses an unset `DOCKER_GID`.

**What the socket grants.** The socket is the daemon's full API with no authorisation of its own. Whoever can
open it can create a container that is privileged, runs in the host's PID and network namespaces, and
bind-mounts the host's root filesystem. With Docker in its default mode that is root on the host, not a narrower Docker
permission; with rootless Docker it is what the user who runs the daemon may do.

**Who holds it.** Only the backend process. Plugins and workflow scripts run in a pool, a container of its own that does not get the
socket (see [how a plugin runs](#how-a-plugin-runs)). A
remote-code-execution bug in the backend, or in any library it loads, holds it too.

**A read-only mount restricts nothing.** `:ro` on the socket's bind mount stops the container from replacing
or removing the socket file. Connecting to a Unix socket is not a write to the filesystem, so every API call,
container creation included, still goes through.

**A socket proxy cannot narrow it enough.** A filtering proxy decides by HTTP method and path: it can refuse
`/exec` or `/swarm`, but the provider needs `POST /containers/create`, and the dangerous part of that call
is its JSON body (`Privileged`, `Binds`, `CapAdd`, `Devices`, `PidMode`, `NetworkMode`, `UsernsMode`). An
off-the-shelf proxy does not read the body. A proxy that did would still have to admit the privileged
settings an operator consents to for a privileged workload (see [privileged workloads](#privileged-workloads)),
so it would admit them for any caller.

**Hardening options**, strongest first:

| Option | What it changes |
|---|---|
| The Manual provider | No socket at all. Reeve renders the workload artifacts and you run them with your own tooling |
| The Kubernetes provider | The backend holds a namespaced Role, not a node's daemon. The namespace's Pod Security Admission level decides how privileged a workload may be, and workloads can run in user namespaces (`hostUsers: false`) |
| A dedicated virtual machine | Run the whole stack on a VM that holds nothing else, so root on that host is root on a disposable machine. A remote daemon is not supported, so the daemon runs on the same VM |
| Rootless Docker, or rootless Podman | The daemon runs as an unprivileged user, so its socket grants that user, not root. `setup.sh` recognises rootless Docker and mounts its socket. Device passthrough, host networking and privileged workloads are limited or unavailable; Podman is supported best-effort through its Docker-compatible socket |
| `userns-remap` | Root inside a container maps to an unprivileged host range, which contains a workload that breaks out. It does not contain a socket holder: the API lets a caller ask for `UsernsMode: host` and a privileged container |

## Operator checklist

1. **Know the publisher.** Install their plugin only if you would run their other software on this host too. This is the
   control that counts, and the steps below only support it.
2. **Turn on signature enforcement** once your trusted key list reflects the publishers you actually
   use.
3. **Pin a key on a repository** you want narrowed, and remember the pin is exclusive.
4. **Read the permission request**, especially outbound hosts and any privileged
   workload.
5. **Grant the narrowest device-type scope** the plugin needs.
6. **Watch the blocked-egress log** after installing something new; see
   [network egress](network-egress.md).
7. **Review parked updates** rather than approving them unread; a park means the release asked for
   something the current grant does not give.
8. **Consider rootless Docker** for a Compose install, so that the backend's Docker socket does not grant root on
   the machine; see [the Docker socket](#the-docker-socket).

## Why a park or a refusal happened

| Outcome | Cause |
|---|---|
| The install is refused outright | A required permission was withheld in the submitted grant, or signature enforcement is on and the release did not verify |
| An update sits parked | The release newly marks a permission required that the current grant withholds, requests a network host the installed release did not, or the signing key changed, or the signature was dropped |
| Status reads "unsigned" | The release carries no signature, or no trusted or pinned key can check it; this is never upgraded to "verified" |
| A plugin reaches nothing on the network | Its host allowlist, an always-closed address, or an empty or invalid address in a field its config host token reads; see [network egress](network-egress.md) |
