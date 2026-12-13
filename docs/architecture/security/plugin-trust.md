# Plugin trust: what to install, and from whom

Installing a plugin is a trust decision. This page states exactly what that decision buys you, and
what it does not. How plugins are built, distributed and loaded is in [plugins](../plugins.md).

## The two lanes

| | Native lane | Sandboxed (WASM) lane |
|---|---|---|
| What runs | A .NET assembly in a pool process: the default pool, a child of the backend in its container unless `Plugins:Pools:Default:Launch` is `None` (the Helm chart's default runs it as a container of the backend pod, `docker-compose.yml` as a service), or a pool the operator runs in a container of its own | A WebAssembly guest behind a host-function ABI |
| Isolation | **None.** A pool process the backend launches shares the backend's operating-system user, container and network; a [pool that connects](../plugins.md#a-pool-that-connects-from-outside) has the user, files and network its operator gives its container, none of which the backend decides (the image's default user is `app`); load contexts are for reload, not containment. What the default pool shares with the backend in each of its modes is [stated below](#what-a-plugin-of-the-default-pool-shares-with-the-backend) | Real. A memory cap and a per-call time limit on every module |
| Capabilities | Declared permissions are consent and an audit trail | Each capability is a host function callable only when granted |
| Reach | What the pool process's operating-system user can read or connect to (for a pool the backend launches, the backend's container; for a pool that connects from outside, what its operator gave its container, which in the backend's pod or network namespace includes the backend's loopback, and its vended client reaches the proxy only through the network listener configured for such pools), and every binding of the pool by name | Only what was granted |
| Use for | Code from a publisher you would trust to run any program on your server | Community code |
| Status | Stable | [Experimental](../plugins.md#the-wasm-lane-is-experimental): unproven in use, and a release may change or remove it |

`Reeve.Application`, `Reeve.Infrastructure` and `Reeve.Domain` are deliberately absent from the shared-assembly list, so
a native plugin cannot bind their types through the normal assembly resolution. Plugins are also never handed a raw
cache connection, HTTP client factory, data-protection provider or service provider, and the facades they do get are
built from their grant. For a native plugin all of that narrows accidental coupling and closes the obvious paths. **It
is not a security boundary**: the pool process holds none of the backend's objects, but a pool process the backend
launches runs as the backend's operating-system user with the backend's network, and a pool that connects from outside
with the user and network its operator gives its container (for the default pool as a sidecar, the pod's), and code that
wants more than its facades give it can reach it by files, sockets and the host calls of every binding in its pool. The
facades are a real boundary only for the WASM lane. Neither is the SDK's `internal` surface: the published
`Reeve.PluginAbstractions` grants internal access to the host's assembly names, which any plugin assembly can take.

Native plugins are not isolated from each other either.

**For a native plugin, the permission model is consent and audit, not
containment** ([constraint](../constraints.md#a-native-plugin-is-trusted-code-not-a-sandbox)).

## What a plugin of the default pool shares with the backend

The default pool runs in one of three ways, and every native plugin type that is not assigned to another pool runs in
it. The three differ in what a plugin of the pool reaches of the backend:

| | A child process of the backend | A sidecar of the backend pod (the chart's default) | A service of the Compose stack (`docker-compose.yml`) |
|---|---|---|---|
| Container, files | The backend's: the image, its `/tmp`, the plugins volume and every volume and secret the backend mounts | Its own container, with a Secret volume that holds the pool token only, an `emptyDir` for the plugin files and an `emptyDir` for `/tmp`; none of the backend's volumes | Its own container: the token secret, a volume for the plugin files and a `tmpfs` for `/tmp` |
| Processes and environment | The backend's `/proc`: its process list and its environment, with the user the backend runs as | Its own `/proc`: the pod does not share its process namespace. Its environment is its own, the chart's and `defaultPool.extraEnv`, and none of `backend.extraEnv` | Its own, as the sidecar |
| Memory | The memory limit of the backend's container | Its own container's resources (`defaultPool.resources`, by default a request and no limit) | Its own limit of 1G |
| Network | The backend's, loopback included | The pod's network namespace, so the backend's loopback and the backend's network policy: the database, Redis and the other peers the policy admits | The stack's default network: the backend and every other service of it, the database and Redis included by network, whose passwords only the backend mounts |
| IPC namespace, user id | The backend's | The pod's namespace, and the user id of the backend's security context | Its own IPC namespace; the image's user, the same as the backend's |
| ServiceAccount token | Reads the backend's, which the backend container mounts | None: the pod mounts no token by itself, and only the backend container holds the projected token | Not applicable |

Containers of a pod share its network namespace and can use inter-process communication between them
([pods](https://kubernetes.io/docs/concepts/workloads/pods/)). A pool that is a sidecar or a service connects as every
pool that connects does: it holds the token of the pool `default`, and what its plugins reach through the session is
what [a pool token allows](#who-holds-a-pool-token-and-what-it-allows). A clustered install keeps the child process, because the chart refuses the sidecar on a clustered backend
([the default pool](../../operations/helm-values.md#the-default-pool)). In safe mode
the pool gateway answers 503 and the sidecar keeps dialling ([the route and the order of its
refusals](../plugins.md#the-route-and-the-order-of-its-refusals)). None of the three is a boundary between the plugin
types of the pool: they share its process.

## Who holds a pool token and what it allows

A pool that connects from outside presents a token to `/ws/pools/{pool id}`: `rpt_` and 32 random bytes in the URL-safe
base64 alphabet. The backend stores only its hash, the panel shows the token once, at the creation of the pool or at a
rotation, and `Managed:Pools` takes it from the operator's own file, secret or environment. Whoever holds it can start a
pool of that id from the backend's build, and the backend then treats that process as the pool: it serves it the files
of every build of the types assigned to the pool, hands it the configuration and the host calls of every binding the
pool holds, and trusts what the pool says within the bounds below. The token opens no other pool, no API route and no
session of a user, and the pool holds one session at a time, so a second holder is refused with `pool_already_connected`
while the first is connected.

The holders are the operator, whoever can read the container's environment or the secret file, whoever can read the
network between a pool and a backend dialled over `http`, and every plugin in the pool, because a plugin runs as the
pool's user and reads the same variable or file. A plugin that takes the token can dial as its own pool and as no
other. Keep the token in a file in a directory only the operator can read, never in a variable, and rotate it when it
may have left the pool: a rotation ends the live session, so the old holder is refused. See [plugin
pools](../../operations/plugin-pools.md#the-token-and-its-rotation).

## What the backend takes on trust from a pool

A pool speaks a private protocol to the backend, as a child process or, for a pool that connects from outside, as a peer
on the network. Its token admits a process the operator started from the backend's image, and a plugin in the default
pool can do everything a pool process can do over the same protocol, so the backend bounds what it can, names what it
cannot, and adds no bound in the name of a pool that connects from outside. What the backend takes on trust from a pool
that was admitted:

| What the pool names | Bound | Held in |
|---|---|---|
| Its build, pool id and replica id in the hello | The build is compared ordinally; for a [pool that connects](../plugins.md#a-pool-that-connects-from-outside) the pool id must be the route's, the replica id must not be published now, and the pool presents its token; the hello of a pool the backend launches must name `default` and the replica id the backend launched, else `replica_unexpected` | `PoolHandshake`, `DefaultPoolSupervisor`, `ExternalPoolSessions`, `PoolGatewayEndpoint` |
| The binding and the subject of a `host.*` call | The binding must be one of the calling replica's, as a `Guid` in `N` format, and its subject the request's, else `instance_unknown`; a binding of the wrong kind is `facade_not_granted`. The pool holds every binding of its process, so a plugin can name any of them | `HostEndpoints` |
| The text of a log entry and its event name | Cut at 4096 and 256 characters; the level must be a defined one | `BaselineHostEndpoints`, `LogWireLimits` |
| A reported certificate rejection | A host of at most 255 characters that reads as a host, a certificate text of 1024, a thumbprint of 128, at most 16 chain statuses of 64 | `EgressHostEndpoints`, `TlsReportLimits` |
| The leases an instance holds | At most 256 per instance | `PooledLeases`, `LeaseWireLimits` |
| The columns of an audit entry a plugin writes | Cut at 100 characters | `PluginAuditSink` |
| An issue a plugin raises | Metadata up to 32 KiB, a subject of at most 256 characters, a code of at most 128, texts of at most 2000 | `PluginIssueRegistry` |
| A text the pool answers the backend with (a health report, a view, a menu, a discovery item, an onboarding answer, a block's failure) | Cut at 2048 characters | `PoolCallLimits.CutMessage` |
| The type id, digest, path and offset of a plugin file call | A type id of at most 512 characters, a digest of 64 lowercase hexadecimal characters, a path of at most 512 characters that is one of the offered list's, an offset within the listed size; a read returns at most 256 KiB; the build must have been offered to this replica in this session, else `plugin_files_not_offered`; neither call names or answers a directory of the host | `PluginFilesHostEndpoints`, `PoolFileOffers`, `PluginFilesLimits` |
| The meters a pool declares | At most 256 meters net of the emptied ones and at most 1024 instruments net of the completed ones, names, units, descriptions, tags, series and buckets within the limits of `MetricsWireLimits`; a mirror lives until its session ends | `MirroredMeters`, `PooledPluginMeters` |
| The size of a frame | At most 1 MiB, else the session ends with `frame_too_large` | `PoolFrameCodec` |
| The host calls it makes at once | At most 64 are handled, the next is answered `busy` | `PoolSession`, `PoolSessionOptions` |
| That it is alive | A frame of any kind within three heartbeat intervals, else the session ends | `PoolSession` |
| The shape of a payload | A record that does not match its type is answered `malformed_request` and no handler runs | `PoolSession`, the serializer contexts of the protocol library |

Six things the backend takes on trust without a bound:

- The count of log entries in a frame. Each entry is cut, and the frame is at most 1 MiB, but the backend writes every
  entry to the log of the instance's binding, so a pool can fill that log at the speed of the session.
- The mirrored meters' cap is net of completions. The backend counts an instrument that the pool completed as gone, and
  completing it clears its observed values only: the meter keeps the instrument, and a meter is disposed only with its
  last one. A pool that completes and recreates instruments in a meter that keeps another grows the backend's meters
  until its session ends, and the 768 KiB of `MetricsWireLimits.MaxReportBytes`
  is the pool's own cap on the report it builds, not one the backend enforces; the backend's bound is the frame.
- A peer that sends heartbeats and does not read. Any frame received counts as liveness and a write has no time limit of
  its own, so nothing ends such a session: the backend's calls through it end at their own deadlines, and the operator
  ends it by rotating the token or deleting the pool.
- The budget of a plugin. The limits on outstanding and queued calls per owner are kept by the side that sends the call,
  which for a host call is the pool. The backend bounds the host calls of a pool as a whole, at most 64 at a time as
  the table above says, and holds no budget of outstanding or queued calls per plugin or per binding, because a pool
  can name any binding it holds.
- The deadline of a host call. It is the one the pool sends: a request without one ends with its handler, a cancel frame
  or the session, and a deadline of zero or less ends the session. A handler that runs another party, such as a pooled
  peer, carries a bound of its own.
- The depth of a peer call. The backend takes the depth `host.peers.invoke` carries as given within 0 to 8 and refuses
  another with `malformed_request`; a pool that sends a lower depth lifts the limit of 8 for its calls.

The trust runs the other way for one item: a request that names an assembly (`ScopeGrant`, `DescribeTypeRequest`)
carries the backend's absolute path, which a pool opens as given, except for a pool that connects from outside. A pool
that connects from outside has no access to the backend's file system: its requests carry a files digest and the path of
the entry within the build, the backend serves it the files of a build only through the two calls in the table above,
and the pool loads its own fetched copy. The pool checks each fetched file against the size and the SHA-256 of the list
the same backend sent, and checks the copy again before a load, which detects a damaged transfer or a copy that changed
on the pool's disk, not a backend that names another build. The architecture of a pool that connects from outside is in
[plugins](../plugins.md#a-pool-that-connects-from-outside), and the copies a pool keeps are in
[known limitations](known-limitations.md#a-native-plugin-is-not-contained).

## Signing

Releases are signed with ML-DSA-65 (FIPS 204, verified through the platform's `MLDsa`): a native build over the digest of its file listing, a single file over its SHA-256,
each together with the digest of the manifest ([the exact payloads](../../reference/plugin-distribution.md#signing)). Verification runs **before** the
anomaly acknowledgement, so consent, acknowledged anomalies and auto-update approval can never bypass
a signature requirement.

- A key pinned on a repository **wins outright**. The operator's globally trusted key list is not
  consulted for that repository at all. A deliberate narrowing must not be silently undone.
- With no pin, every active trusted key is tried, oldest trust decision first.
- The trusted and revoked keys are read through one source on every verification, so a trust or a revoke takes effect on
  every replica on its next read, with no restart. An instance start applies the revoked-key rule with the same read.
  The source is the table, or, when the deployment declares `Managed:TrustedKeys`, the validated lists the replica holds
  in memory, which its own configuration reload swaps; the choice is fixed until the next restart and a managed list is
  not writable through the API.
- The recorded signature verdicts of the installed plugins (the Verified badge and the update anomaly check) are
  refreshed by one owned job, never by the request that wrote a key. A trust or revoke through the API wakes the job, so
  the verdicts follow within seconds (at most 30 seconds when the wake is lost); a declared change is picked up on the
  job's next 30-second check. Verification and an instance start do not wait for it: a revoke is in force at once,
  except for an instance start's kept verdict on another replica, which is dropped when the wake arrives. An instance
  start under `Plugins:RequireSignature` keeps its signature verdict per entry file, and every replica drops those
  verdicts on the same wake (and on a managed list's reload, which is local to each replica), so the next start after a
  revoke or a trust is judged again. The cluster-bus wake is best effort: a replica that misses it keeps those verdicts
  until the entry file changes or the replica restarts.
- A `reeve-build-v1:` payload and a signature over a manifest that changed after signing read `VerificationFailed`,
  provided some key accepts the manifest's signer; with no such key the release reads `Unsigned` (`key_not_configured`),
  as any other release does.
- An installed release whose manifest carries an Ed25519 signature (top level or per build) is not judged by that
  verdict at all: one classifier reads the manifest text before any other reader parses it, and every reader (restore,
  boot reconciliation, catalogue, load, install) refuses it with `signature_retired`. The update check counts it as a
  signed release, so a native candidate that is unsigned or unverified raises `signature_dropped`, whatever verdict is
  stored (update anomaly rules do not cover WASM candidates).
- A platform whose crypto provider has no ML-DSA-65 verifies nothing: the host refuses to start while
  `Plugins:RequireSignature` or `Plugins:RequireSignatureWasm` is on, and otherwise records `ml_dsa_unsupported`.
- A repository with no key at all yields "unsigned", never "verified".
- A key a publisher's index advertises is only a proposal: whoever can replace the index could replace the
  key, so only an operator trusts or pins one. A proposed key rotation waits for the operator rather than
  auto-applying.
- The one exception is rooted in the host build, not in an index: the official Reeve publisher key ships with the
  host as a row of the trusted list, so first-party releases verify from the first boot. The operator can revoke
  it and nothing writes it back; a deployment that declares `Managed:TrustedKeys` trusts it only if it lists it
  ([the official publisher key](../../reference/plugin-distribution.md#the-official-publisher-key-is-built-in)).

Signature enforcement is off by default: an install proceeds and the verification status is recorded
and badged. With `Plugins:RequireSignature` on, an unverified native install is refused whichever provider
it comes from (a GitHub release, a GitLab release or an OCI registry), before the host judges the
declaration; the partial artefact is removed and no instance row is created. `Plugins:RequireSignatureWasm` is
the same rule for the WASM lane, and it also applies when a replica re-pulls a WASM module, from the
repository or from the cluster's stored copy, and every time the host registers a module at boot or after an
install. At registration the keys come from the installation's repository pin and the trusted list, less the revoked
keys, exactly as for a native plugin; a `publicKey` the module's own manifest names is never one of them, so revoking
a key stops a module signed with it from loading on the next registration. A native signature covers every file of
its build, not only the entry assembly, so a dependency or native library swapped by whoever can publish to the
repository fails verification. The digest an index names for an OCI artefact proves only that
the bytes are the ones the index meant; it says nothing about who built them, so it never stands in for a
signature.

The catalogue's verified badge is computed from `Plugins:VerifiedPublicKeys` and the built-in official publisher key,
and only for an installation whose signature verified. **A plugin author cannot
set it from the manifest**, and there is no author-declared quality tier or certification programme: a
self-declared tier signals nothing, and provenance is the only trust signal. Signatures are not forced on
every plugin, because the project runs no key infrastructure for third-party authors; the update-review path
handles a takeover instead.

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

Some plugins ship a container workload alongside the half that runs in a pool. Whether an update escalates
privilege is computed **server-side**, by comparing the recorded consented profile against a profile
derived from the release manifest and the resubmitted parameters
([constraint](../constraints.md#the-server-decides-whether-a-privileged-update-needs-fresh-consent)). The browser cannot manufacture
coverage: a parameter reaching a wider posture widens the candidate, which is the side tested for
containment. Privileged fields are disclosed verbatim at consent rather than blocked by a deny-list, which
would be both circumventable and paternalistic.

Coverage by a prior install is the only way to skip a fresh acknowledgement. The evaluation fails
closed on a fresh install, a missing recorded profile, an added workload, or any derivation error, and
it writes its own audit action when coverage is used.

Approving a privileged deployment needs `workloads.approve`, an Administrator-only code (see
[authorization](authorization.md#paired-codes-and-administrator-only-codes)). Minting or revealing a live
workload credential needs it too, and is checked before any instance is resolved. A workload's parameter
reads use a default-deny mask: a value is returned only when the manifest positively proves it non-secret.

**Operator caveat: the workload image digest is deliberately not a consent axis.** A new build of an
already-consented privileged plugin's workload auto-applies with no consent signal. The change is
visible afterwards in the informational note and the audit trail, but nothing withholds it. Consent does not
record which exact bytes were approved, because a digest axis would demand a manual acknowledgement for every
release of every privileged plugin.

## The Docker socket

The Docker workload provider drives the host's Docker daemon through `/var/run/docker.sock`. The Compose
stack leaves the socket out: it is mounted, together with the socket's group, only by the opt-in
`docker-compose.docker-workloads.yml` overlay ([deployment](../../operations/deployment.md#the-docker-socket)).
Without it the Automatic provider setting resolves to Manual. The Helm chart never mounts a socket; its Kubernetes
provider works through a namespaced Role. The overlay refuses an unset `DOCKER_GID`.

**What the socket grants.** The socket is the daemon's full API with no authorisation of its own. Whoever can
open it can create a container that is privileged, runs in the host's PID and network namespaces, and
bind-mounts the host's root filesystem. That is root on the host, not a narrower Docker permission.

**Who holds it.** Everything that runs in the backend process or in the pool process it launches, its child: the host
itself, every native plugin of a pool it launches (see [the two lanes](#the-two-lanes)) and every workflow script. A
pool that connects, the default pool of the chart's sidecar and of the Compose service included, runs in a container of
its own and holds the socket only where the operator mounted it.
A native plugin needs no permission to reach the socket; it opens the same file the provider does. A
remote-code-execution bug in the backend, or in any library it loads, is root on the host too.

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
| Rootless Docker, or rootless Podman | The daemon runs as an unprivileged user, so its socket grants that user, not root. Bind that socket to `/var/run/docker.sock` in the backend in place of the host's, and make sure the backend's user can open it. Device passthrough, host networking and privileged workloads are limited or unavailable; Podman is supported best-effort through its Docker-compatible socket |
| `userns-remap` | Root inside a container maps to an unprivileged host range, which contains a workload that breaks out. It does not contain a socket holder: the API lets a caller ask for `UsernsMode: host` and a privileged container |

## Operator checklist

1. **Know the publisher.** For the native lane this is the whole control. Would you run their other
   software on this host?
2. **Prefer the sandboxed lane** for anything from the wider community. The lane is
   [experimental](../plugins.md#the-wasm-lane-is-experimental): its sandbox is unproven in use, and a release may
   stop loading a module you installed.
3. **Turn on signature enforcement** once your trusted key list reflects the publishers you actually
   use.
4. **Pin a key on a repository** you want narrowed, and remember the pin is exclusive.
5. **Read the permission request**, especially outbound hosts and any privileged
   workload.
6. **Grant the narrowest device-type scope** the plugin needs.
7. **Watch the blocked-egress log** after installing something new; see
   [network egress](network-egress.md).
8. **Review parked updates** rather than approving them unread; a park means the release asked for
   something the current grant does not give.
9. **Leave the Docker socket out** unless you run workloads on Docker. With it, every native plugin is
   root on the host; see [the Docker socket](#the-docker-socket).

## Why a park or a refusal happened

| Outcome | Cause |
|---|---|
| The install is refused outright | A required permission was withheld in the submitted grant, or signature enforcement is on and the release did not verify |
| An update sits parked | The release newly marks a permission required that the current grant withholds, requests a network host the installed release did not, or the signing key changed, or the signature was dropped |
| Status reads "unsigned" | The release carries no signature, or no trusted or pinned key can check it; this is never upgraded to "verified" |
| A plugin reaches nothing on the network | Its host allowlist, an always-closed address, or an empty or invalid address in a field its config host token reads; see [network egress](network-egress.md) |
